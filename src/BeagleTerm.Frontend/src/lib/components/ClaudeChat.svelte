<script lang="ts">
  import { flushSync } from 'svelte';
  import { on, send } from '$lib/stores/messages';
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
    parseClaudeOutputLines,
    buildClaudeSpawnArgs,
    buildClaudeUserMessage,
    CLAUDE_INPUT_EOL,
  } from '$lib/utils/claude-pty';
  import AiChat from '$lib/components/AiChat.svelte';
  import PermissionDialog from '$lib/components/PermissionDialog.svelte';
  import QuestionDialog from '$lib/components/QuestionDialog.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';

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
     * A surviving pipes process to REATTACH to instead of spawning a new CLI. Set by the restore
     * path. Unlike ACP/Copilot there is no agent journal behind this: the daemon replays the
     * process's output ring, which for a pipes process is the JSONL stream itself, and the
     * ordinary parser rebuilds the conversation from it.
     */
    attachProcessId?: string;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, args = [], initialPrompt, sessionManagerId, desktopId, attachProcessId,
        onClose, onBackground, onInsertCommand }: Props = $props();

  const providerConfig: AiChatProviderConfig = {
    title: 'Claude Chat',
    icon: '\u{1F916}',
    assistantLabel: 'Claude',
    accentColor: 'accent-purple',
    emptyStateText: 'Start a conversation with Claude.',
  };

  const permissionMode = $derived(detectPermissionMode(args));

  let processId: string | null = null;

  function sendResponse(content: string): boolean {
    if (!processId) return false;
    processStore.sendInput(processId, content);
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

  function parseOutputLines(data: Uint8Array, helpers: AiChatHelpers) {
    const text = new TextDecoder().decode(data);
    for (const raw of parseClaudeOutputLines(text)) {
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
      if (desktopId) {
        send('desktop:recordAttachment', {
          desktopId,
          id: pid,
          kind: 'claude',
          command: 'claude',
          ownerProcessId: null,
          sourceKind: null,
          sourceUri: null
        });
      }

      unsubProcessOutput = processStore.onOutput(pid, (data) => {
        // flushSync: streamed Claude tokens arrive off a WS-driven output callback, so every
        // session.messages/status mutation in parseOutputLines must paint live, not on next click.
        flushSync(() => {
          parseOutputLines(data, helpers);
        });
      });
    }

    let spawnCorrelationId: string | null = null;
    if (sess.sessionId) {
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
      flushSync(() => {
        sess.sessionId = attachProcessId;
        sess.isConnected = true;
        sess.updateStatus('Reattached', sess.lastResponse);
      });
      send('process:attach', { processId: attachProcessId, sessionManagerId });
    } else {
      // The stream-json flags belong to this component's protocol, not to the user's
      // request: this file is the parser that requires them. Callers pass only their own
      // flags (--model, permission modes) in `args`.
      spawnCorrelationId = processStore.spawnProcess(
        sessionManagerId,
        'claude',
        80,
        24,
        buildClaudeSpawnArgs(args),
        // No PTY. The CLI speaks JSONL over stdin/stdout, so a terminal buys nothing and costs
        // correctness: under one it cannot see piped input and refuses to start, and satisfying
        // that with a command-line prompt makes it answer once and exit rather than hold a chat.
        false
      );
    }

    const unsubSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string }>('process:spawned', (payload) => {
      if (!spawnCorrelationId || payload.correlationId !== spawnCorrelationId) return;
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
    const unsubAttachError = on<{ error: string; processId?: string }>('process:error', (payload) => {
      if (!attachProcessId || payload.processId !== attachProcessId) return;
      send('desktop:forgetAttachment', { id: attachProcessId });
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
      if (payload.correlationId !== spawnCorrelationId) return;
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
      if (processId && !sess.active) {
        processStore.killProcess(processId);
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
