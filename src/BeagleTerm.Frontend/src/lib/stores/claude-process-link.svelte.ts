/**
 * A `/claude` chat's link to its CLI, a pipes process on the host: spawn or attach, the ring replayed from the top, the
 * wait for the CLI to be ready, what is written to it and what of that was refused, and its exit. The start-and-end
 * machine is `agent-chat-lifecycle.ts`; a chat whose CLI is gone or elsewhere is `claude-recovery.svelte.ts`.
 */
import { flushSync } from 'svelte';
import { recordAgentAttachment } from './agent-attachment';
import { createAgentChatLifecycle, watchCreateOn } from './agent-chat-lifecycle';
import { closeClaudeProcess } from './agent-close';
import { agentTurns, readTurnState } from './agent-turns.svelte';
import type { AiChatInit, AiChatSession } from './ai-chat.svelte';
import {
  applyAttachedQueue, applyQueueNotification, chatQueueStateOf, holdEarly, takeEarly, type QueueNews
} from './chat-queue-state.svelte';
import { pageOpened } from './chat-history';
import { agentGone, endTurn } from './chat-turns';
import type { ClaudeControls } from './claude-controls.svelte';
import { createClaudeInput } from './claude-input';
import type { ClaudePrompts } from './claude-prompts.svelte';
import type { ClaudeRecovery } from './claude-recovery.svelte';
import { claudeRests } from './claude-rests.svelte';
import type { ClaudeStream } from './claude-stream';
import { on, send, onConnectionChange } from './messages';
import { processStore } from './process.svelte';
import { openedWith } from './user-open';
import { freshConversationNotice } from '$lib/utils/auto-resume';
import { base64ToBytes } from '$lib/utils/base64';
import { buildInterruptRequest } from '$lib/utils/claude-messages';
import { createClaudeOutputParser, buildClaudeSpawnArgs, CLAUDE_INPUT_EOL } from '$lib/utils/claude-pty';
import { endedForGood, reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
import { briefInArgs, splitBrief } from '$lib/utils/project-brief';

/** What the chat's parts read of its props, at each use. ClaudeChat documents them. */
export interface ClaudeChatContext {
  readonly session: AiChatSession;
  readonly args: string[];
  readonly initialPrompt?: string;
  readonly cwd?: string;
  readonly sessionManagerId?: string;
  readonly desktopId?: string;
  readonly ownerProcessId?: string;
  readonly attachProcessId?: string;
  readonly recovered: boolean;
  readonly resumeArgv?: string[];
  readonly onRestart?: (init: AiChatInit, how?: { quiet?: boolean; sessionManagerId?: string }) => void;
  readonly onOpenTerminal?: (terminalProcessId: string, info: { sessionManagerId?: string; cwd?: string }) => void;
  /** Puts a prompt its host cannot take now (a chat at rest) in the queue, which starts the chat again. */
  readonly queueInstead: (session: AiChatSession, content: string, messageId: string | null) => void;
}

/** The parts of one `/claude` chat, as each finds the others. Read at use: they are created one after another. */
export interface ClaudeChatParts {
  readonly link: ClaudeProcessLink;
  readonly stream: ClaudeStream;
  readonly prompts: ClaudePrompts;
  readonly controls: ClaudeControls;
  readonly recovery: ClaudeRecovery;
}

const REPLAY_QUIET_MS = 1_500;

/** How long a prompt sent from the queue waits for the end of the turn before it. That end is normally milliseconds behind. */
const SENT_HOLD_MS = 2_000;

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

export type ClaudeProcessLink = ReturnType<typeof createClaudeProcessLink>;

/** Call while the chat's component is created. */
export function createClaudeProcessLink(chat: ClaudeChatContext, parts: Omit<ClaudeChatParts, 'link'>) {
  const { session } = chat;
  const queueState = chatQueueStateOf(session);
  const input = createClaudeInput(chat, parts, () => processId);

  let processId: string | null = null;

  /**
   * The same id, reactive, for what the claude in this chat posts (an interview round, a plan to
   * approve: surfaces are owned by its BEAGLE_PROCESS_ID). A plain mirror rather than making
   * `processId` a $state: teardown reads `processId`, and a signal read there is the batch's old value.
   */
  let surfaceOwner = $state<string | null>(null);

  /** What it was told about the project it plans. After a reload the host says it with the attach. */
  let brief = $state.raw(briefInArgs(chat.args));

  /**
   * The CLI exited (a live `process:exited`). The chat stays as history over the daemon's kept
   * transcript; closing it then discards that transcript (`process:transcript {forget}`) instead of
   * killing a process that is no longer there. An exit never forgets the record by itself.
   */
  let cliExited = false;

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
        session.messages = endTurn(session.messages, session.point.at);
        session.updateStatus(session.isConnected ? 'Ready' : 'Disconnected', session.lastResponse);
      }
      flushSync();
    }
    parts.prompts.raiseUnsettledReplayedPrompt();
  }

  /** What is replayed is the past of a chat whose turn runs now: the end of an earlier turn in it does not end this one. */
  function replaysIntoTurn(): boolean {
    const attached = processId ?? chat.attachProcessId;
    return replaying && !session.turnAbandoned && !!attached && agentTurns.stateOf(attached)?.running === true;
  }

  /** (Re)starts the quiet window after which the replay burst is taken to be over. */
  function noteReplayActivity() {
    if (!replaying) return;
    if (replayQuietTimer !== null) clearTimeout(replayQuietTimer);
    replayQuietTimer = setTimeout(() => endReplay(true), REPLAY_QUIET_MS);
  }

  /**
   * True from a spawned process being bound until its CLI announces itself (`system/init`), exits,
   * or the ready budget runs out. Outside setup and plain: a setup re-run must re-arm the wait,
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
    get sessionManagerId() { return chat.sessionManagerId; },
    createSilenceMs: SPAWN_SILENCE_MS,
    attachSilenceMs: ATTACH_SILENCE_MS,
    sendCreate() {
      session.startingCli = { resume: !!nextResume, continuation: null };
      // The stream-json flags belong to this chat's protocol, not to the user's request:
      // claude-stream.ts is the parser that requires them. Callers pass only their own flags (--model,
      // permission modes) in `args`. A resume runs its record's argv as given: the daemon built it
      // from this protocol's own spawn, so the flags are already there, with `--resume <id>`.
      const argv = nextResume ?? ['claude', ...buildClaudeSpawnArgs(chat.args)];
      return processStore.spawnProcess(
        chat.sessionManagerId!,
        argv[0],
        80,
        24,
        argv.slice(1),
        // No PTY. The CLI speaks JSONL over stdin/stdout, so a terminal buys nothing and costs
        // correctness: under one it cannot see piped input and refuses to start, and satisfying
        // that with a command-line prompt makes it answer once and exit rather than hold a chat.
        false,
        // A restart's directory; a fresh chat passes none and the daemon uses the session's own.
        chat.cwd || undefined,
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
      send('process:attach', { processId: targetProcessId, sessionManagerId: chat.sessionManagerId, correlationId, page: true });
      return correlationId;
    },
    // A recovered chat has no process to kill — its persisted stream is what closing discards.
    // Either way the record is forgotten by the close's ANSWER (agent-close), never alongside it.
    // So has one the daemon restart took (`daemonRestarted`): its process is gone with that daemon.
    // An exited CLI (`cliExited`) likewise: nothing to kill, and its kept transcript is what Close discards.
    close(pid) { void closeClaudeProcess(pid, chat.sessionManagerId, { recovered: chat.recovered || parts.recovery.daemonRestarted || cliExited || claudeRests.of(pid) !== null }); },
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
      if (chat.desktopId) recordAgentAttachment(chat.desktopId, pid, 'claude', 'claude', chat.ownerProcessId, chat.sessionManagerId, parts.recovery.claudeCwd || chat.cwd);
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
    parts.controls.requestControls();
    if (!lifecycle.starting && session.isConnected) return;
    lifecycle.confirmAttach();
    // flushSync: reached from a WS output callback and from a message handler alike — paint now.
    flushSync(() => {
      reattachFailure = null;
      session.isConnected = true;
      session.updateStatus('Reattached', session.lastResponse);
    });
  }

  /** This chat is a thread: the chat and message it is for, for its one spawn (a restart is a plain resume). */
  function threadStart(): { threadOf: string; threadItem: string } | undefined {
    const t = session.init?.thread as { threadOf?: unknown; threadItem?: unknown } | undefined;
    return typeof t?.threadOf === 'string' && typeof t.threadItem === 'string'
      ? { threadOf: t.threadOf, threadItem: t.threadItem } : undefined;
  }

  /** Called on the init message of a CLI this chat spawned (never on a replayed one). */
  let onLiveInit: (() => void) | null = null;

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
    if (chat.initialPrompt && firstPromptWaits()) {
      session.initialPromptSent = true;
      session.isProcessing = true;
      session.updateStatus('Thinking...', session.lastResponse);
      const promptMessageId = crypto.randomUUID();
      session.messages = [...session.messages, {
        id: promptMessageId,
        role: 'user',
        content: chat.initialPrompt,
        timestamp: new Date()
      }];
      // Echoing the prompt into the transcript is not sending it. Without this write
      // `/claude <prompt>` renders the user's message and then waits on "Thinking..."
      // forever, because the CLI was never given the prompt.
      input.sendPrompt(chat.initialPrompt, promptMessageId);
    }
  }

  const firstPromptWaits = () => !!chat.initialPrompt && !chat.attachProcessId && !session.initialPromptSent;

  /**
   * The CLI answered `initialize`: a new chat can take a prompt, unless its init said so already. An answer that comes after the
   * chat gave up waiting finds it connected by its own first byte, and the first prompt still to be sent.
   */
  function initialized() {
    if (awaitingReady || !session.isConnected || firstPromptWaits()) cliReady();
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
    return input.send(buildInterruptRequest(requestId) + CLAUDE_INPUT_EOL) ? requestId : null;
  }

  // --- The bound process, from its first byte to its exit ---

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
    if (chat.desktopId) {
      recordAgentAttachment(chat.desktopId, pid, 'claude', 'claude', chat.ownerProcessId, chat.sessionManagerId, parts.recovery.claudeCwd || chat.cwd);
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
        parts.stream.parseOutputLines(parser, data);
      });
    });
  }

  /**
   * The answer to this chat's own spawn: bind the process, and budget the CLI's init. Reached
   * from `process:spawned`, and from a remount whose spawn was answered while it was unmounted.
   */
  function bindSpawned(pid: string, answer?: { before?: unknown; carried?: unknown }) {
    // The record of the chat it replaces was not carried over: that one is the only copy, and stays.
    if (answer?.carried === false) parts.recovery.supersede(null);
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
    parts.controls.requestControls();
    flushSync(() => {
      session.sessionId = pid;
      // It goes on from that record: what is in it is read as the user scrolls up.
      if (answer?.before) pageOpened(session, { chat: 'claude', id: pid, sessionManagerId: chat.sessionManagerId }, answer);
    });
    armReady();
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
    session.isConnected = false;
    session.agentMayRun = true;
    session.isProcessing = false;
    session.updateStatus('Not ready', session.lastResponse);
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
      if (!lifecycle.gone) void closeClaudeProcess(stuck, chat.sessionManagerId, { recovered: cliExited });
      lifecycle.unbind();
    }
    session.sessionId = null;
    session.isConnected = false;
    session.updateStatus('Starting...', session.lastResponse);
    flushSync();
    spawn(chat.resumeArgv);
  }

  /**
   * A prompt of the queue whose turn follows one that is still open here. The daemon sends it only after that turn ended, so
   * the end is on its way: the output and the queue's news travel apart. Shown before it, the late end was
   * taken for the new turn's, and the chat read as ready while Claude worked.
   */
  let heldSent: { text: string; timer: ReturnType<typeof setTimeout> } | null = null;

  function holdSent(text: string) {
    releaseSent();
    heldSent = { text, timer: setTimeout(() => { releaseSent(); flushSync(); }, SENT_HOLD_MS) };
  }

  /** The turn before it has ended here, or its end did not come: the held prompt is shown. */
  function releaseSent() {
    if (!heldSent) return;
    const { text, timer } = heldSent;
    clearTimeout(timer);
    heldSent = null;
    showSent(text);
  }

  function showSent(text: string) {
    session.beginTurn();
    session.messages = [...session.messages, { id: crypto.randomUUID(), role: 'user', content: text, timestamp: new Date() }];
    session.isProcessing = true;
    session.updateStatus('Thinking...', session.lastResponse);
  }

  // The daemon's prompt queue changed (design §6.1). `sent` is the prompt it just wrote to the CLI from the
  // queue: shown here as the user's message, the moment a typed one would be.
  // It can come before `process:spawned` names the process: what the host's judge does is told as the chat starts, and a
  // thread's first message is sent then too. Held until the process is named (bindSpawned); dropped, the chat had no
  // Separate work choice, or answered a message it never showed.
  function onQueue(payload: QueueNews) {
    if (!processId && !chat.attachProcessId) {
      holdEarly(queueState, payload);
      return;
    }
    if (!processId || payload.processId !== processId) return;
    const sent = applyQueueNotification(queueState, payload);
    if (sent) {
      endReplay();
      if (session.isProcessing || session.turnAbandoned) holdSent(sent.text);
      else showSent(sent.text);
    }
    // Mutated from a WS handler: paint now (rule flush-sync — mutate first, then an empty flushSync).
    flushSync();
  }

  function sendContinuation(text: string) {
    const id = crypto.randomUUID();
    flushSync(() => {
      session.messages = [...session.messages, { id, role: 'user', content: text, timestamp: new Date() }];
      session.isProcessing = true;
      session.updateStatus('Thinking...', session.lastResponse);
    });
    input.sendPrompt(text, id);
  }

  /**
   * The exit nobody here heard: the CLI ended while no chat was mounted, or before the answer that named it.
   * The process store has it. With no exit reported and no code it may be a daemon restart, which is not an exit.
   */
  function noticeExit() {
    if (session.agentExit) {   // reported before this mount
      cliExited = true;
      flushSync(() => parts.recovery.showEnded(session.agentExit!.exitCode));
      return;
    }
    const process = processId && !chat.recovered && !session.daemonRestarted ? processStore.getProcess(processId) : undefined;
    if (process?.state !== 'exited' || (process.exitCode === null && process.endedForGood === undefined)) return;
    if (session.startingCli || session.isConnected) onExit(process.id, process.exitCode, process.endedForGood);
    else cliExited = true;   // the same, with nothing to offer
  }

  function onExit(pid: string, exitCode: number | null, forGood = true) {
    // The exit of a CLI its host stopped is not this chat's end (process:rest says what is).
    if (claudeRests.of(pid)) return;
    releaseSent(); // before the end is shown: a held prompt must not make an ended chat look busy
    // An exit ends the wait for its init; the exit itself is what gets reported.
    awaitingReady = false;
    settleReady();
    // The CLI is gone but its conversation is not: the daemon keeps a pipes transcript past an
    // exit, and restore reopens it read-only (sm:processes `keptTranscripts`). The record is KEPT;
    // only the user's Close forgets it. Whether anything is left to reopen is the daemon's verdict.

    const resuming = session.startingCli?.resume;
    const cameUp = !session.startingCli;
    // With it goes the held continuation, never sent: there is no conversation left to continue.
    session.startingCli = null;
    if (resuming) {
      // The CLI exited before it ever announced itself, on a spawn that asked it to resume:
      // it refused the conversation id (its own store no longer has it). Every resume falls
      // through to a fresh session — refusing the chat would leave nothing. The recovered
      // transcript this chat replaced is now the only copy of the conversation: it stays, with its
      // record, until the user closes it.
      // Once only: `spawn(undefined)` asks for no resume, so a fresh CLI that also exits is
      // reported as the exit it is.
      session.resumeRefused = true;
      parts.recovery.supersede(null);
      // The refused spawn kept a (near-empty) transcript of its own; it is replaced, never reopened.
      void closeClaudeProcess(pid, chat.sessionManagerId, { recovered: true });
      unsubProcessOutput?.();
      unsubProcessOutput = null;
      processId = null; surfaceOwner = processId;
      lifecycle.unbind();
      // flushSync: unbinds from a WS handler — paint now.
      flushSync(() => {
        session.sessionId = null;
        session.isConnected = false;
        session.isProcessing = false;
        session.updateStatus('Starting...', session.lastResponse);
        session.messages = [...session.messages, {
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
    // One that never came up has said why.
    const over = cameUp && forGood && !parts.recovery.inTerminal;
    if (over) session.agentExit = { exitCode };
    // flushSync: exit status mutated from a WS handler — paint now.
    flushSync(() => {
      session.isConnected = false;
      session.agentMayRun = parts.recovery.inTerminal;
      session.isProcessing = false;
      // Nothing can answer a prompt now; leaving it up invited a click into a dead pipe.
      session.pendingPermission = null;
      session.pendingQuestion = null;
      session.messages = agentGone(session.messages, session.point.at);
      // Ended for a handover (D8): the conversation goes on in a terminal, which is not an exit to report.
      session.updateStatus(parts.recovery.inTerminal ? 'In a terminal' : exitCode === null ? 'Ended' : `Exited (${exitCode})`, session.lastResponse);
      if (over) parts.recovery.showEnded(exitCode);
    });
  }

  /** Shows a stream the host kept, as history. `goesOn`: the chat is not over, so what comes after it is live. */
  function renderStored(chunks: string[], goesOn: boolean) {
    replaying = true;
    // One parser for the whole transcript: chunk boundaries fall anywhere, mid-record and
    // mid-character, and the parser is what stitches them back together.
    const parser = createClaudeOutputParser();
    for (const chunk of chunks) {
      try {
        parts.stream.parseOutputLines(parser, base64ToBytes(chunk));
      } catch {
        // One undecodable chunk does not cost the transcript.
      }
    }
    parts.stream.parseOutputLines(parser, null);
    if (goesOn) replaying = false;
  }

  /** Another process writes this chat from here, under the same id: a new parser, and nothing sent to the old one is waited for. */
  function rebind(pid: string) {
    input.reset();
    unsubProcessOutput?.();
    bindProcess(pid);
  }

  /** The process is gone with nothing to report as its exit: no more output, and no init to wait for. */
  function stopReading() {
    releaseSent();
    awaitingReady = false;
    settleReady();
    unsubProcessOutput?.();
    unsubProcessOutput = null;
  }

  /** Starts the chat's CLI, or goes on with the one it has. Returns the teardown. */
  function setup(): () => void {
    if (!chat.sessionManagerId) {
      throw new Error('ClaudeChat requires sessionManagerId');
    }

    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Never
    // with an attach target: a chat reattaching to its own process replaced nothing.
    const restartOf = session.init?.restartOf;
    // Nor when the CLI refused to resume it: its transcript is then the only copy of the conversation.
    parts.recovery.supersede(!chat.attachProcessId && !session.resumeRefused && typeof restartOf === 'string' && restartOf ? restartOf : null);
    onLiveInit = () => {
      // The CLI is up and took the conversation (a refused resume let go of it below). Only now is the
      // recovered transcript this chat replaced no longer the one copy of it.
      const held = session.startingCli?.continuation;
      session.startingCli = null;
      // The CLI announced itself on the spawn that asked it to resume: it took the conversation, so what the daemon
      // said to continue it with goes now.
      if (held) sendContinuation(held);
      awaitingReady = false;
      settleReady();
      // A CLI that announced itself after its ready budget ran out is ready after all.
      reattachFailure = null;
      parts.recovery.forgetSuperseded();
    };

    // Started again while nothing here read it. A first attach reads it from the top anyway.
    const target = session.sessionId ?? chat.attachProcessId;
    const startedUnread = target ? claudeRests.takeUnread(target) : false;
    if (startedUnread && session.sessionId && chat.onRestart) {
      // It was started again while no chat here showed it: read it from the top. After this setup, which it ends.
      const pid = session.sessionId;
      processId = pid; surfaceOwner = processId;
      lifecycle.adopt(pid);
      queueMicrotask(() => { if (!session.closing) parts.recovery.reopen(pid); });
    } else if (chat.attachProcessId && chat.recovered) {
      // Not adopted, not attached: there is no process. The id is bound only so the close path
      // knows which stream and which record to forget; the session stays disconnected.
      processId = chat.attachProcessId; surfaceOwner = processId;
      lifecycle.adopt(chat.attachProcessId);
      if (!session.sessionId) {
        flushSync(() => {
          session.sessionId = chat.attachProcessId ?? null;
          session.isConnected = false;
          session.updateStatus('Reading the saved record...', session.lastResponse);
        });
        void parts.recovery.loadRecoveredTranscript(chat.attachProcessId);
      } else if (claudeRests.of(chat.attachProcessId)) {
        flushSync(() => parts.recovery.showRest());
      }
    } else if (session.sessionId && session.daemonRestarted) {
      // Remounted after the daemon restart took its CLI: shown as the casualty it is. Nothing is
      // rebound — the pipe is gone — but the id stays bound so the close discards its stream.
      processId = session.sessionId; surfaceOwner = processId;
      lifecycle.adopt(session.sessionId);
      parts.recovery.showDaemonRestarted();
    } else if (session.sessionId) {
      // Setup re-ran with a live session (a reactive prop shifted, remounting the effect).
      // The previous teardown unsubscribed the output stream, so re-bind it — and ONLY that:
      // spawning or attaching again here is how a second claude ended up racing the first.
      bindProcess(session.sessionId);
      // This component is new; the controls it shows are not carried across a remount.
      if (parts.recovery.rest) flushSync(() => parts.recovery.showRest());
      // Asked again of a CLI not up yet too: its answer is what says so, and the question went with the old mount.
      else if (session.isConnected || session.startingCli) parts.controls.requestControls();
      // An attach still unconfirmed when the chat remounted: its deadline goes on.
      if (session.pendingStart?.kind === 'attach') lifecycle.resumePending();
      // A replay this chat was still in when it re-ran: restart its quiet window (the teardown
      // cleared the timer), or it would stay "history" until the user typed.
      noteReplayActivity();
      // Likewise a CLI still owing its init: the teardown cleared that budget too.
      awaitingReady = session.startingCli !== null;
      armReady();
    } else if (session.pendingStart?.kind === 'answered') {
      // This chat's spawn was answered while it was unmounted: the CLI is running and already
      // recorded on the desktop (recordUnmountedBinding). Bind it now — never spawn again.
      const pid = lifecycle.takeAnswered();
      // The answer itself is gone with the unmounted chat: whether the old record was carried is not known, so it stays.
      if (pid) bindSpawned(pid, { carried: false });
    } else if (lifecycle.resumePending()) {
      // Remounted while this chat's own spawn is still out: wait for ITS answer. Spawning again
      // here started a second CLI that nothing would ever bind or stop.
    } else if (chat.attachProcessId) {
      // Reattach: the CLI is already running on its host. Adopt first — this page never spawned
      // the process, so without an entry input/kill would route to the default session manager —
      // then attach, and the daemon replays the output ring, which for a pipes process is the
      // JSONL stream itself; the ordinary parser rebuilds the conversation from it.
      processStore.adoptProcess(chat.attachProcessId, chat.sessionManagerId, 'claude');
      bindProcess(chat.attachProcessId);
      // flushSync: binds sessionId (gates input readiness) synchronously during setup.
      //
      // isConnected stays FALSE until the attach is confirmed. It used to be set here — before
      // the attach was even sent — so a lost `process:attach`, or a live pipes process whose
      // replay was empty, left the panel reading "Reattached" with a blank transcript and a
      // ready ring, while anything typed went into a pipe nobody was draining.
      flushSync(() => {
        session.sessionId = chat.attachProcessId ?? null;
        session.isConnected = false;
        session.updateStatus('Reattaching...', session.lastResponse);
      });
      lifecycle.attach(chat.attachProcessId);
    } else {
      spawn(chat.resumeArgv);
    }

    // The daemon's answer to process:attach. Its payload is the raw daemon result, so it is
    // matched on the process id — and accepted without one, since only this panel's own attach
    // can be outstanding while it is waiting.
    const unsubAttached = on<{ processId?: string; turnState?: unknown }>('process:attached', (payload) => {
      if (!chat.attachProcessId) return;
      if (payload.processId && payload.processId !== chat.attachProcessId) return;
      // The reply is the attach's snapshot (B11), sent BEFORE the replay; the spinner is corrected
      // from it when the replay ends. No state (an older daemon): the turn is unresolved.
      pageOpened(session, { chat: 'claude', id: chat.attachProcessId, sessionManagerId: chat.sessionManagerId }, payload);
      agentTurns.apply(chat.attachProcessId, 'snapshot', readTurnState(payload) ?? null);
      // The prompt queue as the daemon holds it now. A host that sends none keeps none (an older daemon).
      applyAttachedQueue(queueState, (payload as { queue?: unknown }).queue);
      const attachedHandover = (payload as { handover?: unknown }).handover;
      if (attachedHandover) parts.recovery.applyHandover(attachedHandover);
      claudeRests.set(chat.attachProcessId, (payload as { rest?: unknown }).rest);
      const told = (payload as { projectBrief?: unknown }).projectBrief;
      if (typeof told === 'string') brief = splitBrief(told)?.brief ?? null;
      confirmAttached();
      if (replaysIntoTurn()) {
        // flushSync: from a message handler — paint now.
        flushSync(() => {
          session.isProcessing = true;
          session.updateStatus('Thinking...', session.lastResponse);
        });
      }
    });

    const unsubQueue = on<QueueNews>('process:queue', onQueue);
    const unlistenRecovery = parts.recovery.listen();

    // The daemon's /claude turn state (B11): a turn began, ended, or became uncertain. Applied when
    // it arrives — it may lead the output frame that carries the result line (`outputSeq` says
    // which; processStore.whenRendered orders a measurement by it).
    const unsubTurn = on<{ processId?: string; kind?: string }>('process:turn', (payload) => {
      if (!processId || payload.processId !== processId) return;
      const state = readTurnState(payload);
      if (!state) return;
      agentTurns.apply(processId, payload.kind === 'began' ? 'began' : 'ended', state);
    });

    // A refused write of this chat's own (matched on the ids it sent with): see claude-input.ts.
    const unsubInputRefused = on<{ correlationId?: string; code?: string | null }>('process:error', input.refused);

    // The link dropped: nothing held is the daemon's answer any more.
    const unsubTurnLink = onConnectionChange((change) => {
      if (change.status === 'disconnected' && processId) agentTurns.invalidate(processId);
    });

    const unsubSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string; continue?: { text?: unknown }; queues?: boolean; before?: unknown; carried?: unknown }>('process:spawned', (payload) => {
      // Binds only on the answer to the spawn in flight (its own correlation id), once.
      if (!lifecycle.bind(payload.correlationId, payload.processId)) return;
      // The host keeps a prompt queue for this chat (process:queue): Enter queues while a turn runs.
      queueState.queueSupported = payload.queues === true;
      bindSpawned(payload.processId, payload);
      // A resume of a CLI a replace cut off mid-turn: the daemon took its record and says what to send to continue.
      // Sent as the user's message (the stream-json envelope; the CLI reads stdin from the start), shown as one.
      const text = typeof payload.continue?.text === 'string' ? payload.continue.text : null;
      if (text) {
        // A resume, by construction (the daemon continues only a cut-off chat it restarts with --resume): sent once
        // the CLI's init proves it took the conversation (onLiveInit), dropped if it exits first (refused).
        // Told to a fresh conversation, it would make the CLI invent something to do.
        if (session.startingCli?.resume) session.startingCli.continuation = text;
        else sendContinuation(text);
      }
      noticeExit();
    });

    const unsubExited = on<{ processId: string } & ExitReport>('process:exited', (payload) => {
      if (payload.processId === processId) onExit(payload.processId, reportedExitCode(payload), endedForGood(payload));
    });

    // A reattach that failed names a process the host no longer has — it died between the
    // liveness check and this call. Drop the desktop linkage so the next reload does not try it
    // again, and say what happened instead of sitting on 'Reattached' with a dead pipe.
    const unsubAttachError = on<{ error: string; processId?: string; code?: string; correlationId?: string }>('process:error', (payload) => {
      if (!chat.attachProcessId) return;
      // THIS attach's refusal: matched on its correlation id, which the backend echoes. Matching on
      // the process id alone took another window's refusal of the same process as this chat's.
      // An uncorrelated refusal (an older backend) still names the process.
      if (payload.correlationId
        ? !lifecycle.isCurrent(payload.correlationId)
        : payload.processId !== chat.attachProcessId) return;
      // Answered: the attach deadline must not also report it as unanswered.
      lifecycle.confirmAttach();
      if (payload.code === 'held-elsewhere') {
        // The CLI is alive; another window holds it. Keep the desktop linkage (a later reload
        // may find it free) and say so instead of reporting a dead pipe. The process store
        // raises the interruption toast for this case.
        flushSync(() => {
          session.isConnected = false;
          session.agentMayRun = true;
          session.isProcessing = false;
          session.updateStatus('Held by another window', session.lastResponse);
          session.messages = [...session.messages, {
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
        parts.recovery.reopen(chat.attachProcessId, { recovered: true });
        return;
      }
      // Only a daemon that answered "not found" proves the process is gone. A busy daemon or a
      // transient bridge fault is "could not verify", and a failed reattach never deletes state.
      if (payload.code === 'not-found') {
        send('desktop:forgetAttachment', { id: chat.attachProcessId });
        lifecycle.markGone();
      }
      // flushSync: failure surfaced from a WS handler — paint now.
      flushSync(() => {
        session.isConnected = false;
        session.agentMayRun = !lifecycle.gone;
        session.isProcessing = false;
        session.updateStatus('Reattach failed', session.lastResponse);
        session.messages = [...session.messages, {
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
        session.isConnected = false;
        session.isProcessing = false;
        session.updateStatus('Failed to start', session.lastResponse);
        session.messages = [...session.messages, {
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
      releaseSent(); // the session outlives this panel, and its next one is not told again
      replayQuietTimer = null;
      unsubAttached();
      unsubQueue();
      unlistenRecovery();
      unsubTurn();
      unsubInputRefused();
      unsubTurnLink();
      unsubSpawned();
      unsubExited();
      unsubAttachError();
      unsubError();
      unsubProcessOutput?.();
      unsubProcessOutput = null;
      onLiveInit = null;

      // Kill the CLI only when the chat itself was closed — never on an incidental unmount (a
      // re-render, a page teardown), which is what made a running chat disappear on reload.
      // `session.closing`, not `!session.active`: a teardown runs with every signal reverted to its
      // pre-batch value — see AiChatSession.closing. The lifecycle ends what a close must: the
      // bound CLI (unless it is already gone, or the chat was closed to be restarted), or the CLI
      // an unanswered spawn turns into.
      lifecycle.teardown(session.closing);

      // The user closed this chat (not: it was unmounted) before its CLI ever came up. The
      // recovered chat it replaced goes with it — closing is the act that discards a transcript.
      if (session.closing && !session.keepOnHost) parts.recovery.forgetSuperseded();
      if (session.closing && processId) agentTurns.forget(processId);
    };
  }

  return {
    setup,
    /** The CLI's process; null before a spawn is answered. Plain: a teardown reads it. */
    get processId() { return processId; },
    get surfaceOwner() { return surfaceOwner; },
    get brief() { return brief; },
    get reattachFailure() { return reattachFailure; },
    lifecycle,
    /** What arrives now is history. */
    get replaying() { return replaying; },
    replaysIntoTurn,
    endReplay,
    renderStored,
    rebind,
    stopReading,
    /** The CLI ended, by its own exit or for a terminal: a close has only its transcript to discard. */
    get cliExited() { return cliExited; },
    noteExited() { cliExited = true; },
    send: input.send,
    sendPrompt: input.sendPrompt,
    interruptTurn,
    cliReady,
    initialized,
    /** The stream showed the end of a turn. */
    turnEnded: releaseSent
  };
}
