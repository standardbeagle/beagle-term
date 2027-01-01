/**
 * A `/claude` chat whose CLI is not simply running behind it: a stored transcript, a CLI the daemon's restart took, a
 * finished thread its host stopped, a conversation that continues in a terminal, a host that was reconnected. What the
 * chat says about it, and the way back: Resume or Start over, Open in terminal, Back to chat.
 */
import { flushSync, untrack } from 'svelte';
import { closeClaudeProcess } from './agent-close';
import { systemNote, type AiChatInit } from './ai-chat.svelte';
import { pageOpened } from './chat-history';
import { agentGone } from './chat-turns';
import { applyAttachedQueue, chatQueueStateOf } from './chat-queue-state.svelte';
import {
  parseHandover, handoverNotice, openInTerminalBlocked, requestHandover, handoverRefusalCode, type ClaudeHandover
} from './claude-handover';
import { showPhase } from './claude-phase';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import { claudeRests, type RestPayload } from './claude-rests.svelte';
import { on } from './messages';
import { chatRestart, recordFits } from './resume-records';
import { tryRequest } from './rpc';
import { shouldAutoResume } from '$lib/utils/auto-resume';
import { exitReason } from '$lib/utils/exit-status';
import { parseResumeRecord, parseResumeRecords, type ResumeRecord } from '$lib/utils/process-resume';

export type ClaudeRecovery = ReturnType<typeof createClaudeRecovery>;

/** Call while the chat's component is created: it reads the chat again when a reconnect asks for it. */
export function createClaudeRecovery(chat: ClaudeChatContext, parts: Omit<ClaudeChatParts, 'stream' | 'recovery'>) {
  const { session } = chat;
  const queueState = chatQueueStateOf(session);

  /**
   * The directory the CLI was started in, on its host — what a restart must spawn in. A fresh chat
   * has none and starts in the session's directory; a restart is handed the old one (`cwd` prop),
   * and a recovered or interrupted chat reads it back from the daemon's persisted transcript
   * header. Without it a Resume started wherever the new session happened to be (`~` after a
   * daemon upgrade), and `--resume` looks for the conversation under THAT project.
   */
  let claudeCwd: string | null = null;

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

  /** Set while this chat is a finished thread its host stopped: no process, and not over. */
  const rest = $derived(claudeRests.of(parts.link.surfaceOwner));
  /** A saved record with nothing behind it: read-only. */
  const ended = $derived(!!chat.recovered && !rest);

  const openInTerminalReason = $derived(openInTerminalBlocked({
    sessionId: conversationId,
    connected: session.isConnected && !ended,
    handedOver: handover !== null,
    busy: handoverBusy,
    resting: rest !== null
  }));

  // --- A finished thread its host stopped (docs/design/chat-threads.md §4.3) ----------------------

  /** Shows a chat at rest: its conversation, and a composer that works. What is typed waits in the queue, which wakes it. */
  function showRest() {
    if (!rest) return;
    session.messages = agentGone(session.messages);
    session.isConnected = true;
    session.isProcessing = false;
    session.pendingPermission = null;
    session.pendingQuestion = null;
    recoveredNotice = null;
    showPhase(session, rest.state === 'waking' ? { phase: 'starting', doing: 'wake' } : { phase: 'ready', after: 'rest', error: rest.error });
  }

  /** Opens this chat anew on its own process id: attached to the CLI that was started again, or on what was kept. */
  function reopen(pid: string, how: { recovered?: boolean } = {}) {
    if (!chat.onRestart) return;
    // Its process and its record go on: only this view of them is replaced.
    parts.link.lifecycle.requestRestart();
    chat.onRestart({ args: chat.args, attachProcessId: pid, ...(claudeCwd ? { cwd: claudeCwd } : {}), ...how });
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
    void parts.link.surfaceOwner; void session.status;
    untrack(() => {
      const pid = session.sessionId;
      if (session.closing || rest || handover || parts.link.cliExited || !chat.onRestart) { session.takeRecheck(); return; }
      if (!pid || pid !== parts.link.processId) return;
      const manager = session.recheckManager;
      if (parts.link.lifecycle.starting && (!manager || manager === chat.sessionManagerId)) return;
      session.takeRecheck();
      parts.link.lifecycle.requestRestart();
      chat.onRestart({ args: chat.args, attachProcessId: pid, ...(claudeCwd ? { cwd: claudeCwd } : {}) },
        { quiet: true, ...(manager ? { sessionManagerId: manager } : {}) });
    });
  });

  /** The handover's standing notice replaces the recovered one while the chat is in a terminal. */
  const shownNotice = $derived(handover ? handoverNotice(handover, () => { void backToChat(); }) : recoveredNotice);

  /** Applies a handover state the daemon sent (reply, notification, transcript). Null: it is over. */
  function applyHandover(raw: unknown) {
    handover = parseHandover(raw);
    session.agentMayRun = handover !== null;
    if (handover) {
      session.isConnected = false;
      session.isProcessing = false;
      showPhase(session, { phase: 'ended', why: handover.state === 'terminal-exited' ? 'terminal-exited' : 'in-terminal' });
    }
  }

  /** "Open in terminal": hand this chat's conversation to `claude --resume` in a terminal. */
  async function openInTerminal(confirmStop = false) {
    confirmingStop = false;
    const chatId = parts.link.processId;
    if (!chatId || handoverBusy || handover) return;
    handoverBusy = true;
    const outcome = await requestHandover({ processId: chatId, sessionManagerId: chat.sessionManagerId, to: 'terminal', confirmStop });
    handoverBusy = false;
    if (!outcome.ok) {
      if (!confirmStop && handoverRefusalCode(outcome.error) === 'turn-running') {
        // The daemon never stops a turn on its own: the user decides.
        confirmingStop = true;
      } else {
        systemNote(session, `Could not continue in a terminal: ${outcome.error.message}`);
      }
      flushSync();
      return;
    }
    applyHandover(outcome.value.handover);
    flushSync();
    // Read back through a fresh binding: the guard above narrowed `handover` to null.
    const now: ClaudeHandover | null = parseHandover(outcome.value.handover);
    if (now?.terminalProcessId) {
      chat.onOpenTerminal?.(now.terminalProcessId, {
        ...(chat.sessionManagerId ? { sessionManagerId: chat.sessionManagerId } : {}),
        ...(now.cwd ? { cwd: now.cwd } : {})
      });
    }
  }

  /** "Back to chat": the daemon resumes the conversation over stream-json; this chat reopens attached to it. */
  async function backToChat() {
    const chatId = parts.link.processId;
    if (!chatId || handoverBusy || !handover?.canReturn) {
      // Never a silent no-op: the button was shown enabled, so say which precondition this instance did not meet.
      console.warn('[claude-handover] Back to chat did nothing', JSON.stringify({ chatId, busy: handoverBusy, handover: handover?.state ?? null, canReturn: handover?.canReturn ?? null }));
      return;
    }
    handoverBusy = true;
    const outcome = await requestHandover({ processId: chatId, sessionManagerId: chat.sessionManagerId, to: 'chat' });
    handoverBusy = false;
    if (!outcome.ok || !outcome.value.chatProcessId) {
      systemNote(session, `Could not come back to the chat: ${outcome.ok ? 'no chat was started' : outcome.error.message}`);
      flushSync();
      return;
    }
    // The old CLI is gone: closing this chat (the reopen below) discards its transcript, which the new chat carries.
    parts.link.noteExited();
    const cwdBack = outcome.value.cwd ?? handover?.cwd ?? claudeCwd ?? chat.cwd;
    chat.onRestart?.({ args: chat.args, attachProcessId: outcome.value.chatProcessId, ...(cwdBack ? { cwd: cwdBack } : {}) });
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
    void closeClaudeProcess(supersededProcessId, chat.sessionManagerId, { recovered: true });
    supersededProcessId = null;
  }

  /**
   * The session daemon restarted under this chat's CLI (`process:interrupted`). Plain, and this
   * chat's own copy of `session.daemonRestarted`: the close that reads it runs after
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

  /** It went with the process that runs terminals and chats, not with the daemon: only the sentence differs. */
  let lostWithTerminalHost = false;

  /**
   * Shows the chat as a daemon-restart casualty: history with nothing behind it, a standing notice,
   * and the restart — `--resume` when the CLI's conversation id is known (AGENTS.md: "Restart is
   * the reporter's act"). Reached from `process:interrupted`, and from a remount of a chat it
   * already happened to.
   */
  function showDaemonRestarted() {
    daemonRestarted = true;
    session.agentExit = null;
    cutOffProcessId ??= parts.link.processId;
    claudeSessionId ??= session.daemonRestarted?.agentSessionId ?? null;
    resumeRecord ??= parseResumeRecord(session.daemonRestarted?.resume);
    // Whatever was streaming is history: nothing will finish it.
    session.messages = agentGone(session.messages);
    session.isConnected = false;
    session.agentMayRun = false;
    session.isProcessing = false;
    // Nothing can answer a prompt now; leaving it up invited a click into a dead pipe.
    session.pendingPermission = null;
    session.pendingQuestion = null;
    showPhase(session, { phase: 'ended', why: 'daemon-restarted' });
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
   * The CLI ended by itself in front of the user: what a reload would offer, at once. The daemon forgets the resume record
   * of a CLI that ended by itself, so one read earlier (a thread that was at rest) is not used.
   */
  function showEnded(exitCode: number | null) {
    cutOffProcessId ??= parts.link.processId;
    resumeRecord = null;
    const { onRestart: startOver, restartLabel } = restartOffer();
    recoveredNotice = {
      message: `This Claude session ended${exitReason(exitCode)}. ` + resumeSentence(),
      ...(startOver ? {
        // A fresh chat was never told its directory: asked for when it is needed, so that the new one starts there.
        // Pressed once: the offer goes at once, here and for a chat mounted again meanwhile.
        onRestart: () => {
          session.agentExit = null;
          recoveredNotice = { message: 'Starting over…' };
          void readCwd().then(startOver);
        },
        restartLabel
      } : {})
    };
  }

  /** What the host kept of a CLI that is gone, for its restart. Undefined when it could not say. */
  async function readKept(pid: string) {
    const outcome = await tryRequest<{ result?: { cwd?: string; resume?: unknown } }>(
      'process:transcript', { processId: pid, sessionManagerId: chat.sessionManagerId }, { timeoutMs: 20_000 });
    if (!outcome.ok) return undefined;
    const kept = outcome.value.result;
    if (kept?.cwd && !claudeCwd) { claudeCwd = kept.cwd; session.agentCwd = claudeCwd; }
    return kept;
  }

  async function readCwd() {
    claudeCwd ??= chat.cwd ?? null;
    if (!claudeCwd && cutOffProcessId) await readKept(cutOffProcessId);
  }

  /**
   * This chat was handed over to its restarted self. The restart keeps the slot, so a second one from here (the
   * automatic resume, whose reads were still out when the user pressed the button) would close the new chat and
   * end the agent it had started.
   */
  let restarted = false;

  /**
   * The restart offer: the one resume path's answer for this chat's record (Resume), or a fresh CLI
   * with the chat's flags as they are now in its own directory (Start over).
   */
  function restartOffer(): Pick<NonNullable<typeof recoveredNotice>, 'onRestart' | 'restartLabel'> {
    if (!chat.onRestart) return {};
    const fresh = (): AiChatInit => ({ args: parts.controls.argsNow(), ...(claudeCwd ? { cwd: claudeCwd } : {}) });
    return {
      onRestart: () => {
        if (restarted) return;
        restarted = true;
        parts.link.lifecycle.requestRestart();
        // The restart names the CLI it replaces (`continueOf`): the daemon takes that one's shutdown-ledger record, and
        // when a replace cut it off mid-turn the spawn's answer says what to send to continue (`continue`).
        const init = chatRestart('claude', resumeRecord, fresh()).init;
        chat.onRestart?.(cutOffProcessId ? { ...init, continueOf: cutOffProcessId } : init);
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
  async function loadRecoveredTranscript(pid: string) {
    const outcome = await tryRequest<{
      result?: {
        found?: boolean; chunks?: string[]; lastActivity?: string; cwd?: string; resume?: unknown; continuable?: unknown;
        queue?: unknown; handover?: unknown; rest?: unknown; before?: unknown;
      };
    }>('process:transcript', { processId: pid, sessionManagerId: chat.sessionManagerId, page: true }, { timeoutMs: 20_000 });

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
        session.isConnected = false;
        showPhase(session, { phase: 'ended', why: 'record-unavailable' });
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
    flushSync(() => {
      pageOpened(session, { chat: 'claude', id: pid, sessionManagerId: chat.sessionManagerId }, result);
      parts.link.renderStored(result?.chunks ?? [], resting);
      if (resting) {
        showRest();
        return;
      }
      // Whatever the parser left streaming is history: nothing will finish it.
      session.messages = agentGone(session.messages);
      session.isConnected = false;
      session.isProcessing = false;
      session.pendingPermission = null;
      session.pendingQuestion = null;
      showPhase(session, { phase: 'ended', why: 'record' });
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

  /** Follows what the host says of this chat's rest, its handover and its interruption, until the returned function is called. */
  function listen(): () => void {
    // Its host stopped this finished thread, or is starting it again for a message. `claudeRests` has the new state.
    const unsubRest = on<RestPayload>('process:rest', (payload) => {
      const pid = parts.link.processId;
      if (!pid || payload.processId !== pid) return;
      if (payload.state === 'started') {
        if (payload.held !== true) {
          // Not read from here: this chat opens again, attached, and gets the conversation from the top.
          claudeRests.takeUnread(pid);
          reopen(pid);
          return;
        }
        // It goes on in place. A new process writes from here: a new parser, and nothing of the old one is waited for.
        parts.controls.reset();
        parts.prompts.settleAnswered();
        parts.link.rebind(pid);
        showRest();
      } else if (payload.state === 'awake') {
        if (!session.isProcessing) showPhase(session, { phase: 'ready' });
        parts.controls.requestControls();
      } else if (payload.state === 'gone') {
        // Its conversation went on elsewhere, or its session is gone: an ended chat, with its own way back.
        parts.link.noteExited();
        session.isConnected = false;
        session.isProcessing = false;
        showPhase(session, { phase: 'ended', exitCode: null });
        recoveredNotice = { message: 'This thread was stopped when it finished, and does not start again here. ' + resumeSentence(), ...restartOffer() };
      } else {
        showRest();
      }
      // Mutated from a WS handler: paint now.
      flushSync();
    });

    // The daemon's handover of this chat to a terminal changed (D8): the terminal exited (Back to chat may run), or it is over.
    const unsubHandover = on<{ processId?: string; handover?: unknown }>('process:handover', (payload) => {
      if (!parts.link.processId || payload.processId !== parts.link.processId) return;
      const raw = payload.handover;
      // `chat`: another window brought it back; this one shows the conversation's end here, as history.
      if (raw && typeof raw === 'object' && (raw as { state?: unknown }).state === 'chat') {
        handover = null;
        session.agentMayRun = true;
        systemNote(session, 'This conversation came back to a chat in another window.');
      } else {
        applyHandover(raw);
      }
      // Mutated from a WS handler: paint now.
      flushSync();
    });

    // The daemon restarted under this CLI (the backend's reconcile: `known: false`). NOT an exit,
    // so not the link's exit path: the record is KEPT (no desktop:forgetAttachment) — a restart is not
    // an exit, and never make a failed reattach delete state — and the chat becomes the casualty
    // restore would show after a reload. Inline terminals get the same verdict through
    // inline-pty-interruption.ts.
    const unsubInterrupted = on<{ sessionManagerId?: string; processIds?: string[]; reason?: string }>(
      'process:interrupted', (payload) => {
        if (payload.reason !== 'daemon-restarted' || !parts.link.processId || daemonRestarted) return;
        if (payload.sessionManagerId && chat.sessionManagerId && payload.sessionManagerId !== chat.sessionManagerId) return;
        if (!payload.processIds?.includes(parts.link.processId)) return;
        lostWithTerminalHost = (payload as { lostWith?: string }).lostWith === 'terminal-host';
        parts.link.stopReading();
        // The record the daemon kept for this CLI rides the interruption (`resumable`).
        resumeRecord = parseResumeRecords((payload as { resumable?: unknown }).resumable)[parts.link.processId] ?? resumeRecord;
        session.daemonRestarted = {
          ...(claudeSessionId ? { agentSessionId: claudeSessionId } : {}),
          ...(resumeRecord ? { resume: resumeRecord } : {})
        };
        showDaemonRestarted();
        // The directory this CLI was started in, and its resume record if the interruption did not
        // carry one, are on the host, with the transcript the daemon kept for it. Read in the
        // background; a record found here updates the offer (Start over -> Resume).
        const interruptedId = parts.link.processId;
        const detailsKnown = interruptedId && (!claudeCwd || !resumeRecord)
          ? readKept(interruptedId).then((kept) => {
            const found = parseResumeRecord(kept?.resume);
            if (found && !resumeRecord) {
              resumeRecord = found;
              if (session.daemonRestarted) session.daemonRestarted = { ...session.daemonRestarted, resume: found };
              showDaemonRestarted();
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

    return () => {
      unsubRest();
      unsubHandover();
      unsubInterrupted();
    };
  }

  return {
    listen,
    get claudeCwd() { return claudeCwd; },
    /** The CLI named its conversation in its init. */
    noteConversation(id: string) { claudeSessionId = id; conversationId = id; },
    get rest() { return rest; },
    get ended() { return ended; },
    showRest,
    reopen,
    /** The standing notice over the chat, with its button. */
    get shownNotice() { return shownNotice; },
    /** Why "Open in terminal" cannot be used now; null when it can. */
    get openInTerminalReason() { return openInTerminalReason; },
    openInTerminal,
    /** The user is asked whether the running turn may be stopped for the terminal. */
    get confirmingStop() { return confirmingStop; },
    cancelStop() { confirmingStop = false; },
    applyHandover,
    /** The conversation goes on in a terminal, or is on its way there or back. */
    get inTerminal() { return handover !== null || handoverBusy; },
    /** Names the recovered chat this one replaces; null when it stays. */
    supersede(id: string | null) { supersededProcessId = id; },
    forgetSuperseded,
    get daemonRestarted() { return daemonRestarted; },
    showDaemonRestarted,
    showEnded,
    loadRecoveredTranscript
  };
}
