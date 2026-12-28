<script lang="ts">
  import { LINK_DOWN_CODE } from '$lib/stores/late-delivery';
  import { flushSync, untrack } from 'svelte';
  import { on, send, onConnectionChange } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';
  import { createAgentChatLifecycle, watchCreateOn } from '$lib/stores/agent-chat-lifecycle';
  import { processStore } from '$lib/stores/process.svelte';
  import { agentTurns, readTurnState } from '$lib/stores/agent-turns.svelte';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import { freshConversationNotice, shouldAutoResume } from '$lib/utils/auto-resume';
  import {
    shouldAutoApprove,
    detectPermissionMode,
    buildPermissionResponse,
    buildQuestionResponse,
    questionAnswers,
    buildInterruptRequest,
    buildControlErrorResponse,
    classifyClaudeMessage,
    buildInitializeRequest,
    buildGetSettingsRequest,
    buildSetModelRequest,
    buildSetPermissionModeRequest,
    buildSetEffortRequest,
    parseInitializeResponse,
    parseEffortSetting,
    currentModelChoice,
    autoModeForCliMode,
    CLAUDE_PERMISSION_MODES,
    claudeRateLimitLabel,
  } from '$lib/utils/claude-messages';
  import type {
    ClaudeStreamMessage, ClaudePermissionRequest, ClaudeQuestion, ClaudePermissionMode,
    ClaudeControlResponseMessage, ClaudeSessionControls, ClaudeTurnFailure,
  } from '$lib/utils/claude-messages';
  import {
    createClaudeOutputParser,
    OUTPUT_MISSING_SUBTYPE,
    buildClaudeSpawnArgs,
    buildClaudeUserMessage,
    CLAUDE_INPUT_EOL,
  } from '$lib/utils/claude-pty';
  import type { ClaudeOutputParser } from '$lib/utils/claude-pty';
  import AiChat from '$lib/components/AiChat.svelte';
  import { putBackUnsent } from '$lib/utils/put-back-unsent';
  import PermissionDialog from '$lib/components/PermissionDialog.svelte';
  import AgentCacheNote from './AgentCacheNote.svelte';
  import QuestionDialog from '$lib/components/QuestionDialog.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { recordAgentAttachment } from '$lib/stores/agent-attachment';
  import { closeClaudeProcess } from '$lib/stores/agent-close';
  import { claudeRests, type RestPayload } from '$lib/stores/claude-rests.svelte';
  import { base64ToBytes } from '$lib/utils/base64';
  import { reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
  import { parseResumeRecord, parseResumeRecords, type ResumeRecord } from '$lib/utils/process-resume';
  import { chatRestart, recordFits } from '$lib/stores/resume-records';
  import type { AiChatInit } from '$lib/stores/ai-chat.svelte';
  import ChatQueue from '$lib/components/ai/ChatQueue.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import ThreadHint from '$lib/components/ai/ThreadHint.svelte';
  import ThreadModePicker from '$lib/components/ai/ThreadModePicker.svelte';
  import ChatThreadDiff from '$lib/components/ai/ChatThreadDiff.svelte';
  import {
    parseHandover, handoverNotice, openInTerminalBlocked, requestHandover, handoverRefusalCode,
    HANDOVER_MARKER_SUBTYPE, type ClaudeHandover
  } from '$lib/stores/claude-handover';
  import { chipLabel, waitingCount, type ChatQueueOp, type ChatQueueTarget, type ChatThreadRow } from '$lib/stores/chat-queue';
  import {
    applyAttachedQueue, applyQueueNotification, askForThread, chatQueueStateOf, runQueueOp, takeReadyThreads,
    holdEarly, takeEarly, type QueueNews
  } from '$lib/stores/chat-queue-state.svelte';
  import ClaudeResumeList from '$lib/components/ai/ClaudeResumeList.svelte';
  import { flagsToPassOn, parseResumeCommand, type AskingChat, type ConversationState } from '$lib/stores/claude-conversations';
  import { openedWith } from '$lib/stores/user-open';
  import { briefInArgs, splitBrief } from '$lib/utils/project-brief';
  import { noteCompaction, readClaudeCompactMetadata } from '$lib/utils/chat-compaction';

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
     * path. Unlike ACP there is no agent journal behind this: the daemon replays the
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
     * The resume record's argv (resume-records.ts): spawned as given — the record already carries the
     * stream-json protocol flags, the user's own flags and `--resume <id>`. The daemon synthesised it
     * from the previous CLI's init message, so the new process picks the conversation up.
     */
    resumeArgv?: string[];
    /**
     * Starts this chat again in a fresh overlay, supplied by the overlay stack (only it can close
     * and reopen). Receives the init the one resume path (`chatRestart`) built from the record, or the
     * fresh start when there is none. `quiet`: the same chat, read again from its host (under
     * `sessionManagerId`, when that changed) with nobody having asked for a restart.
     */
    onRestart?: (init: AiChatInit, how?: { quiet?: boolean; sessionManagerId?: string }) => void;
    onClose?: () => void;
    /** Ends the agent (Ctrl+C twice); the ✕ (onClose) only closes the view. */
    onEnd?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
    /**
     * Shows the terminal a handover started (D8: `claude --resume` the daemon spawned) beside this chat, on the same
     * desktop and under the same owner, attached by its process id. Supplied by the overlay stack.
     */
    onOpenTerminal?: (terminalProcessId: string, info: { sessionManagerId?: string; cwd?: string }) => void;
    /** Opens the chat of a thread the daemon has made room for. Supplied by the overlay stack; without it there are none. */
    onOpenThread?: (thread: { threadOf: string; threadItem: string; title: string }, args: string[]) => void;
    /** Brings a thread's chat, by its process id, to the front. */
    onShowThread?: (chatProcessId: string) => void;
    /** The folder this chat works in, as far as the window knows it: whose project `/resume` lists. */
    folder?: string | null;
    /** Opens a conversation the host started in a chat process. Supplied by the overlay stack; without it there is no `/resume`. */
    onResumed?: (chat: { chatProcessId: string; sessionManagerId?: string; cwd?: string }) => void;
    /** Goes to the chat or terminal that has a conversation: null, or why it could not. */
    onShowConversation?: (holder: { processId: string; sessionManagerId?: string; state: ConversationState; title: string }) => Promise<string | null>;
  }

  let { session, args = [], initialPrompt, cwd, sessionManagerId, desktopId, ownerProcessId, attachProcessId,
        recovered = false, resumeArgv, onRestart, onClose, onEnd, onBackground, onInsertCommand, onOpenTerminal, onOpenThread, onShowThread, folder = null, onResumed, onShowConversation }: Props = $props();

  /**
   * The directory the CLI was started in, on its host — what a restart must spawn in. A fresh chat
   * has none and starts in the session's directory; a restart is handed the old one (`cwd` prop),
   * and a recovered or interrupted chat reads it back from the daemon's persisted transcript
   * header. Without it a Resume started wherever the new session happened to be (`~` after a
   * daemon upgrade), and `--resume` looks for the conversation under THAT project.
   */
  let claudeCwd: string | null = null;
  // The shared shell resolves the agent's relative paths, and opens "Terminal here", against this.
  $effect(() => { if (cwd && !session.agentCwd) session.agentCwd = cwd; });

  /**
   * The daemon's prompt queue for this chat (design §6.1): what is typed while Claude is mid-turn waits in the
   * daemon, which writes it to the CLI at the turn's end. Kept on the session — a desktop switch remounts this
   * component — and shared in shape with ACP's (chat-queue-state.svelte.ts).
   */
  const queueState = chatQueueStateOf(untrack(() => session));

  /** What it was told about the project it plans. After a reload the host says it with the attach. */
  let brief = $state.raw(untrack(() => briefInArgs(args)));

  /** See AcpChat: set once a recovered transcript has been read back. */
  let recoveredNotice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>(null);

  /** The CLI's session id, from its init message — live or replayed. */
  let claudeSessionId: string | null = null;
  /** The same, reactive, for the "Open in terminal" action: it needs a conversation to continue. */
  let conversationId = $state<string | null>(null);

  // --- Open in terminal, and Back to chat (design §4.5, D8) -------------------------------------
  // The daemon owns the sequence and the verdicts (process.handover); this chat sends the intent and
  // shows the state it is told.

  /** The daemon's handover state for this chat, while it continues in a terminal. */
  let handover = $state<ClaudeHandover | null>(null);
  /** A handover or Back to chat request is out. */
  let handoverBusy = $state(false);
  /** The daemon refused mid-turn: the user is asked to confirm the Stop. */
  let confirmingStop = $state(false);
  /** After a handover marker in the stream: the conversation the next init must name (else it is a fresh one). */
  let resumedFrom: string | null = null;

  /**
   * The same id, reactive, for what the claude in this chat posts (an interview round, a plan to
   * approve: surfaces are owned by its BEAGLE_PROCESS_ID). A plain mirror rather than making
   * `processId` a $state: teardown reads `processId`, and a signal read there is the batch's old value.
   */
  let surfaceOwner = $state<string | null>(null);

  /** Set while this chat is a finished thread its host stopped: no process, and not over. */
  const rest = $derived(claudeRests.of(surfaceOwner));
  /** A saved record with nothing behind it: read-only. */
  const ended = $derived(!!recovered && !rest);

  const openInTerminalReason = $derived(openInTerminalBlocked({
    sessionId: conversationId,
    connected: session.isConnected && !ended,
    handedOver: handover !== null,
    busy: handoverBusy,
    resting: rest !== null
  }));

  // --- A finished thread its host stopped (docs/design/chat-threads.md §4.3) ----------------------

  /** Shows a chat at rest: its conversation, and a composer that works. What is typed waits in the queue, which wakes it. */
  function showRest(sess: AiChatSession) {
    if (!rest) return;
    sess.messages = sess.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m));
    sess.isConnected = true;
    sess.isProcessing = false;
    sess.pendingPermission = null;
    sess.pendingQuestion = null;
    recoveredNotice = null;
    sess.updateStatus(rest.state === 'waking' ? 'Starting again...' : rest.error ?? 'Finished, stopped to save memory', sess.lastResponse);
  }

  /** Opens this chat anew on its own process id: attached to the CLI that was started again, or on what was kept. */
  function reopen(pid: string, how: { recovered?: boolean } = {}) {
    if (!onRestart) return;
    // Its process and its record go on: only this view of them is replaced.
    lifecycle.requestRestart();
    onRestart({ args, attachProcessId: pid, ...(claudeCwd ? { cwd: claudeCwd } : {}), ...how });
  }

  /*
   * Restore found this chat's CLI running after the connection to its host was replaced (applyAgentRestore). Nothing
   * delivers its output here until it is attached again, and what it said meanwhile was missed: read from the top.
   * Also when this chat already shows it as lost, or as what was kept of it: it runs.
   *
   * The request stands until it can be acted on. An attach that is out may have gone to the connection that was replaced,
   * so its answer proves nothing about this one: it is waited for, unless the request names a newer manager.
   */
  $effect(() => {
    void session.recheckRequest;
    if (!session.recheckPending) return;
    // What wakes this again while a request stands: the chat is bound, or its attach was answered, refused or given up.
    void surfaceOwner; void session.status;
    untrack(() => {
      const pid = session.sessionId;
      if (session.closing || rest || handover || cliExited || !onRestart) { session.takeRecheck(); return; }
      if (!pid || pid !== processId) return;
      const manager = session.recheckManager;
      if (lifecycle.starting && (!manager || manager === sessionManagerId)) return;
      session.takeRecheck();
      lifecycle.requestRestart();
      onRestart({ args, attachProcessId: pid, ...(claudeCwd ? { cwd: claudeCwd } : {}) },
        { quiet: true, ...(manager ? { sessionManagerId: manager } : {}) });
    });
  });

  /** What is sent to a chat at rest goes into its queue. The queue shows it as a message once it is really sent. */
  function queueInstead(sess: AiChatSession, content: string, messageId: string | null) {
    if (messageId) sess.messages = sess.messages.filter((m) => m.id !== messageId);
    sess.isProcessing = false;
    void handleQueueMessage(sess, content, false);
  }

  /** The handover's standing notice replaces the recovered one while the chat is in a terminal. */
  const shownNotice = $derived(handover ? handoverNotice(handover, () => { void backToChat(); }) : recoveredNotice);

  function systemNote(content: string) {
    session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'system', content, timestamp: new Date() }];
  }

  /** Applies a handover state the daemon sent (reply, notification, transcript). Null: it is over. */
  function applyHandover(raw: unknown) {
    handover = parseHandover(raw);
    session.agentMayRun = handover !== null;
    if (handover) {
      session.isConnected = false;
      session.isProcessing = false;
      session.updateStatus(handover.state === 'terminal-exited' ? 'Terminal exited' : 'In a terminal', session.lastResponse);
    }
  }

  /** "Open in terminal": hand this chat's conversation to `claude --resume` in a terminal. */
  async function openInTerminal(confirmStop = false) {
    confirmingStop = false;
    const chatId = processId;
    if (!chatId || handoverBusy || handover) return;
    handoverBusy = true;
    const outcome = await requestHandover({ processId: chatId, sessionManagerId, to: 'terminal', confirmStop });
    handoverBusy = false;
    if (!outcome.ok) {
      if (!confirmStop && handoverRefusalCode(outcome.error) === 'turn-running') {
        // The daemon never stops a turn on its own: the user decides.
        confirmingStop = true;
      } else {
        systemNote(`Could not continue in a terminal: ${outcome.error.message}`);
      }
      flushSync();
      return;
    }
    applyHandover(outcome.value.handover);
    flushSync();
    // Read back through a fresh binding: the guard above narrowed `handover` to null.
    const now: ClaudeHandover | null = parseHandover(outcome.value.handover);
    if (now?.terminalProcessId) {
      onOpenTerminal?.(now.terminalProcessId, {
        ...(sessionManagerId ? { sessionManagerId } : {}),
        ...(now.cwd ? { cwd: now.cwd } : {})
      });
    }
  }

  /** "Back to chat": the daemon resumes the conversation over stream-json; this chat reopens attached to it. */
  async function backToChat() {
    const chatId = processId;
    if (!chatId || handoverBusy || !handover?.canReturn) {
      // Never a silent no-op: the button was shown enabled, so say which precondition this instance did not meet.
      console.warn('[claude-handover] Back to chat did nothing', JSON.stringify({ chatId, busy: handoverBusy, handover: handover?.state ?? null, canReturn: handover?.canReturn ?? null }));
      return;
    }
    handoverBusy = true;
    const outcome = await requestHandover({ processId: chatId, sessionManagerId, to: 'chat' });
    handoverBusy = false;
    if (!outcome.ok || !outcome.value.chatProcessId) {
      systemNote(`Could not come back to the chat: ${outcome.ok ? 'no chat was started' : outcome.error.message}`);
      flushSync();
      return;
    }
    // The old CLI is gone: closing this chat (the reopen below) discards its transcript, which the new chat carries.
    cliExited = true;
    const cwdBack = outcome.value.cwd ?? handover?.cwd ?? claudeCwd ?? cwd;
    onRestart?.({ args, attachProcessId: outcome.value.chatProcessId, ...(cwdBack ? { cwd: cwdBack } : {}) });
  }

  /**
   * This chat's resume record, as the daemon that ran the CLI keeps it (`process:interrupted`
   * `resumable`, `process:transcript` `resume`). What Resume runs; none means Start over.
   */
  let resumeRecord: ResumeRecord | null = null;

  /** The message tail and the button, from whether a record can resume this chat. */
  function resumeSentence(): string {
    return recordFits('claude', resumeRecord)
      ? 'Resume continues the same conversation in a new process.'
      : 'Close this chat to discard it, or Start over for a new conversation.';
  }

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

  /**
   * The session daemon restarted under this chat's CLI (`process:interrupted`). Plain, and the
   * component's own copy of `session.daemonRestarted`: the close that reads it runs after
   * `session.close()` has reset the session. From then on the chat is what restore makes of the
   * same casualty after a reload — there is no process to kill, and closing discards its persisted
   * stream instead.
   */
  let daemonRestarted = false;

  /** The CLI a restart of this chat replaces (it died with the daemon, or was read back from its transcript). */
  let cutOffProcessId: string | null = null;

  /** Resumed by itself once: a chat a server replace cut off mid-turn (the daemon's verdict, auto-resume.ts). */
  let autoResumed = false;
  function autoResumeIfCutOff(continuable: unknown) {
    if (autoResumed || !recordFits('claude', resumeRecord) || !shouldAutoResume(continuable, true) || !recoveredNotice?.onRestart) return;
    autoResumed = true;
    console.info('[claude] resuming a chat the session server replace cut off, by itself');
    const resume = recoveredNotice.onRestart;
    queueMicrotask(resume);
  }

  /**
   * The CLI exited (a live `process:exited`). The chat stays as history over the daemon's kept
   * transcript; closing it then discards that transcript (`process:transcript {forget}`) instead of
   * killing a process that is no longer there. An exit never forgets the record by itself.
   */
  let cliExited = false;

  /** It went with the process that runs terminals and chats, not with the daemon: only the sentence differs. */
  let lostWithTerminalHost = false;

  /**
   * Shows the chat as a daemon-restart casualty: history with nothing behind it, a standing notice,
   * and the restart — `--resume` when the CLI's conversation id is known (AGENTS.md: "Restart is
   * the reporter's act"). Reached from `process:interrupted`, and from a remount of a chat it
   * already happened to.
   */
  function showDaemonRestarted(sess: AiChatSession) {
    daemonRestarted = true;
    cutOffProcessId ??= processId;
    claudeSessionId ??= sess.daemonRestarted?.agentSessionId ?? null;
    resumeRecord ??= parseResumeRecord(sess.daemonRestarted?.resume);
    // Whatever was streaming is history: nothing will finish it.
    sess.messages = sess.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m));
    sess.isConnected = false;
    sess.agentMayRun = false;
    sess.isProcessing = false;
    // Nothing can answer a prompt now; leaving it up invited a click into a dead pipe.
    sess.pendingPermission = null;
    sess.pendingQuestion = null;
    sess.updateStatus('Session daemon restarted', sess.lastResponse);
    recoveredNotice = {
      message: (lostWithTerminalHost
        ? 'This Claude session ended because the background process that ran it stopped. '
        : 'This Claude session ended when the background service restarted. ') + resumeSentence(),
      ...restartOffer()
    };
    // From a WS handler or a setup: written directly, flushed after (flush-sync rule).
    flushSync();
  }

  /**
   * The restart offer: the one resume path's answer for this chat's record (Resume), or a fresh CLI
   * with the chat's own flags in its own directory (Start over).
   */
  /**
   * This chat was handed over to its restarted self. The restart keeps the slot, so a second one from here (the
   * automatic resume, whose reads were still out when the user pressed the button) would close the new chat and
   * end the agent it had started.
   */
  let restarted = false;
  function restartOffer(): Pick<NonNullable<typeof recoveredNotice>, 'onRestart' | 'restartLabel'> {
    if (!onRestart) return {};
    const fresh = (): AiChatInit => ({ args, ...(claudeCwd ? { cwd: claudeCwd } : {}) });
    return {
      onRestart: () => {
        if (restarted) return;
        restarted = true;
        lifecycle.requestRestart();
        // The restart names the CLI it replaces (`continueOf`): the daemon takes that one's shutdown-ledger record, and
        // when a replace cut it off mid-turn the spawn's answer says what to send to continue (`continue`).
        const init = chatRestart('claude', resumeRecord, fresh()).init;
        onRestart(cutOffProcessId ? { ...init, continueOf: cutOffProcessId } : init);
      },
      restartLabel: chatRestart('claude', resumeRecord, fresh()).label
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
      result?: {
        found?: boolean; chunks?: string[]; lastActivity?: string; cwd?: string; resume?: unknown; continuable?: unknown;
        queue?: unknown; handover?: unknown; rest?: unknown;
      };
    }>('process:transcript', { processId: pid, sessionManagerId }, { timeoutMs: 20_000 });

    const result = outcome.ok ? outcome.value.result : undefined;
    // The prompts it had queued, kept for its restart (which takes them over). Shown, editable, never sent from here.
    if (result?.queue) applyAttachedQueue(queueState, result.queue);
    cutOffProcessId ??= pid;
    if (result?.cwd) { claudeCwd = result.cwd; session.agentCwd = result.cwd; }
    resumeRecord = parseResumeRecord(result?.resume) ?? resumeRecord;
    // At rest: not over, so no Resume to press. Its next message starts it again.
    const resting = outcome.ok && claudeRests.set(pid, result?.rest) !== null;
    if (resting) queueState.queueSupported = true;
    if (!resting && (!outcome.ok || !result?.found)) {
      flushSync(() => {
        sess.isConnected = false;
        sess.updateStatus('Transcript unavailable', sess.lastResponse);
        recoveredNotice = {
          message: outcome.ok
            ? 'This Claude session has ended, and its transcript was not kept. '
              + 'Close this chat to discard it.'
            : `This Claude session has ended; its transcript could not be read (${outcome.error.message}).`,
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
      for (const chunk of result?.chunks ?? []) {
        try {
          parseOutputLines(parser, base64ToBytes(chunk), helpers);
        } catch {
          // One undecodable chunk does not cost the transcript.
        }
      }
      parseOutputLines(parser, null, helpers);
      if (resting) {
        replaying = false;
        showRest(sess);
        return;
      }
      // Whatever the parser left streaming is history: nothing will finish it.
      sess.messages = sess.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m));
      sess.isConnected = false;
      sess.isProcessing = false;
      sess.pendingPermission = null;
      sess.pendingQuestion = null;
      sess.updateStatus('Saved record (read-only)', sess.lastResponse);
      recoveredNotice = {
        message: 'Saved record — this Claude session has ended (it exited, or the background service restarted). '
          + resumeSentence(),
        ...restartOffer()
      };
    });
    // Continuing in a terminal (D8): the chat is not over, it is elsewhere — the handover notice, not the recovered one.
    if (result?.handover) {
      flushSync(() => applyHandover(result.handover));
      return;
    }
    // A replace cut it off mid-turn: it comes back by itself, and the daemon says what to send to continue.
    if (!resting) autoResumeIfCutOff(result?.continuable);
  }

  const providerConfig: AiChatProviderConfig = {
    title: 'Claude Chat',
    agent: 'claude',
    assistantLabel: 'Claude',
    emptyStateText: 'Start a conversation with Claude.',
  };

  /**
   * What this chat answers on its own. From the args until the CLI reports its mode (on
   * `initialize`, `init` and every `status`) — from then on the CLI's, which the picker can change
   * under a running chat, and which a reload reads back from the replayed status records.
   */
  let cliAutoMode = $state<ClaudePermissionMode | null>(null);
  const permissionMode = $derived(cliAutoMode ?? detectPermissionMode(args));

  // --- session controls: model, effort, permission mode, slash commands -----------------------
  // All of it is asked of the CLI over its own stream (claude-messages.ts § session controls):
  // what it offers is what the pickers show, and what it reports is what they say.

  /** `initialize`'s answer: the commands and models this CLI offers. Null until it answers. */
  let controls = $state<ClaudeSessionControls | null>(null);
  /** The model id the CLI runs, from `init` or a `set_model` answer. */
  let runningModel = $state<string | undefined>(undefined);
  /** The entry the user picked — `default` and `opus` can resolve to the same model. */
  let chosenModel = $state<string | null>(null);
  /** The session's effort level; null is the CLI's default. */
  let effort = $state<string | null>(null);
  let cliPermissionMode = $state<string | null>(null);
  /** The process the controls were last asked of: once per bound CLI. Plain: nothing renders it. */
  let controlsRequestedFor: string | null = null;
  /** This chat's control requests awaiting an answer, by request id. A replayed answer matches none. */
  const pendingControls = new Map<string, (answer: ClaudeControlResponseMessage) => void>();
  const MAX_PENDING_CONTROLS = 16;

  const modelChoice = $derived(controls ? currentModelChoice(controls.models, runningModel, chosenModel) : null);
  const permissionModes = $derived(CLAUDE_PERMISSION_MODES.filter(
    (m) => !m.needsAutoMode || modelChoice?.supportsAutoMode || m.value === cliPermissionMode));
  /** `/resume` needs a host to ask and somewhere to open what it starts. */
  const canResume = $derived(!!sessionManagerId && !!onResumed && !!onShowConversation);
  const RESUME_COMMAND = { name: 'resume', description: 'Open an earlier conversation of this project: /resume [id, or words to search for]' };
  const slashCommands = $derived([
    ...(controls?.commands ?? []).filter((c) => c.name !== RESUME_COMMAND.name).map((c) => ({
      name: c.name, description: c.description, input: c.argumentHint ? { hint: c.argumentHint } : null,
    })),
    ...(canResume ? [RESUME_COMMAND] : [])
  ]);
  const controlsEnabled = $derived(controls !== null && !recovered && !rest);

  let processId: string | null = null;
  /** Compactions seen in this chat's stream, and whether the last one is still running. Plain: handlers only. */
  let claudeCompactions = 0;
  let claudeCompactionRunning = false;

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

  /**
   * @param fromQuiet The burst went quiet (not: the user spoke). Only then is the spinner set from
   * the daemon's turn state (B11): a replayed transcript cannot say whether its last turn is still
   * open, and the attach reply's snapshot can. When the user spoke, their new prompt is the newer
   * fact and the snapshot predates it.
   */
  function endReplay(fromQuiet = false) {
    const wasReplaying = replaying;
    replaying = false;
    if (replayQuietTimer !== null) clearTimeout(replayQuietTimer);
    replayQuietTimer = null;
    if (!wasReplaying) return;
    const turn = fromQuiet && processId ? agentTurns.stateOf(processId) : undefined;
    if (turn && !session.turnAbandoned) {
      session.isProcessing = turn.running;
      if (!turn.running) {
        session.messages = session.messages.map((m) => m.isStreaming ? { ...m, isStreaming: false } : m);
        session.updateStatus(session.isConnected ? 'Ready' : 'Disconnected', session.lastResponse);
      }
      flushSync();
    }
    raiseUnsettledReplayedPrompt();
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
    replayQuietTimer = setTimeout(() => endReplay(true), REPLAY_QUIET_MS);
  }

  /** Silence budget for a reattach — see the same constant in AcpChat. */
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

  /** The resume record's argv the next spawn runs, if any. Plain: read by the lifecycle's send. */
  let nextResume: string[] | undefined;

  /**
   * Spawn / attach / bind / close — the machine all three agent chats share
   * (agent-chat-lifecycle.ts). Claude's "create" is a pipes `process:spawn` (whose correlation id
   * the process store mints) and its attach a `process:attach`; a close kills the CLI — or, for a
   * recovered chat, discards its persisted stream. The lifecycle owns the deadlines on both, the
   * binding on the spawn's own id, and the kill of a CLI whose spawn a closed chat abandoned.
   */
  const lifecycle = createAgentChatLifecycle({
    label: 'Claude',
    what: '/claude chat',
    get sessionManagerId() { return sessionManagerId; },
    createSilenceMs: SPAWN_SILENCE_MS,
    attachSilenceMs: ATTACH_SILENCE_MS,
    sendCreate() {
      session.startingCli = { resume: !!nextResume, continuation: null };
      // The stream-json flags belong to this component's protocol, not to the user's request:
      // this file is the parser that requires them. Callers pass only their own flags (--model,
      // permission modes) in `args`. A resume runs its record's argv as given: the daemon built it
      // from this protocol's own spawn, so the flags are already there, with `--resume <id>`.
      const argv = nextResume ?? ['claude', ...buildClaudeSpawnArgs(args)];
      return processStore.spawnProcess(
        sessionManagerId!,
        argv[0],
        80,
        24,
        argv.slice(1),
        // No PTY. The CLI speaks JSONL over stdin/stdout, so a terminal buys nothing and costs
        // correctness: under one it cannot see piped input and refuses to start, and satisfying
        // that with a command-line prompt makes it answer once and exit rather than hold a chat.
        false,
        // A restart's directory; a fresh chat passes none and the daemon uses the session's own.
        cwd || undefined,
        undefined,
        undefined,
        // A restart of a CLI a stop or replace cut off: the daemon takes its ledger record (and says how to continue).
        typeof session.init?.continueOf === 'string' && session.init.continueOf ? session.init.continueOf : undefined,
        // A restart of a recovered chat takes over its prompt queue: the daemon moves it once the new CLI says which
        // conversation it runs, and drains it only if that is the one the --resume named.
        typeof session.init?.restartOf === 'string' && session.init.restartOf ? session.init.restartOf : undefined,
        undefined,
        openedWith(session.init),
        undefined,
        threadStart()
      );
    },
    /**
     * No takeover: a reload re-attaches through the same GUI bridge client, which the daemon
     * always allows. A live holder that is not us is another window, and the daemon refuses that
     * with code 'held-elsewhere' (handled in setup) rather than stealing the pipe — and its
     * replay-from-top — from under it. The correlation id buys the `rpc:progress` heartbeat, so a
     * slow replay restarts the budget instead of failing it.
     */
    sendAttach(targetProcessId) {
      reattachFailure = null;
      // Everything the daemon sends back first is the ring, replayed from the top — history.
      replaying = true;
      const correlationId = crypto.randomUUID();
      send('process:attach', { processId: targetProcessId, sessionManagerId, correlationId });
      return correlationId;
    },
    // A recovered chat has no process to kill — its persisted stream is what closing discards.
    // Either way the record is forgotten by the close's ANSWER (agent-close), never alongside it.
    // So has one the daemon restart took (`daemonRestarted`): its process is gone with that daemon.
    // An exited CLI (`cliExited`) likewise: nothing to kill, and its kept transcript is what Close discards.
    close(pid) { void closeClaudeProcess(pid, sessionManagerId, { recovered: recovered || daemonRestarted || cliExited || claudeRests.of(pid) !== null }); },
    forgetRecord(pid) { send('desktop:forgetAttachment', { id: pid }); },
    // Refused: nothing was spawned, so there is nothing to stop.
    watchCreate: watchCreateOn({ created: 'process:spawned', idField: 'processId', refusedOn: ['process:error'] }),
    /**
     * This chat's spawn was answered while it was unmounted (a tab or desktop switch in the
     * second a spawn takes). The CLI is running; record it on the desktop now, under the chat
     * slot's own owner, so a reload restores it even if this chat is never shown again. The
     * process store has already registered the process (its own `process:spawned` handler is
     * store-level), and output the CLI writes meanwhile is held by the store until the remount
     * subscribes. The remount binds it (`takeAnswered`).
     */
    recordUnmountedBinding(pid) {
      if (desktopId) recordAgentAttachment(desktopId, pid, 'claude', 'claude', ownerProcessId, sessionManagerId, claudeCwd || cwd);
    }
  }, {
    onSilent(kind, retry) {
      if (kind === 'create') {
        failSpawn('Could not start Claude: no reply from the session server.');
        return;
      }
      session.isConnected = false;
      session.updateStatus('Could not reattach', session.lastResponse);
      reattachFailure = {
        message: 'Reattach could not be confirmed — no output arrived from the CLI.',
        // No desktop:forgetAttachment: unconfirmed is not dead, and the CLI is probably still
        // running. Deleting the record here is how a live agent becomes unreachable.
        onRetry: retry
      };
      flushSync();
    }
  }, {
    // The chat's session, read at each use: the start in flight is the session's, not this mount's.
    get pendingStart() { return session.pendingStart; },
    set pendingStart(v) { session.pendingStart = v; },
    get replacedAttempts() { return session.replacedAttempts; },
    get keepOnHost() { return session.keepOnHost; },
    set agentMayRun(v: boolean) { session.agentMayRun = v; }
  });

  /** No reply and no progress within the budget, or the link dropped: say so, don't wait. */
  function failSpawn(message: string) {
    if (processId) return;
    session.isConnected = false;
    session.isProcessing = false;
    session.updateStatus('Failed to start', session.lastResponse);
    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'system',
      content: message,
      timestamp: new Date()
    }];
    flushSync();
  }

  /**
   * Spawns the CLI. With a resume record's argv it continues the CLI's own conversation; a CLI that
   * refuses it exits before its init message, and the exit handler then calls this again without
   * one (a fresh session — the replayed transcript stays above it).
   */
  function spawn(resume: string[] | undefined) {
    nextResume = resume && resume.length > 0 ? resume : undefined;
    lifecycle.create();
  }

  /** The attach is proven: a reply arrived, or the ring replayed its first byte. */
  function confirmAttached() {
    // The replay follows the attach's answer; its quiet window starts here, so an empty ring
    // (nothing to replay) still ends it.
    noteReplayActivity();
    requestControls();
    if (!lifecycle.starting && session.isConnected) return;
    lifecycle.confirmAttach();
    // flushSync: reached from a WS output callback and from a message handler alike — paint now.
    flushSync(() => {
      reattachFailure = null;
      session.isConnected = true;
      session.updateStatus('Reattached', session.lastResponse);
    });
  }

  /**
   * Writes to the CLI's stdin. Returns the write's correlation id (null with no process): a
   * refusal of it comes back as a `process:error` carrying that id ({@link handleInputRefused}).
   * Every write that is not a prompt is remembered among the last few, so its refusal is this
   * chat's; a prompt is remembered by {@link sendPrompt}.
   */
  function sendResponse(content: string, opts?: { turnStart?: boolean }): string | null {
    if (!processId) return null;
    // Name the owning session manager: without it the backend routes to the DEFAULT one, which
    // sends a remote/non-default chat's prompts and permission answers to the wrong daemon.
    const id = processStore.sendInput(processId, content, sessionManagerId, opts);
    if (!opts?.turnStart) {
      otherInputIds.push(id);
      if (otherInputIds.length > MAX_OTHER_INPUT_IDS) otherInputIds.shift();
    }
    return id;
  }

  /**
   * The last prompt this chat sent (a turn start, B11): its write's id, its text, and the id of
   * the user message it shows — what a refusal takes back. Plain: nothing renders it.
   */
  let lastPrompt: { correlationId: string; text: string; messageId: string | null } | null = null;
  /** Ids of the last few non-prompt writes (answers, interrupts): their refusal is this chat's too. */
  const otherInputIds: string[] = [];
  const MAX_OTHER_INPUT_IDS = 8;
  /**
   * The prompt the user answered last, until the CLI shows it is over ({@link settleAnswered}). Its dialog closes with
   * the click, and a refused answer leaves the CLI blocked on it: the refusal puts it back. Plain: nothing renders it.
   */
  let answeredPrompt: {
    correlationId: string; permission?: ClaudePermissionRequest; question?: ClaudeQuestion; draft?: Record<string, unknown>;
  } | null = null;

  /** The CLI withdrew it, or its turn ended: a refusal that comes after this must not ask it again. */
  function settleAnswered(requestId?: string) {
    const asked = answeredPrompt?.permission ?? answeredPrompt?.question;
    if (requestId === undefined || asked?.requestId === requestId) answeredPrompt = null;
  }

  /**
   * The prompt on screen again because its answer was refused, and why: its dialog says so and can be dismissed. A
   * question comes back with what was filled in (`draft`).
   */
  let refusedPrompt = $state<{ requestId: string; why: string; draft?: Record<string, unknown> } | null>(null);
  const refusalOf = (requestId: string) => (refusedPrompt?.requestId === requestId ? refusedPrompt : null);

  /**
   * Puts a prompt whose answer was refused back up. Never over one asked since: that one waits. Nor after Stop, whose
   * interrupt withdraws what the turn asked.
   */
  function askAgain(correlationId: string, why: string) {
    const answered = answeredPrompt?.correlationId === correlationId ? answeredPrompt : null;
    if (!answered) return;
    answeredPrompt = null;
    if (session.pendingPermission || session.pendingQuestion || session.turnAbandoned) return;
    if (answered.permission) session.pendingPermission = answered.permission;
    else if (answered.question) session.pendingQuestion = answered.question;
    refusedPrompt = { requestId: (answered.permission ?? answered.question)!.requestId, why, draft: answered.draft };
  }

  /** Closes a prompt that cannot be answered from here (another window holds the chat, or the link stays down). */
  function dismissPrompt() {
    session.pendingPermission = null;
    session.pendingQuestion = null;
  }

  /** Sends a prompt: the write that starts a turn, which the daemon counts. */
  function sendPrompt(text: string, messageId: string | null): boolean {
    const id = sendResponse(buildClaudeUserMessage(text), { turnStart: true });
    if (id) lastPrompt = { correlationId: id, text, messageId };
    return !!id;
  }

  /**
   * One of this chat's writes was refused (or may not have landed). Says why — worded from the
   * code, never from the daemon's text — gives a refused prompt back, and lets the spinner say
   * what the daemon says about the turn.
   */
  function handleInputRefused(payload: { correlationId?: string; code?: string | null }) {
    const id = payload.correlationId;
    if (!id) return;
    const isPrompt = lastPrompt?.correlationId === id;
    const otherAt = otherInputIds.indexOf(id);
    if (!isPrompt && otherAt < 0) return;
    if (otherAt >= 0) otherInputIds.splice(otherAt, 1);
    if (payload.code === 'resting' && isPrompt && lastPrompt) {
      // Its host was just stopping it: the message waits in the queue, and starts it again.
      const prompt = lastPrompt;
      lastPrompt = null;
      queueInstead(session, prompt.text, prompt.messageId);
      flushSync();
      return;
    }

    const uncertain = payload.code === 'delivery-uncertain';
    const reason = payload.code === 'held-elsewhere' ? 'This chat is attached in another window.'
      : payload.code === 'process-exited' || payload.code === 'not-found' ? 'Claude is no longer running in this chat.'
      : payload.code === LINK_DOWN_CODE ? 'The link to the BeagleTerm backend is down.'
      : !session.isConnected ? 'Not connected to the host.'
      : 'Claude did not take the message.';
    const line = uncertain
      ? 'May not have been sent. Open the transcript to check before sending it again.'
      : isPrompt ? `Not sent. ${reason}` : `Your answer was not sent. ${reason}`;

    // One that may have arrived is not asked again: a second answer would reach a CLI that has moved on.
    const gone = payload.code === 'process-exited' || payload.code === 'not-found';
    if (!uncertain && !gone) askAgain(id, line);
    let messages = session.messages;
    if (isPrompt && lastPrompt) {
      const prompt = lastPrompt;
      lastPrompt = null;
      // The prompt goes back where it was typed — unless something new is being typed there,
      // which is never overwritten; then the unsent message stays above the line.
      if (!session.inputValue.trim()) {
        if (prompt.messageId) messages = messages.filter((m) => m.id !== prompt.messageId);
        session.inputValue = prompt.text;
      }
    }
    session.messages = [...messages, { id: crypto.randomUUID(), role: 'system', content: line, timestamp: new Date() }];
    // What the daemon says, not what the optimistic send assumed: a prompt refused while an
    // earlier turn still runs leaves the chat working.
    session.isProcessing = processId ? agentTurns.stateOf(processId)?.running ?? false : false;
    if (!session.isProcessing) session.updateStatus(session.isConnected ? 'Ready' : 'Disconnected', session.lastResponse);
    flushSync();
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
  function answerPermission(request: ClaudePermissionRequest, allowed: boolean, always = false): string | null {
    return sendResponse(buildPermissionResponse(request, allowed, always) + CLAUDE_INPUT_EOL);
  }

  function sendPermissionResponse(allowed: boolean, always = false) {
    const request = session.pendingPermission;
    session.pendingPermission = null;
    if (!request) return;
    const correlationId = answerPermission(request, allowed, always);
    if (correlationId) answeredPrompt = { correlationId, permission: request };
    else noteUndelivered('permission answer');
  }

  /** `content`: the card's values; null when the user cancelled it. */
  function sendQuestionResponse(content: Record<string, unknown> | null) {
    const question = session.pendingQuestion;
    session.pendingQuestion = null;
    if (!question) return;
    const correlationId = sendResponse(buildQuestionResponse(question, content && questionAnswers(question, content)) + CLAUDE_INPUT_EOL);
    if (correlationId) answeredPrompt = { correlationId, question, ...(content ? { draft: content } : {}) };
    else noteUndelivered('answer');
  }

  /** Sends a control request and remembers who takes its answer. False when nothing was sent. */
  function sendControl(build: (id: string) => string, onAnswer: (answer: ClaudeControlResponseMessage) => void): boolean {
    const id = crypto.randomUUID();
    if (!sendResponse(build(id) + CLAUDE_INPUT_EOL)) return false;
    pendingControls.set(id, onAnswer);
    // An answer that never comes (the CLI exited) must not hold its entry forever.
    if (pendingControls.size > MAX_PENDING_CONTROLS) pendingControls.delete(pendingControls.keys().next().value!);
    return true;
  }

  /**
   * The CLI is up and takes prompts: it answered `initialize`, or announced itself (its init), whichever came first.
   * An init comes again with every turn, so all of this is safe to repeat.
   */
  function cliReady(model?: string) {
    onLiveInit?.();
    session.isConnected = true;
    session.updateStatus(model ? `Connected (${model})` : 'Connected', session.lastResponse);

    // Not on a reattach: a replayed init must not re-send a prompt the CLI already
    // answered — its reply is in the replayed transcript.
    if (initialPrompt && !attachProcessId && !session.initialPromptSent) {
      session.initialPromptSent = true;
      session.isProcessing = true;
      session.updateStatus('Thinking...', session.lastResponse);
      const promptMessageId = crypto.randomUUID();
      session.messages = [...session.messages, {
        id: promptMessageId,
        role: 'user',
        content: initialPrompt,
        timestamp: new Date()
      }];
      // Echoing the prompt into the transcript is not sending it. Without this write
      // `/claude <prompt>` renders the user's message and then waits on "Thinking..."
      // forever, because the CLI was never given the prompt.
      sendPrompt(initialPrompt, promptMessageId);
    }
  }

  /** Asks the bound CLI what it offers and how it is set. Once per process. */
  function requestControls() {
    if (!processId || recovered || rest || controlsRequestedFor === processId) return;
    controlsRequestedFor = processId;
    sendControl(buildInitializeRequest, (answer) => {
      // The CLI sends its init only once it has a prompt, so this answer is what says a new chat can take one.
      // One that refused its `--resume` never answers: it exits.
      // Not `isConnected` alone: any first byte of output sets that, this answer's included.
      if (awaitingReady || !session.isConnected) cliReady();
      const parsed = answer.ok ? parseInitializeResponse(answer.response) : null;
      if (!parsed) return;
      controls = parsed;
      if (parsed.permissionMode) applyCliPermissionMode(parsed.permissionMode);
    });
    sendControl(buildGetSettingsRequest, (answer) => {
      if (answer.ok) effort = parseEffortSetting(answer.response);
    });
  }

  function applyCliPermissionMode(mode: string) {
    cliPermissionMode = mode;
    cliAutoMode = autoModeForCliMode(mode);
  }

  /** A setting the CLI refused: said in the transcript, in the CLI's words. */
  function noteControlRefused(what: string, error: string | undefined) {
    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'system',
      content: `Claude did not change the ${what}${error ? `: ${error}` : '.'}`,
      timestamp: new Date()
    }];
  }

  function chooseModel(value: string) {
    if (!value || value === modelChoice?.value) return;
    const previous = chosenModel;
    chosenModel = value;
    const sent = sendControl((id) => buildSetModelRequest(id, value), (answer) => {
      if (!answer.ok) { chosenModel = previous; noteControlRefused('model', answer.error); return; }
      const model = answer.response?.model;
      if (typeof model === 'string' && model) runningModel = model;
    });
    if (!sent) chosenModel = previous;
  }

  function chooseEffort(value: string) {
    const next = value || null;
    if (next === effort) return;
    const previous = effort;
    effort = next;
    const sent = sendControl((id) => buildSetEffortRequest(id, next), (answer) => {
      if (!answer.ok) { effort = previous; noteControlRefused('effort level', answer.error); }
    });
    if (!sent) effort = previous;
  }

  function choosePermissionMode(value: string) {
    if (!value || value === cliPermissionMode) return;
    const previous = cliPermissionMode;
    cliPermissionMode = value;
    const sent = sendControl((id) => buildSetPermissionModeRequest(id, value), (answer) => {
      if (answer.ok) { applyCliPermissionMode(value); return; }
      cliPermissionMode = previous;
      noteControlRefused('permission mode', answer.error);
    });
    if (!sent) cliPermissionMode = previous;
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

  /** The CLI said the user stopped the running turn: the error its `result` then reports is not a failure. */
  let turnInterrupted = false;

  const MAX_FAILURE_CHARS = 500;

  /** Says in the transcript that a turn failed, and why. */
  function noteTurnFailed({ reason }: ClaudeTurnFailure) {
    // A refused API call arrives as Claude's own message and again as the reason.
    const said = session.messages.findLast((m) => m.role === 'assistant')?.content.trim();
    const short = reason.length > MAX_FAILURE_CHARS ? `${reason.slice(0, MAX_FAILURE_CHARS - 1)}…` : reason;
    systemNote(reason && reason !== said ? `This turn failed: ${short}` : 'This turn failed.');
  }

  function processClaudeJson(msg: ClaudeStreamMessage, helpers: AiChatHelpers) {
    switch (msg.type) {
      case 'system':
        if (msg.permissionMode) applyCliPermissionMode(msg.permissionMode);
        if (msg.subtype === HANDOVER_MARKER_SUBTYPE) {
          // The daemon's mark where this chat goes on with a conversation: the init that follows must name the same one.
          // It says what is above; without that it came back from a terminal (D8), and what happened there is in
          // Claude's conversation, not in this transcript.
          resumedFrom = msg.sessionId ?? null;
          systemNote(msg.detail ?? 'Continued in a terminal. What happened there is part of the conversation but is not shown here.');
          break;
        }
        if (msg.subtype === OUTPUT_MISSING_SUBTYPE) {
          systemNote(`Part of this chat is not shown here (${msg.detail}).`);
          break;
        }
        // Compaction is reported as a status (`compacting`) and then a boundary. One line in the
        // transcript, written at the start and rewritten at the end (chat-compaction.ts).
        if (msg.subtype === 'status' && msg.status === 'compacting') {
          if (!claudeCompactionRunning) claudeCompactions++;
          claudeCompactionRunning = true;
          noteCompaction(session, { id: `claude-${claudeCompactions}`, phase: 'running' });
        } else if (msg.subtype === 'compact_boundary') {
          if (!claudeCompactionRunning) claudeCompactions++;
          claudeCompactionRunning = false;
          noteCompaction(session, {
            id: `claude-${claudeCompactions}`, phase: 'completed', ...readClaudeCompactMetadata(msg.compactMetadata)
          });
        }
        if (msg.subtype === 'init') {
          if (resumedFrom !== null) {
            if (msg.sessionId && msg.sessionId !== resumedFrom) {
              systemNote('Claude could not resume the conversation from the terminal, so this is a new session.');
            }
            resumedFrom = null;
          }
          if (msg.sessionId) { claudeSessionId = msg.sessionId; conversationId = msg.sessionId; }
          if (msg.model) runningModel = msg.model;
          session.stats.recordModel(msg.model);
          cliReady(msg.model || 'unknown');
        }
        break;

      case 'assistant':
        // The user stopped this turn and it was settled locally (the interrupt went unconfirmed):
        // its late output must not flip the chat back to working.
        if (session.turnAbandoned) break;
        if (msg.message) {
          const blocks = msg.message.content;
          const toolUses = blocks.filter((c) => c.type === 'tool_use');
          for (const t of toolUses) session.stats.recordToolStart(t.name, t.id);
          session.stats.recordModel(msg.message.model);
          // A model call's input side is the whole conversation it was sent: the context fill.
          const u = msg.message.usage;
          if (u?.input_tokens !== undefined && !msg.subagent) {
            session.stats.recordContext(u.input_tokens + (u.cache_read_input_tokens ?? 0) + (u.cache_creation_input_tokens ?? 0));
          }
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

          if (content && !msg.subagent) {
            helpers.setActiveTool(null);
            session.updateStatus('Responding...', session.lastResponse);
            const cliMessageId = msg.message.id;
            const isStreaming = msg.message.stop_reason === null;
            const existing = cliMessageId ? session.messages.findLast((m) => m.cliMessageId === cliMessageId) : undefined;
            if (existing) {
              existing.content += `\n\n${content}`;
              existing.isStreaming = isStreaming;
            } else {
              // The next message: what came before it is complete, and stays.
              session.messages = [...session.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m)), {
                id: crypto.randomUUID(),
                role: 'assistant',
                content,
                timestamp: new Date(),
                isStreaming,
                ...(cliMessageId ? { cliMessageId } : {})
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
          sendResponse(buildQuestionResponse(msg.question, null) + CLAUDE_INPUT_EOL);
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
        settleAnswered(msg.requestId);
        if (session.pendingPermission?.requestId === msg.requestId) session.pendingPermission = null;
        if (session.pendingQuestion?.requestId === msg.requestId) session.pendingQuestion = null;
        break;

      case 'user':
        // A terminal's conversation opened as this chat: its prompts come seeded from Claude's transcript.
        if (msg.seededText) session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content: msg.seededText, timestamp: new Date() }];
        if (msg.interrupted) turnInterrupted = true;
        settleReplayedPrompts(msg.toolResultIds);
        for (const _ of msg.toolResultIds) session.stats.recordToolEnd();
        break;

      case 'rate_limit':
        session.stats.recordQuota({
          label: claudeRateLimitLabel(msg.rateLimitType),
          remainingPct: msg.utilization !== undefined ? Math.max(0, (1 - msg.utilization) * 100) : undefined,
          resetsAt: msg.resetsAt,
          status: msg.status
        });
        break;

      case 'control_response': {
        // A control request of this chat's (a setting, `initialize`). Replayed answers match none.
        const onAnswer = pendingControls.get(msg.requestId);
        if (onAnswer) { pendingControls.delete(msg.requestId); onAnswer(msg); }
        // Otherwise the answer to an interrupt. Success is followed by the turn's `result`, which
        // is the confirmation the shell waits on; a refusal leaves the shell's stop deadline to
        // settle it.
        break;
      }

      case 'result':
        replayedPrompts.clear();
        settleAnswered();
        // Not for a turn that was stopped, nor for a CLI refusing its `--resume`: it ends, and that is said when it does.
        if (msg.failure && !msg.failure.stopped && !turnInterrupted && !session.turnAbandoned && !session.startingCli?.resume) {
          noteTurnFailed(msg.failure);
        }
        turnInterrupted = false;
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
        // The CLI's cost is the process's running total; its usage is this turn's.
        session.stats.recordCost(msg.total_cost_usd, 'total');
        session.stats.recordTurnDuration(msg.duration_ms);
        session.stats.recordContext(undefined, msg.contextWindow);
        if (msg.usage) {
          session.stats.recordUsage({
            inputTokens: msg.usage.input_tokens,
            outputTokens: msg.usage.output_tokens,
            cacheReadTokens: msg.usage.cache_read_input_tokens,
            cacheWriteTokens: msg.usage.cache_creation_input_tokens
          });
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
      processId = pid; surfaceOwner = processId;
      lifecycle.adopt(pid);

      // Tell the backend which desktop owns this chat, so a reload can reattach rather than
      // stranding a running CLI nobody can reach — the same linkage the other agent chats
      // record. The id is the PROCESS id: /claude has no journal of its own, so restore
      // verifies it against the session manager's process list.
      // daemonInstanceId: the owning daemon, read as the PTY recorder reads it — see AcpChat.
      if (desktopId) {
        recordAgentAttachment(desktopId, pid, 'claude', 'claude', ownerProcessId, sessionManagerId, claudeCwd || cwd);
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

    /**
     * The answer to this chat's own spawn: bind the process, and budget the CLI's init. Reached
     * from `process:spawned`, and from a remount whose spawn was answered while it was unmounted.
     */
    function bindSpawned(pid: string) {
      // The process exists; the CLI in it has not yet said it is ready. Budget that too — armed
      // BEFORE the bind, because the bind replays whatever the CLI already wrote (output that
      // beat this answer, or arrived while the chat was unmounted), and an init in there must
      // settle the wait rather than be followed by a budget that then fails a ready CLI.
      awaitingReady = true;
      // This page made the process: it has begun no turns (B11). A no-op when a state is held.
      agentTurns.created(pid);
      // flushSync: binds sessionId (gates input readiness) from a WS handler — paint now.
      // processId is a plain local (not $state); assign it outside flushSync.
      // What was told early comes before the output, which the bind replays: a message sent early is shown above its answer.
      processId = pid; surfaceOwner = processId;
      for (const held of takeEarly(queueState, pid)) onQueue(held);
      bindProcess(pid);
      requestControls();
      flushSync(() => {
        sess.sessionId = pid;
      });
      armReady();
    }

    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Never
    // with an attach target: a chat reattaching to its own process replaced nothing.
    const restartOf = sess.init?.restartOf;
    // Nor when the CLI refused to resume it: its transcript is then the only copy of the conversation.
    supersededProcessId = !attachProcessId && !sess.resumeRefused && typeof restartOf === 'string' && restartOf ? restartOf : null;
    onLiveInit = () => {
      // The CLI is up and took the conversation (a refused resume let go of it below). Only now is the
      // recovered transcript this chat replaced no longer the one copy of it.
      const held = sess.startingCli?.continuation;
      sess.startingCli = null;
      // The CLI announced itself on the spawn that asked it to resume: it took the conversation, so what the daemon
      // said to continue it with goes now.
      if (held) sendContinuation(held);
      awaitingReady = false;
      settleReady();
      // A CLI that announced itself after its ready budget ran out is ready after all.
      reattachFailure = null;
      forgetSuperseded();
    };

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
      sess.agentMayRun = true;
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
        processId = null; surfaceOwner = processId;
        // Already gone (it exited after the budget ran out): there is nothing left to kill.
        if (!lifecycle.gone) void closeClaudeProcess(stuck, sessionManagerId, { recovered: cliExited });
        lifecycle.unbind();
      }
      sess.sessionId = null;
      sess.isConnected = false;
      sess.updateStatus('Starting...', sess.lastResponse);
      flushSync();
      spawn(resumeArgv);
    }

    // Started again while nothing here read it. A first attach reads it from the top anyway.
    const target = sess.sessionId ?? attachProcessId;
    const startedUnread = target ? claudeRests.takeUnread(target) : false;
    if (startedUnread && sess.sessionId && onRestart) {
      // It was started again while no chat here showed it: read it from the top. After this setup, which it ends.
      const pid = sess.sessionId;
      processId = pid; surfaceOwner = processId;
      lifecycle.adopt(pid);
      queueMicrotask(() => { if (!sess.closing) reopen(pid); });
    } else if (attachProcessId && recovered) {
      // Not adopted, not attached: there is no process. The id is bound only so the close path
      // knows which stream and which record to forget; the session stays disconnected.
      processId = attachProcessId; surfaceOwner = processId;
      lifecycle.adopt(attachProcessId);
      if (!sess.sessionId) {
        flushSync(() => {
          sess.sessionId = attachProcessId;
          sess.isConnected = false;
          sess.updateStatus('Reading the saved record...', sess.lastResponse);
        });
        void loadRecoveredTranscript(sess, attachProcessId, helpers);
      } else if (claudeRests.of(attachProcessId)) {
        flushSync(() => showRest(sess));
      }
    } else if (sess.sessionId && sess.daemonRestarted) {
      // Remounted after the daemon restart took its CLI: shown as the casualty it is. Nothing is
      // rebound — the pipe is gone — but the id stays bound so the close discards its stream.
      processId = sess.sessionId; surfaceOwner = processId;
      lifecycle.adopt(sess.sessionId);
      showDaemonRestarted(sess);
    } else if (sess.sessionId) {
      // Setup re-ran with a live session (a reactive prop shifted, remounting the effect).
      // The previous teardown unsubscribed the output stream, so re-bind it — and ONLY that:
      // spawning or attaching again here is how a second claude ended up racing the first.
      bindProcess(sess.sessionId);
      // This component is new; the controls it shows are not carried across a remount.
      if (rest) flushSync(() => showRest(sess));
      // Asked again of a CLI not up yet too: its answer is what says so, and the question went with the old mount.
      else if (sess.isConnected || sess.startingCli) requestControls();
      // An attach still unconfirmed when the chat remounted: its deadline goes on.
      if (sess.pendingStart?.kind === 'attach') lifecycle.resumePending();
      // A replay this chat was still in when it re-ran: restart its quiet window (the teardown
      // cleared the timer), or it would stay "history" until the user typed.
      noteReplayActivity();
      // Likewise a CLI still owing its init: the teardown cleared that budget too.
      awaitingReady = sess.startingCli !== null;
      armReady();
    } else if (sess.pendingStart?.kind === 'answered') {
      // This chat's spawn was answered while it was unmounted: the CLI is running and already
      // recorded on the desktop (recordUnmountedBinding). Bind it now — never spawn again.
      const pid = lifecycle.takeAnswered();
      if (pid) bindSpawned(pid);
    } else if (lifecycle.resumePending()) {
      // Remounted while this chat's own spawn is still out: wait for ITS answer. Spawning again
      // here started a second CLI that nothing would ever bind or stop.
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
      lifecycle.attach(attachProcessId);
    } else {
      spawn(resumeArgv);
    }

    // The daemon's answer to process:attach. Its payload is the raw daemon result, so it is
    // matched on the process id — and accepted without one, since only this panel's own attach
    // can be outstanding while it is waiting.
    const unsubAttached = on<{ processId?: string; turnState?: unknown }>('process:attached', (payload) => {
      if (!attachProcessId) return;
      if (payload.processId && payload.processId !== attachProcessId) return;
      // The reply is the attach's snapshot (B11), sent BEFORE the replay; the spinner is corrected
      // from it when the replay ends. No state (an older daemon): the turn is unresolved.
      agentTurns.apply(attachProcessId, 'snapshot', readTurnState(payload) ?? null);
      // The prompt queue as the daemon holds it now. A host that sends none keeps none (an older daemon).
      applyAttachedQueue(queueState, (payload as { queue?: unknown }).queue);
      const attachedHandover = (payload as { handover?: unknown }).handover;
      if (attachedHandover) applyHandover(attachedHandover);
      claudeRests.set(attachProcessId, (payload as { rest?: unknown }).rest);
      const told = (payload as { projectBrief?: unknown }).projectBrief;
      if (typeof told === 'string') brief = splitBrief(told)?.brief ?? null;
      confirmAttached();
    });

    // The daemon's prompt queue changed (design §6.1). `sent` is the prompt it just wrote to the CLI from the
    // queue: shown here as the user's message, the moment a typed one would be.
    // It can come before `process:spawned` names the process: what the host's judge does is told as the chat starts, and a
    // thread's first message is sent then too. Held until the process is named (bindSpawned); dropped, the chat had no
    // Separate work choice, or answered a message it never showed.
    function onQueue(payload: QueueNews) {
      if (!processId && !attachProcessId) {
        holdEarly(queueState, payload);
        return;
      }
      if (!processId || payload.processId !== processId) return;
      const sent = applyQueueNotification(queueState, payload);
      if (sent) {
        endReplay();
        sess.beginTurn();
        sess.messages = [...sess.messages, { id: crypto.randomUUID(), role: 'user', content: sent.text, timestamp: new Date() }];
        sess.isProcessing = true;
        sess.updateStatus('Thinking...', sess.lastResponse);
      }
      // Mutated from a WS handler: paint now (rule flush-sync — mutate first, then an empty flushSync).
      flushSync();
    }
    const unsubQueue = on<QueueNews>('process:queue', onQueue);

    // Its host stopped this finished thread, or is starting it again for a message. `claudeRests` has the new state.
    const unsubRest = on<RestPayload>('process:rest', (payload) => {
      const pid = processId;
      if (!pid || payload.processId !== pid) return;
      if (payload.state === 'started') {
        if (payload.held !== true) {
          // Not read from here: this chat opens again, attached, and gets the conversation from the top.
          claudeRests.takeUnread(pid);
          reopen(pid);
          return;
        }
        // It goes on in place. A new process writes from here: a new parser, and nothing of the old one is waited for.
        controlsRequestedFor = null;
        pendingControls.clear();
        lastPrompt = null;
        otherInputIds.length = 0;
        settleAnswered();
        unsubProcessOutput?.();
        bindProcess(pid);
        showRest(sess);
      } else if (payload.state === 'awake') {
        if (!sess.isProcessing) sess.updateStatus('Ready', sess.lastResponse);
        requestControls();
      } else if (payload.state === 'gone') {
        // Its conversation went on elsewhere, or its session is gone: an ended chat, with its own way back.
        cliExited = true;
        sess.isConnected = false;
        sess.isProcessing = false;
        sess.updateStatus('Ended', sess.lastResponse);
        recoveredNotice = { message: 'This thread was stopped when it finished, and does not start again here. ' + resumeSentence(), ...restartOffer() };
      } else {
        showRest(sess);
      }
      // Mutated from a WS handler: paint now.
      flushSync();
    });

    // The daemon's handover of this chat to a terminal changed (D8): the terminal exited (Back to chat may run), or it is over.
    const unsubHandover = on<{ processId?: string; handover?: unknown }>('process:handover', (payload) => {
      if (!processId || payload.processId !== processId) return;
      const raw = payload.handover;
      // `chat`: another window brought it back; this one shows the conversation's end here, as history.
      if (raw && typeof raw === 'object' && (raw as { state?: unknown }).state === 'chat') {
        handover = null;
        session.agentMayRun = true;
        systemNote('This conversation came back to a chat in another window.');
      } else {
        applyHandover(raw);
      }
      // Mutated from a WS handler: paint now.
      flushSync();
    });

    // The daemon's /claude turn state (B11): a turn began, ended, or became uncertain. Applied when
    // it arrives — it may lead the output frame that carries the result line (`outputSeq` says
    // which; processStore.whenRendered orders a measurement by it).
    const unsubTurn = on<{ processId?: string; kind?: string }>('process:turn', (payload) => {
      if (!processId || payload.processId !== processId) return;
      const state = readTurnState(payload);
      if (!state) return;
      agentTurns.apply(processId, payload.kind === 'began' ? 'began' : 'ended', state);
    });

    // A refused write of this chat's own (matched on the ids it sent with): see handleInputRefused.
    const unsubInputRefused = on<{ correlationId?: string; code?: string | null }>('process:error', handleInputRefused);

    // The link dropped: nothing held is the daemon's answer any more.
    const unsubTurnLink = onConnectionChange((change) => {
      if (change.status === 'disconnected' && processId) agentTurns.invalidate(processId);
    });

    const unsubSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string; continue?: { text?: unknown }; queues?: boolean }>('process:spawned', (payload) => {
      // Binds only on the answer to the spawn in flight (its own correlation id), once.
      if (!lifecycle.bind(payload.correlationId, payload.processId)) return;
      // The host keeps a prompt queue for this chat (process:queue): Enter queues while a turn runs.
      queueState.queueSupported = payload.queues === true;
      bindSpawned(payload.processId);
      // A resume of a CLI a replace cut off mid-turn: the daemon took its record and says what to send to continue.
      // Sent as the user's message (the stream-json envelope; the CLI reads stdin from the start), shown as one.
      const text = typeof payload.continue?.text === 'string' ? payload.continue.text : null;
      if (text) {
        // A resume, by construction (the daemon continues only a cut-off chat it restarts with --resume): sent once
        // the CLI's init proves it took the conversation (onLiveInit), dropped if it exits first (refused).
        // Told to a fresh conversation, it would make the CLI invent something to do.
        if (sess.startingCli?.resume) sess.startingCli.continuation = text;
        else sendContinuation(text);
      }
      noticeExit();
    });

    function sendContinuation(text: string) {
      const id = crypto.randomUUID();
      flushSync(() => {
        sess.messages = [...sess.messages, { id, role: 'user', content: text, timestamp: new Date() }];
        sess.isProcessing = true;
        sess.updateStatus('Thinking...', sess.lastResponse);
      });
      sendPrompt(text, id);
    }

    const unsubExited = on<{ processId: string } & ExitReport>('process:exited', (payload) => {
      if (payload.processId === processId) onExit(payload.processId, reportedExitCode(payload));
    });

    /**
     * The exit nobody here heard: the CLI ended while no chat was mounted, or before the answer that named it.
     * The process store has it. Without an exit code it may be a daemon restart, which is not an exit.
     */
    function noticeExit() {
      const process = processId && !recovered && !sess.daemonRestarted ? processStore.getProcess(processId) : undefined;
      if (process?.state !== 'exited' || process.exitCode === null) return;
      if (sess.startingCli || sess.isConnected) onExit(process.id, process.exitCode);
      else cliExited = true;   // reported before this mount
    }

    function onExit(pid: string, exitCode: number | null) {
      // The exit of a CLI its host stopped is not this chat's end (process:rest says what is).
      if (claudeRests.of(pid)) return;
      // An exit ends the wait for its init; the exit itself is what gets reported.
      awaitingReady = false;
      settleReady();
      // The CLI is gone but its conversation is not: the daemon keeps a pipes transcript past an
      // exit, and restore reopens it read-only (sm:processes `keptTranscripts`). The record is KEPT;
      // only the user's Close forgets it. Whether anything is left to reopen is the daemon's verdict.

      const resuming = sess.startingCli?.resume;
      // With it goes the held continuation, never sent: there is no conversation left to continue.
      sess.startingCli = null;
      if (resuming) {
        // The CLI exited before it ever announced itself, on a spawn that asked it to resume:
        // it refused the conversation id (its own store no longer has it). Every resume falls
        // through to a fresh session — refusing the chat would leave nothing. The recovered
        // transcript this chat replaced is now the only copy of the conversation: it stays, with its
        // record, until the user closes it.
        // Once only: `spawn(undefined)` asks for no resume, so a fresh CLI that also exits is
        // reported as the exit it is.
        sess.resumeRefused = true;
        supersededProcessId = null;
        // The refused spawn kept a (near-empty) transcript of its own; it is replaced, never reopened.
        void closeClaudeProcess(pid, sessionManagerId, { recovered: true });
        unsubProcessOutput?.();
        unsubProcessOutput = null;
        processId = null; surfaceOwner = processId;
        lifecycle.unbind();
        // flushSync: unbinds from a WS handler — paint now.
        flushSync(() => {
          sess.sessionId = null;
          sess.isConnected = false;
          sess.isProcessing = false;
          sess.updateStatus('Starting...', sess.lastResponse);
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'system',
            content: freshConversationNotice('Claude'),
            timestamp: new Date()
          }];
        });
        spawn(undefined);
        return;
      }

      // Exited, NOT gone: the record and the kept transcript stay until the user closes the chat,
      // and that close discards the transcript (there is no process left to kill).
      cliExited = true;
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.agentMayRun = handover !== null || handoverBusy;
        sess.isProcessing = false;
        // Nothing can answer a prompt now; leaving it up invited a click into a dead pipe.
        sess.pendingPermission = null;
        sess.pendingQuestion = null;
        // Ended for a handover (D8): the conversation goes on in a terminal, which is not an exit to report.
        sess.updateStatus(handover || handoverBusy ? 'In a terminal' : exitCode === null ? 'Ended' : `Exited (${exitCode})`, sess.lastResponse);
      });
    }

    // The daemon restarted under this CLI (the backend's reconcile: `known: false`). NOT an exit,
    // so not the path above: the record is KEPT (no desktop:forgetAttachment) — a restart is not
    // an exit, and never make a failed reattach delete state — and the chat becomes the casualty
    // restore would show after a reload. Inline terminals get the same verdict through
    // inline-pty-interruption.ts.
    const unsubInterrupted = on<{ sessionManagerId?: string; processIds?: string[]; reason?: string }>(
      'process:interrupted', (payload) => {
        if (payload.reason !== 'daemon-restarted' || !processId || daemonRestarted) return;
        if (payload.sessionManagerId && sessionManagerId && payload.sessionManagerId !== sessionManagerId) return;
        if (!payload.processIds?.includes(processId)) return;
        lostWithTerminalHost = (payload as { lostWith?: string }).lostWith === 'terminal-host';
        awaitingReady = false;
        settleReady();
        unsubProcessOutput?.();
        unsubProcessOutput = null;
        // The record the daemon kept for this CLI rides the interruption (`resumable`).
        resumeRecord = parseResumeRecords((payload as { resumable?: unknown }).resumable)[processId] ?? resumeRecord;
        sess.daemonRestarted = {
          ...(claudeSessionId ? { agentSessionId: claudeSessionId } : {}),
          ...(resumeRecord ? { resume: resumeRecord } : {})
        };
        showDaemonRestarted(sess);
        // The directory this CLI was started in, and its resume record if the interruption did not
        // carry one, are on the host, with the transcript the daemon kept for it. Read in the
        // background; a record found here updates the offer (Start over -> Resume).
        const interruptedId = processId;
        const detailsKnown = interruptedId && (!claudeCwd || !resumeRecord)
          ? tryRequest<{ result?: { cwd?: string; resume?: unknown } }>(
            'process:transcript', { processId: interruptedId, sessionManagerId }, { timeoutMs: 20_000 }
          ).then((o) => {
            if (!o.ok) return;
            if (o.value.result?.cwd && !claudeCwd) { claudeCwd = o.value.result.cwd; session.agentCwd = claudeCwd; }
            const found = parseResumeRecord(o.value.result?.resume);
            if (found && !resumeRecord) {
              resumeRecord = found;
              if (sess.daemonRestarted) sess.daemonRestarted = { ...sess.daemonRestarted, resume: found };
              showDaemonRestarted(sess);
            }
          })
          : Promise.resolve();
        // It resumes by itself only when the daemon says its conversation comes back (its shutdown ledger), also after
        // a replace this window asked for. A record alone starts nothing: the chat offers Resume.
        const verdict = ((payload as { continuable?: Record<string, unknown> }).continuable ?? {})[interruptedId ?? ''];
        if (shouldAutoResume(verdict, true) && !autoResumed) {
          void detailsKnown.then(() => autoResumeIfCutOff(verdict));
        }
      });

    // A reattach that failed names a process the host no longer has — it died between the
    // liveness check and this call. Drop the desktop linkage so the next reload does not try it
    // again, and say what happened instead of sitting on 'Reattached' with a dead pipe.
    const unsubAttachError = on<{ error: string; processId?: string; code?: string; correlationId?: string }>('process:error', (payload) => {
      if (!attachProcessId) return;
      // THIS attach's refusal: matched on its correlation id, which the backend echoes. Matching on
      // the process id alone took another window's refusal of the same process as this chat's.
      // An uncorrelated refusal (an older backend) still names the process.
      if (payload.correlationId
        ? !lifecycle.isCurrent(payload.correlationId)
        : payload.processId !== attachProcessId) return;
      // Answered: the attach deadline must not also report it as unanswered.
      lifecycle.confirmAttach();
      if (payload.code === 'held-elsewhere') {
        // The CLI is alive; another window holds it. Keep the desktop linkage (a later reload
        // may find it free) and say so instead of reporting a dead pipe. The process store
        // raises the interruption toast for this case.
        flushSync(() => {
          sess.isConnected = false;
          sess.agentMayRun = true;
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
      if (payload.code === 'resting') {
        // Stopped as finished between the look and this attach: its conversation is read back instead.
        reopen(attachProcessId, { recovered: true });
        return;
      }
      // Only a daemon that answered "not found" proves the process is gone. A busy daemon or a
      // transient bridge fault is "could not verify", and a failed reattach never deletes state.
      if (payload.code === 'not-found') {
        send('desktop:forgetAttachment', { id: attachProcessId });
        lifecycle.markGone();
      }
      // flushSync: failure surfaced from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.agentMayRun = !lifecycle.gone;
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
      if (!lifecycle.isCurrent(payload.correlationId)) return;
      lifecycle.startFailed();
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

    // Everything that answers a fresh start is registered now.
    noticeExit();

    return () => {
      settleReady();
      // The replay window's timer only; whether the stream is history stays as it was, since a
      // remount re-binds the same stream.
      if (replayQuietTimer !== null) clearTimeout(replayQuietTimer);
      replayQuietTimer = null;
      unsubAttached();
      unsubQueue();
      unsubHandover();
      unsubRest();
      unsubTurn();
      unsubInputRefused();
      unsubTurnLink();
      unsubSpawned();
      unsubExited();
      unsubInterrupted();
      unsubAttachError();
      unsubError();
      unsubProcessOutput?.();
      onLiveInit = null;

      // Kill the CLI only when the chat itself was closed — never on an incidental unmount (a
      // re-render, a page teardown), which is what made a running chat disappear on reload.
      // `sess.closing`, not `!sess.active`: a teardown runs with every signal reverted to its
      // pre-batch value — see AiChatSession.closing. The lifecycle ends what a close must: the
      // bound CLI (unless it is already gone, or the chat was closed to be restarted), or the CLI
      // an unanswered spawn turns into.
      lifecycle.teardown(sess.closing);

      // The user closed this chat (not: it was unmounted) before its CLI ever came up. The
      // recovered chat it replaced goes with it — closing is the act that discards a transcript.
      if (sess.closing && !sess.keepOnHost) forgetSuperseded();
      if (sess.closing && processId) agentTurns.forget(processId);
    };
  }

  /** This chat is a thread: the chat and message it is for, for its one spawn (a restart is a plain resume). */
  function threadStart(): { threadOf: string; threadItem: string } | undefined {
    const t = session.init?.thread as { threadOf?: unknown; threadItem?: unknown } | undefined;
    return typeof t?.threadOf === 'string' && typeof t.threadItem === 'string'
      ? { threadOf: t.threadOf, threadItem: t.threadItem } : undefined;
  }

  /** Threads need a queue on the host, and somewhere to open their chat. */
  const canThread = $derived(queueState.queueSupported && !ended && onOpenThread != null);

  /** Text still being typed is checked too: only where the user asked for that, and never while Claude waits for an answer. */
  const hintsThreads = $derived(settingsStore.claudeThreadHint && canThread
    && queueState.queue.judge != null && queueState.queue.judge.mode !== 'off'
    && !session.pendingPermission && !session.pendingQuestion);

  async function newThread(what: { itemId: string } | { text: string }): Promise<boolean> {
    const target = queueTarget();
    return target ? askForThread(queueState, target, what, queueTarget) : false;
  }

  /** Alt+Enter. A refused one goes back in the composer. */
  async function handleNewThread(sess: AiChatSession, content: string) {
    const ok = await newThread({ text: content });
    if (!ok) putBackUnsent(sess, content);
  }

  // The daemon made a folder for a thread this window asked for: open its chat, at the model and permission level this
  // one has now. The daemon adds the flags this chat was started with, which a reattached chat no longer knows.
  $effect(() => {
    void queueState.queue;
    untrack(() => {
      const chat = processId;
      if (!chat || !onOpenThread) return;
      for (const item of takeReadyThreads(queueState, !ended)) {
        onOpenThread({ threadOf: chat, threadItem: item.id, title: item.auto ?? chipLabel(item.text, 40) }, [
          ...(runningModel ? ['--model', runningModel] : []),
          ...(cliPermissionMode ? ['--permission-mode', cliPermissionMode] : [])
        ]);
      }
    });
  });

  // --- /resume: another conversation of this project, in a chat of its own. This one stays as it is. ---
  /** The open resume list: from whom it asks, and what the command named. */
  let resuming = $state.raw<{ from: AskingChat; query?: string; pick?: string } | null>(null);

  function openResumeList(what: { query?: string; pick?: string } = {}): void {
    const here = claudeCwd ?? folder ?? cwd;
    if (!sessionManagerId) return;
    if (!here) {
      systemNote('The folder of this chat is not known yet, so its conversations cannot be listed. Try again in a moment.');
      return;
    }
    const argv = ['claude', ...buildClaudeSpawnArgs(flagsToPassOn(args, { model: runningModel, permissionMode: cliPermissionMode }))];
    resuming = { from: { sessionManagerId, cwd: here, argv }, ...what };
  }

  function handleLocalCommand(content: string): boolean {
    const asked = canResume ? parseResumeCommand(content) : null;
    if (!asked) return false;
    openResumeList('id' in asked ? { pick: asked.id } : { query: asked.query });
    return true;
  }

  /** This chat's queue, as the daemon addresses it: its process, on its session manager. */
  function queueTarget(): ChatQueueTarget | null {
    return processId ? { kind: 'process', processId, ...(sessionManagerId ? { sessionManagerId } : {}) } : null;
  }

  /** The thread whose changes are on screen. */
  let reviewing = $state<ChatThreadRow | null>(null);

  /** One op on the daemon's queue; its answer is the queue after it, or a refusal shown under the chips. */
  async function queueOp(op: ChatQueueOp): Promise<boolean> {
    const target = queueTarget();
    if (!target) return false;
    return runQueueOp(queueState, target, op, queueTarget);
  }

  /** Enter while a turn runs (queue), or Ctrl+Enter (Interrupt & send). A refused one goes back in the composer. */
  async function handleQueueMessage(sess: AiChatSession, content: string, interrupt: boolean) {
    if (!ended) endReplay();
    const ok = await queueOp({ op: interrupt ? 'interrupt' : 'add', text: content });
    if (!ok) putBackUnsent(sess, content);
  }

  function handleSendMessage(_sess: AiChatSession, content: string) {
    // The user spoke in this window: whatever the CLI says next answers it, so it is live.
    // (Not for a recovered transcript — there is no CLI to answer; the composer is disabled.)
    if (!recovered) endReplay();
    // The optimistic user message AiChat just appended: what a refusal of this prompt takes back.
    const last = _sess.messages[_sess.messages.length - 1];
    const messageId = last && last.role === 'user' && last.content === content ? last.id : null;
    if (rest) {
      queueInstead(_sess, content, messageId);
      return;
    }
    // A thread's result waits to go with this message, and only the daemon adds it: it sends the message, and says so
    // (`sent`), which is when the message is shown. A slash command is sent as typed; the result waits for the next one.
    if (messageId && queueState.queue.telling && !content.startsWith('/')) {
      _sess.messages = _sess.messages.filter((m) => m.id !== messageId);
      _sess.isProcessing = false;
      _sess.updateStatus('Ready', _sess.lastResponse);
      const waits = queueState.queue.items.length > 0 || queueState.queue.paused != null;
      void handleQueueMessage(_sess, content, waits);
      return;
    }
    // Must be the stream-json user envelope — the CLI ignores plain text on stdin in this mode.
    sendPrompt(content, messageId);
  }
</script>

<AiChat
  {session}
  {brief}
  {surfaceOwner}
  {reattachFailure}
  recoveredNotice={shownNotice}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  {sessionManagerId}
  onQueueMessage={queueState.queueSupported && !ended ? handleQueueMessage : undefined}
  onNewThread={canThread ? handleNewThread : undefined}
  queuedCount={waitingCount(queueState.queue)}
  onAbortRequest={interruptTurn}
  onLocalCommand={handleLocalCommand}
  {onClose}
  {onEnd}
  {onBackground}
  {onInsertCommand}
  {slashCommands}
>
  {#snippet headerRightExtra()}
    {#if canThread && queueState.queue.judge}
      <ThreadModePicker judge={queueState.queue.judge} onChoose={(text) => { void queueOp({ op: 'judgeMode', text }); }} />
    {/if}
    <button type="button" class="claude-handover-btn" data-testid="claude-open-terminal"
      disabled={!!openInTerminalReason}
      title={openInTerminalReason ?? 'Continue this conversation in a terminal (for /rewind, /login and the rest), then come back'}
      onclick={() => { void openInTerminal(); }}>Open in terminal</button>
    <!--
      Each picker shows what the state says, and its change handler puts it back to that: a pick
      the CLI refuses (or one that could not be sent) leaves the state where it was, and Svelte
      does not rewrite a select whose bound value did not change. The model shows the model the
      CLI RUNS, so it moves when the CLI confirms the change, not when it is picked.
    -->
    {#if controls}
      {#if controls.models.length}
        <label class="claude-config" title={modelChoice?.description ?? 'Model'}>
          <span class="claude-config-label">Model</span>
          <select value={modelChoice?.value ?? ''} disabled={!controlsEnabled}
            onchange={(e) => { chooseModel(e.currentTarget.value); e.currentTarget.value = modelChoice?.value ?? ''; }}>
            {#if !modelChoice}<option value="">{runningModel ?? 'unknown'}</option>{/if}
            {#each controls.models as m (m.value)}
              <option value={m.value}>{m.displayName}</option>
            {/each}
          </select>
        </label>
      {/if}
      {#if modelChoice?.effortLevels.length}
        <label class="claude-config" title="Effort: how much the model thinks before it answers">
          <span class="claude-config-label">Effort</span>
          <select value={effort ?? ''} disabled={!controlsEnabled}
            onchange={(e) => { chooseEffort(e.currentTarget.value); e.currentTarget.value = effort ?? ''; }}>
            <option value="">default</option>
            {#if effort && !modelChoice.effortLevels.includes(effort)}<option value={effort}>{effort}</option>{/if}
            {#each modelChoice.effortLevels as level (level)}
              <option value={level}>{level}</option>
            {/each}
          </select>
        </label>
      {/if}
      <label class="claude-config" title="Which tool uses Claude asks you about">
        <span class="claude-config-label">Permissions</span>
        <select value={cliPermissionMode ?? 'default'} disabled={!controlsEnabled}
          onchange={(e) => { choosePermissionMode(e.currentTarget.value); e.currentTarget.value = cliPermissionMode ?? 'default'; }}>
          {#each permissionModes as m (m.value)}
            <option value={m.value}>{m.label}</option>
          {/each}
        </select>
      </label>
    {/if}
  {/snippet}

  {#snippet belowMessages()}
    {#if confirmingStop}
      <div class="claude-handover-confirm" role="alertdialog" aria-label="Stop the turn?" data-testid="claude-handover-confirm">
        <span>Claude is answering. Stop the turn and continue in a terminal?</span>
        <button type="button" data-testid="claude-handover-confirm-stop" onclick={() => { void openInTerminal(true); }}>Stop and open</button>
        <button type="button" data-testid="claude-handover-confirm-cancel" onclick={() => { confirmingStop = false; }}>Cancel</button>
      </div>
    {/if}
    <ChatQueue queue={queueState.queue} error={queueState.queueError} onOp={(op) => { void queueOp(op); }}
      onNewThread={canThread ? (itemId) => { void newThread({ itemId }); } : undefined}
      onShowThread={onShowThread ? (thread: ChatThreadRow) => onShowThread(thread.chatId) : undefined}
      onReviewThread={(thread: ChatThreadRow) => { reviewing = thread; }} />
    {#if hintsThreads}
      <ThreadHint target={queueTarget()} draft={session.inputValue} />
    {/if}
  {/snippet}

  {#snippet emptyExtra()}
    {#if canResume}
      <button type="button" class="claude-resume-entry" data-testid="claude-resume-entry" onclick={() => openResumeList()}>Resume an earlier conversation</button>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if resuming && onResumed && onShowConversation}
      <ClaudeResumeList {...resuming} onClose={() => { resuming = null; }} {onResumed} onShow={onShowConversation} />
    {/if}
    {#if reviewing && queueTarget()}
      <ChatThreadDiff target={queueTarget()!} thread={reviewing} onClose={() => { reviewing = null; }} />
    {/if}
    {#if session.pendingPermission}
      <PermissionDialog
        request={session.pendingPermission}
        onApprove={() => sendPermissionResponse(true)}
        onAlwaysAllow={() => sendPermissionResponse(true, true)}
        onDeny={() => sendPermissionResponse(false)}
        failure={refusalOf(session.pendingPermission.requestId)?.why}
        onDismiss={dismissPrompt}
      />
    {/if}

    {#if session.pendingQuestion}
      {@const refusal = refusalOf(session.pendingQuestion.requestId)}
      {#key session.pendingQuestion.requestId}
        <QuestionDialog
          question={session.pendingQuestion}
          onSubmit={(content) => sendQuestionResponse(content)}
          onCancel={() => sendQuestionResponse(null)}
          failure={refusal?.why}
          draft={refusal?.draft}
          onDismiss={dismissPrompt}
        >
          {#snippet cost()}<AgentCacheNote agentId={surfaceOwner} />{/snippet}
        </QuestionDialog>
      {/key}
    {/if}
  {/snippet}
</AiChat>

<style>
  .claude-config {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-muted);
  }

  .claude-handover-btn,
  .claude-resume-entry,
  .claude-handover-confirm button {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.4rem;
    font-size: 0.75rem;
    cursor: pointer;
  }

  .claude-handover-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .claude-handover-confirm {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin: 0 var(--spacing-sm) var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 0.85em;
  }

  .claude-handover-confirm span {
    flex: 1;
  }

  .claude-config-label {
    opacity: 0.7;
  }

  .claude-config select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
    max-width: 12rem;
  }

  .claude-config select:disabled {
    opacity: 0.5;
  }
</style>
