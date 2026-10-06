<script lang="ts">
  import { flushSync } from 'svelte';
  import { on, send, onConnectionChange } from '$lib/stores/messages';
  import { silenceDeadline, tryRequest } from '$lib/stores/rpc';
  import { processStore } from '$lib/stores/process.svelte';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import {
    shouldAutoApprove,
    detectPermissionMode,
    buildPermissionResponse,
    buildQuestionResponse,
    classifyClaudeMessage,
  } from '$lib/utils/claude-messages';
  import type { ClaudeStreamMessage } from '$lib/utils/claude-messages';
  import {
    createClaudeOutputParser,
    buildClaudeSpawnArgs,
    buildClaudeUserMessage,
    CLAUDE_INPUT_EOL,
  } from '$lib/utils/claude-pty';
  import type { ClaudeOutputParser } from '$lib/utils/claude-pty';
  import AiChat from '$lib/components/AiChat.svelte';
  import PermissionDialog from '$lib/components/PermissionDialog.svelte';
  import QuestionDialog from '$lib/components/QuestionDialog.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { recordAgentAttachment } from '$lib/stores/agent-attachment';

  interface Props {
    session: AiChatSession;
    args?: string[];
    initialPrompt?: string;
    cwd?: string;
    terminalSessionId?: string | null;
    sessionManagerId?: string;
    /**
     * Desktop this chat belongs to. Forwarded to AiChat, which owns the panel state ring and
     * escalates to the desktop tab when the agent stops and needs the user. Also recorded with
     * the process so a reload knows which desktop to bring the chat back on.
     */
    desktopId?: string;
    /**
     * The desktop process this chat was opened from or restored against — the chat slot's owner.
     * Recorded with the process as the chat's owner, so a reload reattaches it to the same pane's
     * host. Undefined means the owner is unknown; the record is ownerless and restore adopts it
     * under the desktop's foreground process rather than guessing from the session manager.
     */
    ownerProcessId?: string;
    /**
     * A surviving pipes process to REATTACH to instead of spawning a new CLI. Set by the restore
     * path. Unlike ACP/Copilot there is no agent journal behind this: the daemon replays the
     * process's output ring, which for a pipes process is the JSONL stream itself, and the
     * ordinary parser rebuilds the conversation from it.
     */
    attachProcessId?: string;
    /**
     * With attachProcessId: the process died with a previous session daemon, and only its
     * persisted stream remains. Nothing is adopted or attached; the stream is read back through
     * `process:transcript` and fed to the same parser a live ring replay goes through, and the
     * chat is read-only over it. Close forgets the stream and the record together.
     */
    recovered?: boolean;
    /**
     * The CLI's own conversation id to resume (`claude --resume <id>`), from a recovered chat's
     * init message. The new process picks the conversation up with its real context.
     */
    resumeSessionId?: string;
    /**
     * Starts this chat again in a fresh overlay, supplied by the overlay stack (only it can close
     * and reopen). Receives what the restart should carry; the chat decides what that is.
     */
    onRestart?: (init: { args: string[]; resumeSessionId?: string }) => void;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, args = [], initialPrompt, sessionManagerId, desktopId, ownerProcessId, attachProcessId,
        recovered = false, resumeSessionId, onRestart, onClose, onBackground, onInsertCommand }: Props = $props();

  /** See AcpChat: set once a recovered transcript has been read back. */
  let recoveredNotice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>(null);

  /** The CLI's session id, from its init message — live or replayed. What `--resume` takes. */
  let claudeSessionId: string | null = null;

  /** The restart offer for a recovered transcript: resume when the id is known, fresh otherwise. */
  function restartOffer(): Pick<NonNullable<typeof recoveredNotice>, 'onRestart' | 'restartLabel'> {
    if (!onRestart) return {};
    const id = claudeSessionId ?? undefined;
    return {
      onRestart: () => onRestart({ args, resumeSessionId: id }),
      restartLabel: id ? 'Resume' : 'Start new'
    };
  }

  /**
   * Reads a dead pipes process's persisted stream back and renders it. The chunks are the ring's
   * own base64 lines, decoded and parsed exactly as live `process:output` is, so the conversation
   * is rebuilt by the one parser rather than a second one. Not found is stated, not hidden: the
   * record stays until the user closes the chat, which is the act that forgets it.
   */
  async function loadRecoveredTranscript(sess: AiChatSession, pid: string, helpers: AiChatHelpers) {
    const outcome = await tryRequest<{
      result?: { found?: boolean; chunks?: string[]; lastActivity?: string };
    }>('process:transcript', { processId: pid, sessionManagerId }, { timeoutMs: 20_000 });

    const result = outcome.ok ? outcome.value.result : undefined;
    if (!outcome.ok || !result?.found) {
      flushSync(() => {
        sess.isConnected = false;
        sess.updateStatus('Transcript unavailable', sess.lastResponse);
        recoveredNotice = {
          message: outcome.ok
            ? 'This Claude session ended when the session daemon restarted, and its transcript was not kept. '
              + 'Close this chat to discard it.'
            : `This Claude session ended when the session daemon restarted; its transcript could not be read (${outcome.error.message}).`,
          ...restartOffer()
        };
      });
      return;
    }

    flushSync(() => {
      // One parser for the whole transcript: chunk boundaries fall anywhere, mid-record and
      // mid-character, and the parser is what stitches them back together.
      const parser = createClaudeOutputParser();
      for (const chunk of result.chunks ?? []) {
        try {
          parseOutputLines(parser, Uint8Array.from(atob(chunk), (c) => c.charCodeAt(0)), helpers);
        } catch {
          // One undecodable chunk does not cost the transcript.
        }
      }
      parseOutputLines(parser, null, helpers);
      // Whatever the parser left streaming is history: nothing will finish it.
      sess.messages = sess.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m));
      sess.isConnected = false;
      sess.isProcessing = false;
      sess.pendingPermission = null;
      sess.pendingQuestion = null;
      sess.updateStatus('Recovered (read-only)', sess.lastResponse);
      recoveredNotice = {
        message: 'Recovered transcript — this Claude session ended when the session daemon restarted. '
          + (claudeSessionId
            ? 'Resume continues the same conversation in a new process.'
            : 'Close this chat to discard it, or start a new /claude to continue.'),
        ...restartOffer()
      };
    });
  }

  const providerConfig: AiChatProviderConfig = {
    title: 'Claude Chat',
    icon: '\u{1F916}',
    assistantLabel: 'Claude',
    accentColor: 'accent-purple',
    emptyStateText: 'Start a conversation with Claude.',
  };

  const permissionMode = $derived(detectPermissionMode(args));

  let processId: string | null = null;

  /** Silence budget for a reattach — see the same constant in AcpChat/CopilotChat. */
  const ATTACH_SILENCE_MS = 20_000;

  /** Silence budget for a spawn. Heartbeat ticks restart it, so only genuine silence expires it. */
  const SPAWN_SILENCE_MS = 30_000;

  /** Set when an attach was neither confirmed nor refused — rendered by AiChat with a Retry. */
  let reattachFailure = $state<{ message: string; onRetry: () => void } | null>(null);
  let clearAttachDeadline: (() => void) | null = null;

  function settleAttach() {
    clearAttachDeadline?.();
    clearAttachDeadline = null;
  }

  /** The attach is proven: a reply arrived, or the ring replayed its first byte. */
  function confirmAttached() {
    if (!clearAttachDeadline && session.isConnected) return;
    settleAttach();
    // flushSync: reached from a WS output callback and from a message handler alike — paint now.
    flushSync(() => {
      reattachFailure = null;
      session.isConnected = true;
      session.updateStatus('Reattached', session.lastResponse);
    });
  }

  /**
   * Attaches to a running pipes process, and budgets the silence.
   *
   * No takeover: a reload re-attaches through the same GUI bridge client, which the daemon always
   * allows. A live holder that is not us is another window, and the daemon refuses that with code
   * 'held-elsewhere' (handled in setup) rather than stealing the pipe — and its replay-from-top —
   * from under it. The correlation id buys the `rpc:progress` heartbeat, so a slow replay
   * restarts the budget instead of failing it.
   */
  function sendAttach(sess: AiChatSession, targetProcessId: string) {
    reattachFailure = null;
    settleAttach();
    const correlationId = crypto.randomUUID();
    send('process:attach', { processId: targetProcessId, sessionManagerId, correlationId });
    clearAttachDeadline = silenceDeadline(correlationId, ATTACH_SILENCE_MS, () => {
      clearAttachDeadline = null;
      flushSync(() => {
        sess.isConnected = false;
        sess.updateStatus('Could not reattach', sess.lastResponse);
        reattachFailure = {
          message: 'Reattach could not be confirmed — no output arrived from the CLI.',
          // No desktop:forgetAttachment: unconfirmed is not dead, and the CLI is probably still
          // running. Deleting the record here is how a live agent becomes unreachable.
          onRetry: () => sendAttach(sess, targetProcessId)
        };
      });
    });
  }

  function sendResponse(content: string): boolean {
    if (!processId) return false;
    // Name the owning session manager: without it the backend routes to the DEFAULT one, which
    // sends a remote/non-default chat's prompts and permission answers to the wrong daemon.
    processStore.sendInput(processId, content, sessionManagerId);
    return true;
  }

  function sendPermissionResponse(allowed: boolean) {
    if (sendResponse(buildPermissionResponse(allowed) + CLAUDE_INPUT_EOL)) {
      session.pendingPermission = null;
    }
  }

  function sendQuestionResponse(response: string) {
    if (sendResponse(buildQuestionResponse(response) + CLAUDE_INPUT_EOL)) {
      session.pendingQuestion = null;
    }
  }

  function processClaudeJson(msg: ClaudeStreamMessage, helpers: AiChatHelpers) {
    switch (msg.type) {
      case 'system':
        if (msg.subtype === 'init') {
          if (msg.sessionId) claudeSessionId = msg.sessionId;
          session.isConnected = true;
          session.updateStatus(`Connected (${msg.model || 'unknown'})`, session.lastResponse);

          // Not on a reattach: a replayed init must not re-send a prompt the CLI already
          // answered — its reply is in the replayed transcript.
          if (initialPrompt && !attachProcessId && !session.initialPromptSent) {
            session.initialPromptSent = true;
            session.isProcessing = true;
            session.updateStatus('Thinking...', session.lastResponse);
            session.messages = [...session.messages, {
              id: crypto.randomUUID(),
              role: 'user',
              content: initialPrompt,
              timestamp: new Date()
            }];
            // Echoing the prompt into the transcript is not sending it. Without this write
            // `/claude <prompt>` renders the user's message and then waits on "Thinking..."
            // forever, because the CLI was never given the prompt.
            sendResponse(buildClaudeUserMessage(initialPrompt));
          }
        }
        break;

      case 'assistant':
        if (msg.message) {
          const blocks = msg.message.content;
          const toolUses = blocks.filter((c) => c.type === 'tool_use');
          if (toolUses.length > 0) {
            const lastTool = toolUses[toolUses.length - 1];
            const toolName = lastTool.name || 'tool';
            helpers.setActiveTool({ name: toolName, args: summarizeToolArgs(lastTool.input) });
            session.updateStatus(`Using ${toolName}...`, session.lastResponse);
          }

          const content = blocks
            .filter((c) => c.type === 'text')
            .map((c) => c.text ?? '')
            .join('');

          if (content) {
            helpers.setActiveTool(null);
            session.updateStatus('Responding...', session.lastResponse);
            const existingIdx = session.messages.findIndex(
              m => m.role === 'assistant' && m.isStreaming
            );

            if (existingIdx >= 0) {
              session.messages[existingIdx].content = content;
              session.messages[existingIdx].isStreaming = msg.message.stop_reason === null;
            } else {
              session.messages = [...session.messages, {
                id: crypto.randomUUID(),
                role: 'assistant',
                content: content,
                timestamp: new Date(),
                isStreaming: msg.message.stop_reason === null
              }];
            }
          }
        }
        break;

      case 'assistant:control_request': {
        const permReq = msg.request;
        if (permReq) {
          const auto = shouldAutoApprove(permReq, permissionMode);
          if (auto !== null) {
            sendPermissionResponse(auto);
          } else {
            session.pendingPermission = permReq;
          }
        }
        break;
      }

      case 'assistant:ask_user_question': {
        if (msg.question) {
          session.pendingQuestion = msg.question;
        }
        break;
      }

      case 'result':
        session.isProcessing = false;
        helpers.setActiveTool(null);
        session.updateStatus(session.isConnected ? 'Ready' : 'Disconnected', session.lastResponse);
        session.messages = session.messages.map(m =>
          m.isStreaming ? { ...m, isStreaming: false } : m
        );

        if (msg.total_cost_usd) {
          session.totalCost = msg.total_cost_usd;
        }

        if (msg.usage) {
          const { input_tokens, output_tokens } = msg.usage;
          const costUsd = msg.total_cost_usd;
          const lastAssistant = [...session.messages].reverse().find(m => m.role === 'assistant');
          if (lastAssistant) {
            session.messages = session.messages.map(m =>
              m.id === lastAssistant.id
                ? { ...m, usage: {
                    inputTokens: input_tokens,
                    outputTokens: output_tokens,
                    costUsd
                  }}
                : m
            );
          }
        }
        break;
    }
  }

  /**
   * Feeds one chunk (or, with no data, the end of the stream) through the stream's parser. The
   * parser carries the decoder and the unterminated tail between chunks — a record or a UTF-8
   * character cut by a chunk boundary is completed by the next one, not lost.
   */
  function parseOutputLines(parser: ClaudeOutputParser, data: Uint8Array | null, helpers: AiChatHelpers) {
    for (const raw of data ? parser.push(data) : parser.flush()) {
      processClaudeJson(classifyClaudeMessage(raw), helpers);
    }
  }

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    if (!sessionManagerId) {
      throw new Error('ClaudeChat requires sessionManagerId');
    }

    let unsubProcessOutput: (() => void) | null = null;

    /** Binds this chat to its process: id, output stream, and the desktop linkage a reload uses. */
    function bindProcess(pid: string) {
      processId = pid;

      // Tell the backend which desktop owns this chat, so a reload can reattach rather than
      // stranding a running CLI nobody can reach — the same linkage the other agent chats
      // record. The id is the PROCESS id: /claude has no journal of its own, so restore
      // verifies it against the session manager's process list.
      // daemonInstanceId: the owning daemon, read as the PTY recorder reads it — see AcpChat.
      if (desktopId) {
        recordAgentAttachment(desktopId, pid, 'claude', 'claude', ownerProcessId, sessionManagerId);
      }

      // One parser per bound stream (live and ring replay arrive on the same callback).
      const parser = createClaudeOutputParser();
      unsubProcessOutput = processStore.onOutput(pid, (data) => {
        // The first byte off the pipe IS the confirmation: a pipes process has no screen, so its
        // attach is answered by the ring replay itself. Whichever proof arrives first — this or
        // `process:attached` — is what flips the panel to connected.
        confirmAttached();
        // flushSync: streamed Claude tokens arrive off a WS-driven output callback, so every
        // session.messages/status mutation in parseOutputLines must paint live, not on next click.
        flushSync(() => {
          parseOutputLines(parser, data, helpers);
        });
      });
    }

    let spawnCorrelationId: string | null = null;
    let clearSpawnDeadline: (() => void) | null = null;
    let unsubSpawnLink: (() => void) | null = null;

    /** The spawn is answered (spawned or refused), or abandoned: stop budgeting it. */
    function settleSpawn() {
      clearSpawnDeadline?.();
      clearSpawnDeadline = null;
      unsubSpawnLink?.();
      unsubSpawnLink = null;
    }

    /** No reply and no progress within the budget, or the link dropped: say so, don't wait. */
    function failSpawn(message: string) {
      if (processId) return;
      settleSpawn();
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        sess.updateStatus('Failed to start', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system',
          content: message,
          timestamp: new Date()
        }];
      });
    }
    if (attachProcessId && recovered) {
      // Not adopted, not attached: there is no process. The id is bound only so the close path
      // knows which stream and which record to forget; the session stays disconnected.
      processId = attachProcessId;
      if (!sess.sessionId) {
        flushSync(() => {
          sess.sessionId = attachProcessId;
          sess.isConnected = false;
          sess.updateStatus('Reading recovered transcript...', sess.lastResponse);
        });
        void loadRecoveredTranscript(sess, attachProcessId, helpers);
      }
    } else if (sess.sessionId) {
      // Setup re-ran with a live session (a reactive prop shifted, remounting the effect).
      // The previous teardown unsubscribed the output stream, so re-bind it — and ONLY that:
      // spawning or attaching again here is how a second claude ended up racing the first.
      bindProcess(sess.sessionId);
    } else if (attachProcessId) {
      // Reattach: the CLI is already running on its host. Adopt first — this page never spawned
      // the process, so without an entry input/kill would route to the default session manager —
      // then attach, and the daemon replays the output ring, which for a pipes process is the
      // JSONL stream itself; the ordinary parser rebuilds the conversation from it.
      processStore.adoptProcess(attachProcessId, sessionManagerId, 'claude');
      bindProcess(attachProcessId);
      // flushSync: binds sessionId (gates input readiness) synchronously during setup.
      //
      // isConnected stays FALSE until the attach is confirmed. It used to be set here — before
      // the attach was even sent — so a lost `process:attach`, or a live pipes process whose
      // replay was empty, left the panel reading "Reattached" with a blank transcript and a
      // ready ring, while anything typed went into a pipe nobody was draining.
      flushSync(() => {
        sess.sessionId = attachProcessId;
        sess.isConnected = false;
        sess.updateStatus('Reattaching...', sess.lastResponse);
      });
      sendAttach(sess, attachProcessId);
    } else {
      // The stream-json flags belong to this component's protocol, not to the user's
      // request: this file is the parser that requires them. Callers pass only their own
      // flags (--model, permission modes) in `args`.
      spawnCorrelationId = processStore.spawnProcess(
        sessionManagerId,
        'claude',
        80,
        24,
        // `--resume <id>` after the protocol flags: a restart of a recovered chat continues the
        // CLI's own conversation rather than a blank one.
        resumeSessionId ? [...buildClaudeSpawnArgs(args), '--resume', resumeSessionId] : buildClaudeSpawnArgs(args),
        // No PTY. The CLI speaks JSONL over stdin/stdout, so a terminal buys nothing and costs
        // correctness: under one it cannot see piped input and refuses to start, and satisfying
        // that with a command-line prompt makes it answer once and exit rather than hold a chat.
        false
      );
      // The request lifecycle every other RPC has: a deadline on SILENCE (the backend's
      // `rpc:progress` heartbeat restarts it, so a slow cold connect is not a dead one), and
      // settlement when the GUI link drops. Without it a lost reply sat on "Starting..." forever.
      clearSpawnDeadline = silenceDeadline(spawnCorrelationId, SPAWN_SILENCE_MS, () => {
        failSpawn('Could not start Claude: no reply from the session server.');
      });
      unsubSpawnLink = onConnectionChange((change) => {
        if (change.status === 'disconnected') {
          failSpawn('Could not start Claude: the connection to the backend dropped.');
        }
      });
    }

    // The daemon's answer to process:attach. Its payload is the raw daemon result, so it is
    // matched on the process id — and accepted without one, since only this panel's own attach
    // can be outstanding while it is waiting.
    const unsubAttached = on<{ processId?: string }>('process:attached', (payload) => {
      if (!attachProcessId) return;
      if (payload.processId && payload.processId !== attachProcessId) return;
      confirmAttached();
    });

    const unsubSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string }>('process:spawned', (payload) => {
      if (!spawnCorrelationId || payload.correlationId !== spawnCorrelationId) return;
      settleSpawn();
      // flushSync: binds sessionId (gates input readiness) from a WS handler — paint now.
      // processId is a plain local (not $state); assign it outside flushSync.
      bindProcess(payload.processId);
      flushSync(() => {
        sess.sessionId = payload.processId;
      });
    });

    const unsubExited = on<{ processId: string; exitCode: number }>('process:exited', (payload) => {
      if (payload.processId !== processId) return;
      // The CLI is gone, so there is nothing left to restore. Drop the desktop linkage now
      // rather than leaving a record a future reload would try (and fail) to reattach.
      send('desktop:forgetAttachment', { id: payload.processId });
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        sess.updateStatus(`Exited (${payload.exitCode})`, sess.lastResponse);
      });
    });

    // A reattach that failed names a process the host no longer has — it died between the
    // liveness check and this call. Drop the desktop linkage so the next reload does not try it
    // again, and say what happened instead of sitting on 'Reattached' with a dead pipe.
    const unsubAttachError = on<{ error: string; processId?: string; code?: string }>('process:error', (payload) => {
      if (!attachProcessId || payload.processId !== attachProcessId) return;
      if (payload.code === 'held-elsewhere') {
        // The CLI is alive; another window holds it. Keep the desktop linkage (a later reload
        // may find it free) and say so instead of reporting a dead pipe. The process store
        // raises the interruption toast for this case.
        flushSync(() => {
          sess.isConnected = false;
          sess.isProcessing = false;
          sess.updateStatus('Held by another window', sess.lastResponse);
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'system',
            content: 'This Claude session is attached in another window.',
            timestamp: new Date()
          }];
        });
        return;
      }
      // Only a daemon that answered "not found" proves the process is gone. A busy daemon or a
      // transient bridge fault is "could not verify", and a failed reattach never deletes state.
      if (payload.code === 'not-found') send('desktop:forgetAttachment', { id: attachProcessId });
      // flushSync: failure surfaced from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        sess.updateStatus('Reattach failed', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system',
          content: `Could not reattach to Claude: ${payload.error}`,
          timestamp: new Date()
        }];
      });
    });

    // Spawn failure. Without this the chat waits forever for a process:spawned that never
    // arrives and sits on the 'Starting...' status with no explanation — identical whether
    // claude is missing from the remote PATH, the cwd does not exist, or the bridge is down.
    // Match on correlationId so only the chat that requested this spawn reacts.
    const unsubError = on<{ error: string; correlationId?: string }>('process:error', (payload) => {
      if (processId) return;
      if (!spawnCorrelationId || payload.correlationId !== spawnCorrelationId) return;
      settleSpawn();
      // flushSync: failure surfaced from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        sess.updateStatus('Failed to start', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system',
          content: `Could not start Claude: ${payload.error}`,
          timestamp: new Date()
        }];
      });
    });

    return () => {
      settleAttach();
      settleSpawn();
      unsubAttached();
      unsubSpawned();
      unsubExited();
      unsubAttachError();
      unsubError();
      unsubProcessOutput?.();

      // Kill the CLI only when the chat itself was closed — `close()` clears `init`, so an
      // inactive session here means the user (or a removed desktop) ended it. An unmount with
      // the session still active is incidental (a re-render, a page teardown), and killing the
      // process there is what makes a running chat disappear on reload. Detached is the resting
      // state; the daemon detaches on its own when the connection drops. Same guard as
      // AcpChat.svelte — see .claude/rules/cleanup-on-destroy.md.
      //
      // `sess.closing`, not `!sess.active`: a teardown runs with every signal reverted to its
      // pre-batch value, so `active` is still true here — see AiChatSession.closing.
      if (processId && sess.closing) {
        if (recovered) {
          // No process to kill; the persisted stream is what closing discards.
          send('process:transcript', { processId, sessionManagerId, forget: true });
        } else {
          processStore.killProcess(processId);
        }
        send('desktop:forgetAttachment', { id: processId });
      }
    };
  }

  function handleSendMessage(_sess: AiChatSession, content: string) {
    // Must be the stream-json user envelope — the CLI ignores plain text on stdin in this mode.
    sendResponse(buildClaudeUserMessage(content));
  }
</script>

<AiChat
  {session}
  {reattachFailure}
  {recoveredNotice}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  {onClose}
  {onBackground}
  {onInsertCommand}
>
  {#snippet overlays()}
    {#if session.pendingPermission}
      <PermissionDialog
        request={session.pendingPermission}
        onApprove={() => sendPermissionResponse(true)}
        onDeny={() => sendPermissionResponse(false)}
      />
    {/if}

    {#if session.pendingQuestion}
      <QuestionDialog
        question={session.pendingQuestion.question}
        onSubmit={(response) => sendQuestionResponse(response)}
        onCancel={() => sendQuestionResponse('')}
      />
    {/if}
  {/snippet}
</AiChat>
