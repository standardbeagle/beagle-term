<script lang="ts">
  import { flushSync } from 'svelte';
  import { on, send, onConnectionChange } from '$lib/stores/messages';
  import { silenceDeadline, tryRequest } from '$lib/stores/rpc';
  import { startPendingAttempt } from '$lib/stores/agent-attempt';
  import { processStore } from '$lib/stores/process.svelte';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import {
    shouldAutoApprove,
    detectPermissionMode,
    buildPermissionResponse,
    buildQuestionResponse,
    buildInterruptRequest,
    buildControlErrorResponse,
    classifyClaudeMessage,
  } from '$lib/utils/claude-messages';
  import type { ClaudeStreamMessage, ClaudePermissionRequest, ClaudeQuestion } from '$lib/utils/claude-messages';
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
  import { closeClaudeProcess, reportUnconfirmedStartClose } from '$lib/stores/agent-close';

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

  /**
   * Set when the user took the recovered notice's restart. This chat is then closed to make way
   * for its replacement, not discarded: its teardown must leave the stored transcript and the
   * desktop record alone, because the replacement has not started yet and may never start. The
   * replacement forgets both once its own CLI is up (`supersededProcessId`). A plain variable,
   * read from the teardown — see AiChatSession.closing for why it cannot be `$state`.
   */
  let restartRequested = false;

  /**
   * The recovered chat this one replaced (the overlay's `restartOf`), until its transcript has
   * been forgotten. Forgetting it is THIS chat's job, and only once its CLI has announced itself:
   * the restart used to forget the transcript first and spawn second, so a `--resume` the CLI
   * refused left neither the old conversation nor a new one.
   */
  let supersededProcessId: string | null = null;

  function forgetSuperseded() {
    if (!supersededProcessId) return;
    // Through agent-close, like every other close: the record goes only once the transcript
    // delete is confirmed. Sent back to back, a refused delete left a stored conversation with no
    // record pointing at it.
    void closeClaudeProcess(supersededProcessId, sessionManagerId, { recovered: true });
    supersededProcessId = null;
  }

  /** Called on the init message of a CLI this chat spawned (never on a replayed one). */
  let onLiveInit: (() => void) | null = null;

  /** The restart offer for a recovered transcript: resume when the id is known, fresh otherwise. */
  function restartOffer(): Pick<NonNullable<typeof recoveredNotice>, 'onRestart' | 'restartLabel'> {
    if (!onRestart) return {};
    const id = claudeSessionId ?? undefined;
    return {
      onRestart: () => {
        restartRequested = true;
        onRestart({ args, resumeSessionId: id });
      },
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

    // A recovered transcript is all history — and there is no process behind it to answer, so an
    // auto-approve here would write into a pipe that no longer exists.
    replaying = true;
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

  /**
   * The process is PROVEN gone — it exited, or the daemon answered an attach with not-found — and
   * its record has already been forgotten for that reason. Closing then has nothing to stop: a
   * kill would be refused ("not found") and reported as a failed close. Plain: read from teardown.
   */
  let processGone = false;

  /**
   * True while what arrives on the pipe is HISTORY: a reattach's ring replay (a pipes process
   * replays its retained transcript from the top) or a recovered transcript being read back.
   *
   * A permission request or a question in there was answered long ago — by the user, or by an
   * auto-approve that wrote its answer to stdin, which the stdout ring never shows. Acting on it
   * again wrote a stray response into the CLI and put a dead dialog in front of the user, so while
   * this is set prompts are neither raised nor auto-answered.
   *
   * The daemon sends no end-of-replay marker (it answers the attach, THEN replays), so the end is
   * taken from two signals this chat does have: the user's own input from this window — anything
   * the CLI says after that answers it, so it is live — and the replay burst going quiet
   * ({@link REPLAY_QUIET_MS} with no output after the attach is confirmed), which is what lets a
   * prompt a mid-turn CLI raises live, after the burst, still reach the user.
   * Plain, not `$state`: nothing renders it.
   */
  let replaying = false;
  let replayQuietTimer: ReturnType<typeof setTimeout> | null = null;
  const REPLAY_QUIET_MS = 1_500;

  function endReplay() {
    const wasReplaying = replaying;
    replaying = false;
    if (replayQuietTimer !== null) clearTimeout(replayQuietTimer);
    replayQuietTimer = null;
    if (wasReplaying) raiseUnsettledReplayedPrompt();
  }

  /**
   * Prompts seen in the replay that nothing after them settled, by CLI request id. A prompt the
   * CLI is still BLOCKED on has nothing after it — no tool result, no cancel, no end of turn —
   * because a blocked CLI emits nothing more for that turn. Raising it again once the replay is
   * over is what lets a reload land on the prompt instead of a chat that waits forever on an
   * answer nobody can give. Answered prompts are settled by their tool result, voided ones by
   * `control_cancel_request`, and everything by the turn's `result`.
   */
  const replayedPrompts = new Map<string, { permission?: ClaudePermissionRequest; question?: ClaudeQuestion }>();

  function settleReplayedPrompts(toolUseIds: string[]) {
    if (toolUseIds.length === 0) return;
    for (const [id, p] of replayedPrompts) {
      const toolUseId = p.permission?.toolUseId ?? p.question?.toolUseId;
      if (toolUseId && toolUseIds.includes(toolUseId)) replayedPrompts.delete(id);
    }
  }

  function raiseUnsettledReplayedPrompt() {
    // The newest one: the CLI asks one prompt at a time and blocks on it.
    const last = [...replayedPrompts.values()].pop();
    replayedPrompts.clear();
    if (!last || session.turnAbandoned) return;
    // Raised as a dialog, never auto-answered: the user decides what a recovered prompt means.
    if (last.permission) session.pendingPermission = last.permission;
    else if (last.question) session.pendingQuestion = last.question;
    session.isProcessing = true;
    flushSync();
  }

  /** (Re)starts the quiet window after which the replay burst is taken to be over. */
  function noteReplayActivity() {
    if (!replaying) return;
    if (replayQuietTimer !== null) clearTimeout(replayQuietTimer);
    replayQuietTimer = setTimeout(endReplay, REPLAY_QUIET_MS);
  }

  /** Silence budget for a reattach — see the same constant in AcpChat/CopilotChat. */
  const ATTACH_SILENCE_MS = 20_000;

  /** Silence budget for a spawn. Heartbeat ticks restart it, so only genuine silence expires it. */
  const SPAWN_SILENCE_MS = 30_000;

  /**
   * Silence budget from the CLI's process being bound until its `system/init`. Any output from the
   * process restarts it. `process:spawned` only says the process exists, not that the CLI is
   * ready: one stuck on a prompt of its own left "Starting…" with the input disabled forever.
   */
  const READY_SILENCE_MS = 45_000;

  /**
   * True from a spawned process being bound until its CLI announces itself (`system/init`), exits,
   * or the ready budget runs out. Component-level and plain: a setup re-run must re-arm the wait,
   * and nothing renders it.
   */
  let awaitingReady = false;

  /** Set when an attach was neither confirmed nor refused — rendered by AiChat with a Retry. */
  let reattachFailure = $state<{ message: string; onRetry: () => void } | null>(null);
  let clearAttachDeadline: (() => void) | null = null;

  function settleAttach() {
    clearAttachDeadline?.();
    clearAttachDeadline = null;
  }

  /** The attach is proven: a reply arrived, or the ring replayed its first byte. */
  function confirmAttached() {
    // The replay follows the attach's answer; its quiet window starts here, so an empty ring
    // (nothing to replay) still ends it.
    noteReplayActivity();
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
    // Everything the daemon sends back first is the ring, replayed from the top — history.
    replaying = true;
    const correlationId = crypto.randomUUID();
    send('process:attach', { processId: targetProcessId, sessionManagerId, correlationId });
    // Settles on silence and on the link dropping (agent-attempt.ts) — a bare deadline sat out
    // its whole budget against a socket that had already gone.
    clearAttachDeadline = startPendingAttempt({ correlationId, timeoutMs: ATTACH_SILENCE_MS, onSilence: () => {
      settleAttach();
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
    } });
  }

  function sendResponse(content: string): boolean {
    if (!processId) return false;
    // Name the owning session manager: without it the backend routes to the DEFAULT one, which
    // sends a remote/non-default chat's prompts and permission answers to the wrong daemon.
    processStore.sendInput(processId, content, sessionManagerId);
    return true;
  }

  /** Says, in the transcript, that an answer to a prompt could not be sent. */
  function noteUndelivered(what: string) {
    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'system',
      content: `Your ${what} was not sent: Claude is not running in this chat.`,
      timestamp: new Date()
    }];
  }

  // The dialog goes whether or not the answer could be sent. It used to stay up when there was no
  // process to send to — a modal over the chat that neither button could dismiss.
  function answerPermission(request: ClaudePermissionRequest, allowed: boolean): boolean {
    return sendResponse(buildPermissionResponse(request, allowed) + CLAUDE_INPUT_EOL);
  }

  function sendPermissionResponse(allowed: boolean) {
    const request = session.pendingPermission;
    session.pendingPermission = null;
    if (!request) return;
    if (!answerPermission(request, allowed)) noteUndelivered('permission answer');
  }

  function sendQuestionResponse(response: string) {
    const question = session.pendingQuestion;
    session.pendingQuestion = null;
    if (!question) return;
    if (!sendResponse(buildQuestionResponse(question, response) + CLAUDE_INPUT_EOL)) noteUndelivered('answer');
  }

  /**
   * Stop: asks the CLI to interrupt its turn. It answers, voids any open prompt
   * (`control_cancel_request`), and ends the turn with its `result` — which is what clears the
   * shell's stop wait. The returned id is what the shell budgets; with no confirmation inside the
   * stop deadline the shell settles the turn locally and says so. Null when there is no process.
   */
  function interruptTurn(): string | null {
    if (!processId) return null;
    const requestId = crypto.randomUUID();
    return sendResponse(buildInterruptRequest(requestId) + CLAUDE_INPUT_EOL) ? requestId : null;
  }

  function processClaudeJson(msg: ClaudeStreamMessage, helpers: AiChatHelpers) {
    switch (msg.type) {
      case 'system':
        if (msg.subtype === 'init') {
          if (msg.sessionId) claudeSessionId = msg.sessionId;
          onLiveInit?.();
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
        // The user stopped this turn and it was settled locally (the interrupt went unconfirmed):
        // its late output must not flip the chat back to working.
        if (session.turnAbandoned) break;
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

      case 'permission_request': {
        const permReq = msg.request;
        // Replayed: probably answered long ago (see `replaying`) — held, and raised only if
        // nothing after it settles it (raiseUnsettledReplayedPrompt).
        if (replaying) { replayedPrompts.set(permReq.requestId, { permission: permReq }); break; }
        // A turn the user stopped: refuse rather than leave the CLI waiting on nobody.
        if (session.turnAbandoned) { answerPermission(permReq, false); break; }
        const auto = shouldAutoApprove(permReq, permissionMode);
        if (auto !== null) answerPermission(permReq, auto);
        else session.pendingPermission = permReq;
        break;
      }

      case 'question_request': {
        if (replaying) { replayedPrompts.set(msg.question.requestId, { question: msg.question }); break; }
        if (session.turnAbandoned) {
          sendResponse(buildQuestionResponse(msg.question, '') + CLAUDE_INPUT_EOL);
          break;
        }
        session.pendingQuestion = msg.question;
        break;
      }

      case 'control_request_unsupported':
        // Refused, or the CLI blocks on an answer this chat will never give. Not on replay: it
        // was refused when it was live.
        if (!replaying) {
          sendResponse(buildControlErrorResponse(msg.requestId, `Unsupported control request: ${msg.subtype || 'unknown'}`)
            + CLAUDE_INPUT_EOL);
        }
        break;

      case 'control_cancel':
        // The CLI withdrew a prompt — an interrupt voided it. Its dialog must not outlive it.
        replayedPrompts.delete(msg.requestId);
        if (session.pendingPermission?.requestId === msg.requestId) session.pendingPermission = null;
        if (session.pendingQuestion?.requestId === msg.requestId) session.pendingQuestion = null;
        break;

      case 'user':
        settleReplayedPrompts(msg.toolResultIds);
        break;

      case 'control_response':
        // The answer to an interrupt. Success is followed by the turn's `result`, which is the
        // confirmation the shell waits on; a refusal leaves the shell's stop deadline to settle it.
        break;

      case 'result':
        replayedPrompts.clear();
        // A stopped turn the CLI has now finished on its own: nothing of it is left to ignore.
        session.endAbandonedTurn();
        session.isProcessing = false;
        // The turn is over, so nothing it asked can still be answered. Left up, a prompt kept the
        // ring on needs-input for a CLI that was merely idle, and an answer would go nowhere.
        session.pendingPermission = null;
        session.pendingQuestion = null;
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
        noteReplayActivity();
        // Output is life: a CLI still starting up restarts its ready budget.
        armReady();
        // flushSync: streamed Claude tokens arrive off a WS-driven output callback, so every
        // session.messages/status mutation in parseOutputLines must paint live, not on next click.
        flushSync(() => {
          parseOutputLines(parser, data, helpers);
        });
      });
    }

    const spawnSessionManagerId = sessionManagerId;

    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Never
    // with an attach target: a chat reattaching to its own process replaced nothing.
    const restartOf = sess.init?.restartOf;
    supersededProcessId = !attachProcessId && typeof restartOf === 'string' && restartOf ? restartOf : null;
    onLiveInit = () => {
      // The CLI is up — resumed, or fresh after a refused resume. Only now is the recovered
      // transcript this chat replaced no longer the one copy of the conversation.
      resumeUnconfirmed = false;
      awaitingReady = false;
      settleReady();
      // A CLI that announced itself after its ready budget ran out is ready after all.
      reattachFailure = null;
      forgetSuperseded();
    };

    let spawnCorrelationId: string | null = null;
    /**
     * True from a spawn until it is answered (spawned or refused). A chat closed in that window
     * has no process id to kill yet — see the teardown. Plain, not `$state`: read from teardown.
     */
    let spawnPending = false;
    /** The spawn carried `--resume`, and the CLI has not yet announced itself. */
    let resumeUnconfirmed = false;
    let clearSpawnDeadline: (() => void) | null = null;
    let unsubSpawnLink: (() => void) | null = null;

    /**
     * Spawns the CLI and budgets the reply. With `resumeId` it continues the CLI's own
     * conversation (`--resume`); a CLI that refuses the id exits before its init message, and the
     * exit handler below then calls this again without one.
     */
    function spawn(resumeId: string | undefined) {
      resumeUnconfirmed = !!resumeId;
      // The stream-json flags belong to this component's protocol, not to the user's
      // request: this file is the parser that requires them. Callers pass only their own
      // flags (--model, permission modes) in `args`.
      spawnPending = true;
      spawnCorrelationId = processStore.spawnProcess(
        spawnSessionManagerId,
        'claude',
        80,
        24,
        // `--resume <id>` after the protocol flags: a restart of a recovered chat continues the
        // CLI's own conversation rather than a blank one.
        resumeId ? [...buildClaudeSpawnArgs(args), '--resume', resumeId] : buildClaudeSpawnArgs(args),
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

    let readyTimer: ReturnType<typeof setTimeout> | null = null;
    let unsubReadyLink: (() => void) | null = null;

    /** The CLI announced itself, exited, or the wait was abandoned: stop budgeting it. */
    function settleReady() {
      if (readyTimer !== null) clearTimeout(readyTimer);
      readyTimer = null;
      unsubReadyLink?.();
      unsubReadyLink = null;
    }

    /** (Re)starts the wait for the CLI's init — on bind, and on every chunk until it arrives. */
    function armReady() {
      if (!awaitingReady) return;
      if (readyTimer !== null) clearTimeout(readyTimer);
      readyTimer = setTimeout(() => failReady('Claude started but never reported ready.'), READY_SILENCE_MS);
      unsubReadyLink ??= onConnectionChange((change) => {
        if (change.status === 'disconnected') {
          failReady('Claude started but never reported ready — the connection to the backend dropped.');
        }
      });
    }

    /** The process is up and its CLI never said so: offer a respawn instead of "Starting…" forever. */
    function failReady(message: string) {
      if (!awaitingReady) return;
      awaitingReady = false;
      settleReady();
      const stuck = processId;
      sess.isConnected = false;
      sess.isProcessing = false;
      sess.updateStatus('Not ready', sess.lastResponse);
      reattachFailure = { message, onRetry: () => respawn(stuck) };
      flushSync();
    }

    /** Retry for a CLI that never reported ready: kill it FIRST (no orphan), then spawn afresh. */
    function respawn(stuck: string | null) {
      reattachFailure = null;
      if (stuck && processId === stuck) {
        unsubProcessOutput?.();
        unsubProcessOutput = null;
        processId = null;
        // Already gone (it exited after the budget ran out): there is nothing left to kill.
        if (!processGone) void closeClaudeProcess(stuck, sessionManagerId);
        processGone = false;
      }
      sess.sessionId = null;
      sess.isConnected = false;
      sess.updateStatus('Starting...', sess.lastResponse);
      flushSync();
      spawn(resumeSessionId);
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
      // A replay this chat was still in when it re-ran: restart its quiet window (the teardown
      // cleared the timer), or it would stay "history" until the user typed.
      noteReplayActivity();
      // Likewise a CLI still owing its init: the teardown cleared that budget too.
      armReady();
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
      spawn(resumeSessionId);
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
      spawnPending = false;
      settleSpawn();
      // flushSync: binds sessionId (gates input readiness) from a WS handler — paint now.
      // processId is a plain local (not $state); assign it outside flushSync.
      bindProcess(payload.processId);
      flushSync(() => {
        sess.sessionId = payload.processId;
      });
      // The process exists; the CLI in it has not yet said it is ready. Budget that too.
      awaitingReady = true;
      armReady();
    });

    const unsubExited = on<{ processId: string; exitCode: number }>('process:exited', (payload) => {
      if (payload.processId !== processId) return;
      // An exit ends the wait for its init; the exit itself is what gets reported.
      awaitingReady = false;
      settleReady();
      // The CLI is gone, so there is nothing left to restore. Drop the desktop linkage now
      // rather than leaving a record a future reload would try (and fail) to reattach.
      send('desktop:forgetAttachment', { id: payload.processId });

      if (resumeUnconfirmed) {
        // The CLI exited before it ever announced itself, on a spawn that asked it to resume:
        // it refused the conversation id (its own store no longer has it). Every resume falls
        // through to a fresh session — refusing the chat would leave nothing, and the recovered
        // transcript this chat replaced is still stored, untouched, until the fresh CLI is up.
        // Once only: `spawn(undefined)` clears the flag, so a fresh CLI that also exits is
        // reported as the exit it is.
        unsubProcessOutput?.();
        unsubProcessOutput = null;
        processId = null;
        // flushSync: unbinds from a WS handler — paint now.
        flushSync(() => {
          sess.sessionId = null;
          sess.isConnected = false;
          sess.isProcessing = false;
          sess.updateStatus('Starting...', sess.lastResponse);
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'system',
            content: 'Claude could not resume the previous conversation, so this is a new session.',
            timestamp: new Date()
          }];
        });
        spawn(undefined);
        return;
      }

      processGone = true;
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        // Nothing can answer a prompt now; leaving it up invited a click into a dead pipe.
        sess.pendingPermission = null;
        sess.pendingQuestion = null;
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
      if (payload.code === 'not-found') {
        send('desktop:forgetAttachment', { id: attachProcessId });
        processGone = true;
      }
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
      spawnPending = false;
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
      settleReady();
      // The replay window's timer only; whether the stream is history stays as it was, since a
      // remount re-binds the same stream.
      if (replayQuietTimer !== null) clearTimeout(replayQuietTimer);
      replayQuietTimer = null;
      unsubAttached();
      unsubSpawned();
      unsubExited();
      unsubAttachError();
      unsubError();
      unsubProcessOutput?.();
      onLiveInit = null;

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
        if (processGone) {
          // Already gone and already forgotten (exit / not-found) — nothing left to close.
        } else if (recovered && restartRequested) {
          // Closed to be restarted, not discarded. The stored stream and the record both stay:
          // the replacement forgets them once its own CLI is up (`forgetSuperseded`), and until
          // then they are the only copy of the conversation — a reload finds it again.
        } else {
          // A recovered chat has no process to kill — its persisted stream is what closing
          // discards. Either way the record is forgotten by the close's ANSWER (agent-close),
          // never alongside it: this used to fire the kill and forget the record in one breath,
          // so a kill that never landed left a running CLI that nothing pointed at. Bounded, and
          // the overlay is already gone, so an unanswered close cannot hang anything; it ends in
          // a toast and the record stays for a reload to bring the chat back.
          void closeClaudeProcess(processId, sessionManagerId, { recovered });
        }
      } else if (spawnPending && spawnCorrelationId && sess.closing) {
        // Closed before `process:spawned` came back: there is no process id to kill yet, and
        // the handler that would have learned it has just been unsubscribed. The daemon still
        // spawns the CLI, and nothing sweeps a live process nobody is attached to.
        killWhenSpawned(spawnCorrelationId);
      }

      // The user closed this chat (not: it was unmounted) before its CLI ever came up. The
      // recovered chat it replaced goes with it — closing is the act that discards a transcript.
      if (sess.closing) forgetSuperseded();
    };
  }

  /**
   * Outlives the component, on purpose and narrowly: kills the one process a spawn this chat sent
   * and then abandoned turns into. Matched on that spawn's correlation id and nothing else, and
   * gone as soon as the spawn is answered either way, or goes silent.
   *
   * Reached only when the chat was CLOSED (`sess.closing` — the user, a removed desktop, a
   * restart). An unmount that leaves the session open — a desktop switch, a re-render — is not a
   * close: the session store still holds the chat and the remounted component binds the same
   * spawn's answer, so killing here would kill the process it is about to adopt.
   */
  function killWhenSpawned(correlationId: string) {
    const owner = sessionManagerId;
    let dispose = () => {};
    const unsubSpawned = on<{ correlationId?: string; processId: string; sessionManagerId?: string }>(
      'process:spawned', (payload) => {
        if (payload.correlationId !== correlationId) return;
        dispose();
        // The manager is named explicitly: the store's own `process:spawned` handler may run after
        // this one, so the process may not be registered yet. A kill that is not confirmed says so.
        void closeClaudeProcess(payload.processId, payload.sessionManagerId ?? owner);
      });
    const unsubRefused = on<{ correlationId?: string }>('process:error', (payload) => {
      // Refused: nothing was spawned, so there is nothing to stop.
      if (payload.correlationId === correlationId) dispose();
    });
    const clearDeadline = silenceDeadline(correlationId, SPAWN_SILENCE_MS, () => {
      dispose();
      // Neither spawned nor refused: a CLI may have started that nothing will ever stop. Say so
      // rather than leak it silently.
      reportUnconfirmedStartClose('Claude');
    });
    dispose = () => {
      unsubSpawned();
      unsubRefused();
      clearDeadline();
    };
  }

  function handleSendMessage(_sess: AiChatSession, content: string) {
    // The user spoke in this window: whatever the CLI says next answers it, so it is live.
    // (Not for a recovered transcript — there is no CLI to answer; the composer is disabled.)
    if (!recovered) endReplay();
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
  onAbortRequest={interruptTurn}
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
