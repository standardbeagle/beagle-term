import type { TileStart } from '$lib/types/terminal';
import { LINK_DOWN_CODE } from '$lib/stores/late-delivery';
import type { UserOpened } from './user-open';
import { flushSync } from 'svelte';
import { endedForGood, reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import { silenceDeadline, tryRequest, type RpcOutcome } from '$lib/stores/rpc';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { isRemoteSessionManager } from '$lib/utils/source';
import type { ProcessModel, ProcessModelState, ProcessKind } from '$lib/types/session-models';
import { tryTransition } from '$lib/types/session-models';
import { base64ToBytes } from '$lib/utils/base64';
import { cellPixelFields } from '$lib/terminal/cell-pixels';
import type { AnswerName } from '$lib/terminal/question-answers';
import type { TypedNumber } from '$lib/terminal/typing-queue';
import { createProcessOutput, MAX_BUFFERED_PROCESSES } from './process-output';
import { autoContinueFields } from '$lib/stores/auto-continue.svelte';

interface ProcessCreatedPayload {
  correlationId: string;
  processId: string;
  pid: number;
  sessionManagerId: string;
  /** The tile's command was already started, by another window's request: this is that process. */
  existing?: boolean;
  /** ...and it is over. */
  ended?: { exitCode?: number | null; /** The daemon it went with: nobody saw it end. */ lostWith?: string | null };
}

interface ProcessOutputPayload {
  processId: string;
  data: string;
  /**
   * A pipes process's ring sequence of the newest chunk in this frame (B11). A PTY frame and the
   * drop marker carry none. A `/claude` completion names the seq that held its result line
   * (`process:turn`'s `outputSeq`), and {@link processStore.whenRendered} waits for it.
   */
  seq?: number;
}

interface ProcessExitedPayload extends ExitReport {
  processId: string;
}

/** `process:error` as the backend shapes it for a refused attach (see ProcessHandler). */
interface ProcessErrorPayload {
  error: string;
  processId?: string;
  correlationId?: string;
  /** `held-elsewhere`: a live client other than this window holds the process. */
  code?: string;
  holderClientId?: string;
}

/** The daemon told this window that another client took a process it held. */
interface ProcessDisplacedPayload {
  processId: string;
  sessionManagerId?: string;
  reason?: string;
  byClientId?: string;
}

interface PendingSpawn {
  sessionManagerId: string;
  command: string;
  args?: string[];
  kind: ProcessKind;
  cols: number;
  rows: number;
}

/** An inline terminal block's place, sent with its spawn (see `spawnProcess`). */
export interface SpawnPlacement {
  desktopId: string;
  ownerProcessId: string;
  executionId: string;
}

export { WHEN_RENDERED_BOUND_MS } from './process-output';

/** Options for {@link processStore.sendInput}. */
export interface SendInputOptions {
  /** This write starts a `/claude` turn (B11): the daemon counts it. Never set for an answer or an interrupt. */
  turnStart?: boolean;
  /** Who types, so keys the program never read can come back to them (unread-typing.svelte.ts). */
  typist?: string;
  /** The question of the program that this, a terminal's own reply, answers (terminal/question-answers.ts). */
  answers?: AnswerName;
  /** The key's number: it may be sent again, and `process:input-ack` answers it (terminal/typing-queue.ts). */
  typed?: TypedNumber;
}

/** What was typed into a program and never read, once it has ended. */
export interface UnreadTypingAnswer {
  text: string;
  /** Some typing was not read, and may have been hidden input: it is told of, never shown. */
  withheld: boolean;
}

/** How a {@link processStore.killProcess} ended. Never a silent no-op. */
export type KillOutcome =
  | { ok: true }
  | {
      ok: false;
      reason: 'unknown-process' | 'no-session-manager' | 'backend' | 'timeout' | 'disconnected';
      message: string;
    };

/** Silence budget for a kill; the backend's `rpc:progress` heartbeat restarts it. */
const KILL_SILENCE_MS = 10_000;
/** Silence budget for a takeover's attach; restarted the same way. */
const TAKEOVER_SILENCE_MS = 15_000;
/**
 * Silence budget for a spawn's `process:spawned`, restarted by the same heartbeat. Longer than the
 * spawning components' own budgets (inline terminal and `/claude`, 30s), so they give their verdict
 * first; this one only stops the bookkeeping of a spawn nobody will ever answer from living forever.
 */
export const PENDING_SPAWN_SILENCE_MS = 60_000;
/** Hard ceiling on spawns in flight, whatever their deadlines say. Oldest evicted first. */
export const MAX_PENDING_SPAWNS = 64;
/**
 * How many EXITED process models are kept. An exited model still answers questions — a kill of
 * a process this window saw exit resolves `ok` without a round trip, a late `process:output`
 * finds its owner — but a page left open for days spawns thousands, and every one used to stay
 * until the store reset. Beyond this the oldest exited ones are forgotten. Running, backgrounded
 * and detached processes are alive and are never evicted.
 */
export const MAX_RETAINED_EXITED_PROCESSES = 64;

/**
 * Base64-encode bytes without spreading them into one `String.fromCharCode(...bytes)` call.
 *
 * A spread passes every byte as a separate argument, and the engine's argument limit is in the
 * low hundreds of thousands — a large paste into a terminal threw `RangeError: Maximum call
 * stack size exceeded` and the input silently went nowhere. Chunked, so the argument count is
 * bounded whatever the input size.
 */
const BASE64_CHUNK_BYTES = 0x8000;
export function bytesToBase64(bytes: Uint8Array): string {
  let binary = '';
  for (let i = 0; i < bytes.length; i += BASE64_CHUNK_BYTES) {
    binary += String.fromCharCode(...bytes.subarray(i, i + BASE64_CHUNK_BYTES));
  }
  return btoa(binary);
}

function createProcessStore() {
  let processes = $state<Map<string, ProcessModel>>(new Map());
  let foregroundProcessId = $state<string | null>(null);
  let unsubscribes: (() => void)[] = [];
  const pendingSpawns = new Map<string, PendingSpawn>();
  /** The silence deadline of each pending spawn, by correlation id. */
  const pendingSpawnDeadlines = new Map<string, () => void>();
  /** Exited process ids, oldest first (insertion order) — see MAX_RETAINED_EXITED_PROCESSES. */
  const exitedOrder = new Set<string>();
  const output = createProcessOutput();

  function forgetPendingSpawn(correlationId: string): void {
    pendingSpawns.delete(correlationId);
    pendingSpawnDeadlines.get(correlationId)?.();
    pendingSpawnDeadlines.delete(correlationId);
  }

  /**
   * Records that a process exited and forgets the oldest exited models beyond the cap, removing
   * them from `next` (the caller's copy, which it then publishes as one map).
   */
  function retireExited(next: Map<string, ProcessModel>, processId: string): void {
    exitedOrder.delete(processId);
    exitedOrder.add(processId);
    while (exitedOrder.size > MAX_RETAINED_EXITED_PROCESSES) {
      const oldest = exitedOrder.values().next().value as string;
      exitedOrder.delete(oldest);
      if (next.get(oldest)?.state === 'exited') next.delete(oldest);
      output.forget(oldest);
    }
  }

  /**
   * Exits for processes this store has not seen yet. A program that dies at once (a missing
   * binary, a CLI that refuses and quits) can have its `process:exited` forwarded ahead of the
   * `process:spawned` that names it — the daemon's notification and its spawn reply travel on
   * nothing that orders them — and an exit for an unknown id used to be dropped, leaving the block
   * that spawned it running forever. Bounded like the early-output buffer; claimed once.
   */
  const earlyExits = new Map<string, { exitCode: number | null }>();

  function rememberEarlyExit(processId: string, exitCode: number | null): void {
    if (!earlyExits.has(processId) && earlyExits.size >= MAX_BUFFERED_PROCESSES) {
      const oldest = earlyExits.keys().next().value;
      if (oldest !== undefined) earlyExits.delete(oldest);
    }
    earlyExits.set(processId, { exitCode });
  }

  /** An exit that arrived before its process was bound, once; null when there was none. */
  function takeEarlyExit(processId: string): { exitCode: number | null } | null {
    const exit = earlyExits.get(processId);
    if (!exit) return null;
    earlyExits.delete(processId);
    return exit;
  }

  function getProcess(id: string): ProcessModel | undefined {
    return processes.get(id);
  }

  function getProcessesForSessionManager(sessionManagerId: string): ProcessModel[] {
    const result: ProcessModel[] = [];
    for (const proc of processes.values()) {
      if (proc.sessionManagerId === sessionManagerId) {
        result.push(proc);
      }
    }
    return result;
  }

  /**
   * @param usePty Whether the child gets a terminal. True (the default) for anything that DRAWS
   * — `/x`, shells, htop — which needs a window size and a line discipline. False for a child
   * that speaks a line PROTOCOL over stdio: a terminal echoes its input back, rewrites its line
   * endings and wraps it to a width, and the Claude CLI refuses to start under one at all,
   * because a tty stdin is how it decides nothing is being piped in.
   */
  function spawnProcess(
    sessionManagerId: string,
    command: string,
    cols: number,
    rows: number,
    args?: string[],
    usePty: boolean = true,
    cwd?: string,
    /** "Start again" after an agent-slot wait ended: the daemon runs the request it kept under this id. */
    respawnOf?: string,
    /**
     * Where the block lives (desktop, owning process, block). Carried so a spawn HELD for a server update can be
     * brought back in place by the backend if this page is gone when it continues (a reload).
     */
    placement?: SpawnPlacement,
    /** A restart of a terminal a stop or replace cut off: its id on the daemon that went (its shutdown-ledger record). */
    continueOf?: string,
    /** A restart of a recovered /claude chat: the chat whose prompt queue it takes over (the daemon moves it). */
    adoptQueueOf?: string,
    /** A terminal opened beside another: that one's daemon id. The daemon starts this one where that one is now. */
    cwdOf?: string,
    /** Said by a chat the user opened (user-open.ts). */
    opened: UserOpened = {},
    /** The tile whose command this starts: the daemon starts it once, whichever window asks. */
    tileStart?: TileStart,
    /** A /claude chat's thread: the chat, and the waiting message the daemon hands to this one. */
    thread?: { threadOf: string; threadItem: string }
  ): string {
    const correlationId = crypto.randomUUID();
    while (pendingSpawns.size >= MAX_PENDING_SPAWNS) {
      const oldest = pendingSpawns.keys().next().value;
      if (oldest === undefined) break;
      forgetPendingSpawn(oldest);
    }
    pendingSpawns.set(correlationId, {
      sessionManagerId,
      command,
      args,
      kind: 'pty',
      cols,
      rows
    });
    // A spawn whose reply never comes (the link dropped, the host went silent) is forgotten on
    // silence. The spawning component reports the failure; this only ends the bookkeeping.
    pendingSpawnDeadlines.set(correlationId, silenceDeadline(correlationId, PENDING_SPAWN_SILENCE_MS, () => {
      pendingSpawnDeadlines.delete(correlationId);
      pendingSpawns.delete(correlationId);
    }));
    send('process:spawn', { sessionManagerId, command, args, cols, rows, correlationId, usePty, cwd,
      ...(respawnOf ? { respawnOf } : {}), ...(placement ? { placement } : {}), ...(continueOf ? { continueOf, ...autoContinueFields() } : {}),
      ...(adoptQueueOf ? { adoptQueueOf } : {}), ...(cwdOf ? { cwdOf } : {}), ...(tileStart ?? {}), ...(thread ?? {}), ...opened, ...cellPixelFields() });
    return correlationId;
  }

  /**
   * Registers a process this page did not spawn.
   *
   * The session server owns processes across GUI restarts, so after a reload the
   * surviving PTYs exist on the server but not in this map. Every operation here
   * (foreground, input, resize, kill) short-circuits on an unknown id and — just as
   * bad — falls back to the DEFAULT session manager for routing, which sends a remote
   * terminal's traffic to the wrong host. Adopting the process first gives it both an
   * entry and its real sessionManagerId.
   *
   * A process already known is REBOUND to the manager the caller names. Every caller adopts with
   * the manager whose answer just proved the process alive (restore's re-verify, `sm:terminal`, a
   * chat's attach), and after the frontend↔GUI link comes back every manager id this page held is
   * one the new backend never registered. Keeping the old id sent each later attach, resize and
   * input under an id the backend could only route to the LOCAL daemon: a remote terminal's
   * reattach came back "Process … not found" from a daemon that never had it, and the block sat
   * on a red "Could not attach" while its process ran on.
   */
  function adoptProcess(
    processId: string,
    sessionManagerId: string,
    command: string,
    cols = 80,
    rows = 24
  ): void {
    const known = processes.get(processId);
    if (known) {
      if (sessionManagerId && known.sessionManagerId !== sessionManagerId) {
        const next = new Map(processes);
        next.set(processId, { ...known, sessionManagerId });
        processes = next;
        flushSync();
      }
      return;
    }

    const model: ProcessModel = {
      id: processId,
      sessionManagerId,
      pid: null,
      kind: 'pty',
      command,
      name: command,
      state: 'running',
      exitCode: null,
      cols,
      rows,
      history: [],
      startedAt: new Date().toISOString(),
      exitedAt: null
    };

    flushSync(() => {
      const next = new Map(processes);
      next.set(processId, model);
      processes = next;
    });
  }

  function backgroundProcess(processId: string): void {
    const proc = processes.get(processId);
    if (!proc) return;

    const newState = tryTransition(proc, 'backgrounded');
    if (!newState) return;

    const smId = proc.sessionManagerId;
    send('process:background', smId ? { processId, sessionManagerId: smId } : { processId });
    updateProcessState(processId, newState);

    if (foregroundProcessId === processId) {
      selectFallbackForeground(processId);
    }
  }

  function foregroundProcess(processId: string): void {
    const proc = processes.get(processId);
    if (!proc) return;

    if (proc.state === 'exited') return;

    // Background the current foreground process
    if (foregroundProcessId && foregroundProcessId !== processId) {
      const currentFg = processes.get(foregroundProcessId);
      if (currentFg && currentFg.state === 'running') {
        updateProcessState(foregroundProcessId, 'backgrounded');
      }
    }

    const smId = proc.sessionManagerId;
    send('process:foreground', smId ? { processId, sessionManagerId: smId } : { processId });
    flushSync(() => { foregroundProcessId = processId; });
  }

  /**
   * Reattaches to a process this page did not spawn — after an app restart or a reconnect — and
   * makes it the foreground process.
   *
   * <p>
   * This is NOT `foregroundProcess`, and the difference is the whole bug it fixes. Server-side,
   * `process.foreground` only flips state and drains the output ring; `process.attach` is what
   * rebinds `ManagedProcess._attachedClient` to the calling connection and reassigns ownership.
   * After a restart the old client is gone and `_attachedClient` has been nulled, so a foreground
   * drains into nothing: the buffer stays intact, the process keeps running, the panel renders
   * with the right label — and not one byte ever arrives. That is exactly what a restored
   * `/claude` or `htop` looked like.
   * </p>
   * <p>
   * cols/rows are sent because the restored terminal is measured fresh and may not match what the
   * PTY was last sized to; attach resizes as part of rebinding, so a TUI repaints at the right
   * dimensions instead of at the previous window's.
   * </p>
   */
  function attachProcess(
    processId: string,
    sessionManagerId?: string,
    cols?: number,
    rows?: number,
    /**
     * The client to displace, for a deliberate takeover. Only ever supplied by the user acting on
     * a `held-elsewhere` marker: the daemon refuses an unnamed takeover, which is what stops two
     * windows stealing each other's PTYs on every reload, so taking over has to name the holder
     * the refusal reported.
     */
    takeover?: string
  ): string {
    // Background whatever held the foreground, same as foregroundProcess: attaching a restored
    // terminal makes it the visible one.
    if (foregroundProcessId && foregroundProcessId !== processId) {
      const currentFg = processes.get(foregroundProcessId);
      if (currentFg && currentFg.state === 'running') {
        updateProcessState(foregroundProcessId, 'backgrounded');
      }
    }

    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    // No takeover. A reload re-attaches through the same GUI bridge client, which the daemon
    // always allows, and a GUI restart's old client is faulted, so the two legitimate cases
    // need none. A live holder that is neither is another window, and the daemon is meant to
    // refuse that — it used to be told `takeover: true` unconditionally, so two windows on the
    // shared instance stole every PTY from each other on every reload. The refusal comes back
    // as process:error with code 'held-elsewhere' (handled in initialize) and the block stays.
    const payload: Record<string, unknown> = { processId };
    if (smId) payload.sessionManagerId = smId;
    if (cols && cols > 0) payload.cols = cols;
    if (rows && rows > 0) payload.rows = rows;
    if (takeover) payload.takeover = takeover;
    Object.assign(payload, cellPixelFields());
    // Minted per attach, as for a spawn: the daemon's refusal echoes it, so the terminal that
    // asked can tell its own failed attach from another window's attach of the same process.
    const correlationId = crypto.randomUUID();
    payload.correlationId = correlationId;

    send('process:attach', payload);
    flushSync(() => { foregroundProcessId = processId; });
    return correlationId;
  }

  /**
   * Asks the daemon to repaint a process this window already shows: an attach by the client that
   * holds it, which the daemon answers with its current screen (PtyOutputPump.ResumeAsync) and a
   * fresh flow-control window. Unlike {@link attachProcess} it changes nothing here — the
   * foreground stays where it is — because the terminal asking is already the one on screen; it
   * only wants what it missed. The caller resets its terminal first (the paint assumes a fresh
   * one) and binds the returned correlation id, as for an attach, so a refusal reaches it.
   */
  function resyncProcess(processId: string, cols?: number, rows?: number, sessionManagerId?: string): string {
    const payload: Record<string, unknown> = { processId };
    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    if (smId) payload.sessionManagerId = smId;
    if (cols && cols > 0) payload.cols = cols;
    if (rows && rows > 0) payload.rows = rows;
    Object.assign(payload, cellPixelFields());
    const correlationId = crypto.randomUUID();
    payload.correlationId = correlationId;
    send('process:attach', payload);
    return correlationId;
  }

  /**
   * A deliberate takeover of a process another client holds, resolved with what happened. The
   * marker that offers it used to dismiss itself as soon as it SENT the attach, so a refused or
   * failed takeover (the holder moved on, the host dropped) left a quiet pane and no word. Settles
   * on `process:attached` for this process, a `process:error` echoing this attach, the link
   * dropping, or silence.
   */
  function takeOverProcess(
    processId: string,
    sessionManagerId: string | undefined,
    holderClientId: string
  ): Promise<{ ok: true } | { ok: false; message: string }> {
    return new Promise((resolve) => {
      const disposers: Array<() => void> = [];
      let settled = false;
      const settle = (outcome: { ok: true } | { ok: false; message: string }) => {
        if (settled) return;
        settled = true;
        for (const dispose of disposers) dispose();
        resolve(outcome);
      };
      // Subscribed before the send: a warm daemon can answer inside the same tick.
      disposers.push(on<{ processId?: string }>('process:attached', (payload) => {
        if (payload.processId === processId) settle({ ok: true });
      }));
      let correlationId = '';
      disposers.push(on<ProcessErrorPayload>('process:error', (payload) => {
        if (correlationId && payload.correlationId === correlationId) {
          settle({ ok: false, message: `Not taken over: ${payload.error || 'the host refused.'}` });
        }
      }));
      disposers.push(onConnectionChange((change) => {
        if (change.status === 'disconnected') settle({ ok: false, message: 'Not taken over: the connection to the backend dropped.' });
      }));
      correlationId = attachProcess(processId, sessionManagerId, undefined, undefined, holderClientId);
      disposers.push(silenceDeadline(correlationId, TAKEOVER_SILENCE_MS, () =>
        settle({ ok: false, message: 'Not taken over: the host did not answer.' })));
    });
  }

  /**
   * Kills a process and resolves with what actually happened — never silently.
   *
   * It used to return void and do nothing for an id this store did not know, so a caller could
   * not tell "killed" from "never asked" from "the host refused", and a chat closed on that
   * silence forgot the record of a CLI that was still running. Now every route ends in a
   * {@link KillOutcome}:
   *
   * - an unknown process with no session manager to address is refused up front
   *   (`unknown-process`) — routing it to the DEFAULT manager would kill on the wrong host;
   * - a process this store already saw exit is `ok` with nothing sent;
   * - otherwise the kill is confirmed by `process:killed` or `process:exited` for this id,
   *   refused by a `process:error` echoing this request's correlation id, and bounded by a
   *   deadline on silence (the backend's `rpc:progress` heartbeat restarts it) and by the link
   *   dropping.
   *
   * `sessionManagerId` names the owner when the caller knows it and this store may not — a
   * process killed the moment its spawn is answered, before this store's own handler has run.
   */
  function killProcess(
    processId: string,
    opts: { sessionManagerId?: string; timeoutMs?: number } = {}
  ): Promise<KillOutcome> {
    const proc = processes.get(processId);
    if (proc?.state === 'exited') return Promise.resolve({ ok: true });

    const smId = opts.sessionManagerId ?? proc?.sessionManagerId;
    if (!smId) {
      return Promise.resolve({
        ok: false,
        reason: proc ? 'no-session-manager' : 'unknown-process',
        message: proc
          ? 'The process has no session manager to address, so it could not be stopped.'
          : 'This window does not know that process, so it could not be stopped.'
      });
    }

    const correlationId = crypto.randomUUID();
    return new Promise<KillOutcome>((resolve) => {
      let done = false;
      const disposers: Array<() => void> = [];
      const settle = (outcome: KillOutcome) => {
        if (done) return;
        done = true;
        for (const dispose of disposers.splice(0)) dispose();
        resolve(outcome);
      };
      const gone = (payload: { processId?: string }) => {
        if (payload?.processId === processId) settle({ ok: true });
      };
      disposers.push(on<{ processId?: string }>('process:killed', gone));
      disposers.push(on<{ processId?: string }>('process:exited', gone));
      disposers.push(on<ProcessErrorPayload>('process:error', (payload) => {
        if (payload?.correlationId !== correlationId) return;
        // The owning host has no such process: it already ended, which is what a kill wants.
        // Treating it as a failure left a chat whose CLI had died uncloseable.
        if (payload.code === 'not-found') { settle({ ok: true }); return; }
        settle({ ok: false, reason: payload.code === LINK_DOWN_CODE ? 'disconnected' : 'backend', message: payload.error || 'The host refused to stop the process.' });
      }));
      disposers.push(silenceDeadline(correlationId, opts.timeoutMs ?? KILL_SILENCE_MS, () =>
        settle({ ok: false, reason: 'timeout', message: 'The host did not confirm the process was stopped.' })));
      disposers.push(onConnectionChange((change) => {
        if (change.status === 'disconnected') {
          settle({ ok: false, reason: 'disconnected', message: 'The connection to the backend dropped before the stop was confirmed.' });
        }
      }));
      send('process:kill', { processId, sessionManagerId: smId, correlationId });
    });
  }

  /**
   * Writes `data` to the process's stdin. Returns the correlation id the write was sent with: the
   * backend echoes it on a refusal (`process:error`), which is how a chat tells ITS refused input
   * from anyone else's — and how a restored chat's attach handler tells an input refusal from a
   * refused attach. Nothing answers an accepted write.
   */
  function sendInput(processId: string, data: string, sessionManagerId?: string, opts?: SendInputOptions): string {
    // Session server expects base64-encoded bytes in process.input
    const base64 = bytesToBase64(new TextEncoder().encode(data));
    const correlationId = crypto.randomUUID();
    const payload: Record<string, unknown> = { processId, data: base64, correlationId };
    // An explicit id wins; otherwise the process's own manager. Omitting both makes the backend
    // route to the DEFAULT session manager, i.e. a remote process's input lands on the wrong host.
    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    if (smId) payload.sessionManagerId = smId;
    if (opts?.turnStart) payload.turnStart = true;
    if (opts?.typist) payload.typist = opts.typist;
    if (opts?.answers) payload.answers = opts.answers;
    if (opts?.typed) payload.typed = opts.typed;
    send('process:input', payload);
    return correlationId;
  }

  /**
   * What `typist` typed into a program that has ended and that it never read. The daemon answers once, in the order of
   * the keys, so nothing typed after the asking is missed and nothing comes back twice.
   */
  function takeUnread(processId: string, typist: string, sessionManagerId?: string): Promise<RpcOutcome<UnreadTypingAnswer>> {
    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    return tryRequest<UnreadTypingAnswer>('process:take-unread',
      { processId, typist, ...(smId ? { sessionManagerId: smId } : {}) });
  }

  /** Runs `line` in the terminal's shell: the daemon types it at an empty prompt, or answers why it did not. */
  function runCommand(processId: string, line: string, sessionManagerId?: string): Promise<RpcOutcome<unknown>> {
    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    return tryRequest('process:run-command', { processId, line, ...(smId ? { sessionManagerId: smId } : {}) });
  }

  /**
   * Flow control (terminal/output-flow.ts): the terminal consumed `bytes` more output, or with
   * `stop` it will ack no more. Fire-and-forget — never answered.
   */
  function ackOutput(processId: string, ack: { bytes: number } | { stop: true }, sessionManagerId?: string): void {
    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    send('process:ack-output', smId ? { processId, ...ack, sessionManagerId: smId } : { processId, ...ack });
  }

  function resizeProcess(processId: string, cols: number, rows: number, sessionManagerId?: string): void {
    const smId = sessionManagerId ?? processes.get(processId)?.sessionManagerId;
    // The cell size rides along when known (terminal/cell-pixels.ts): the daemon sizes inline images
    // and the PTY's pixel size with it.
    const cell = cellPixelFields();
    send('process:resize', smId ? { processId, cols, rows, sessionManagerId: smId, ...cell } : { processId, cols, rows, ...cell });
  }

  /**
   * After the GUI↔backend bridge reconnects to a restarted backend, ask the daemon which
   * of our local processes actually survived. The new backend starts with empty session
   * tracking while the persistent daemon still holds the live sessions, so without this the
   * UI would keep showing dead terminals as live and could send keystrokes to IDs the new
   * backend never heard of. The backend replies by emitting process:exited for any process
   * the daemon no longer tracks (handled by the existing process:exited path, which flips
   * the terminal's exited guard). Only LOCAL session managers are reconciled here — remote
   * (WSL/SSH) reconnect is owned by the workspace reconcile path.
   */
  function reconcileLocalSessions(previousDaemonInstanceId?: string): void {
    const byManager = new Map<string, string[]>();
    for (const proc of processes.values()) {
      const smId = proc.sessionManagerId;
      if (!smId || proc.state === 'exited') continue;
      if (isRemoteSessionManager(smId)) continue;
      const list = byManager.get(smId) ?? [];
      list.push(proc.id);
      byManager.set(smId, list);
    }

    if (byManager.size === 0) return;

    const sessions = [...byManager.entries()].map(([sessionManagerId, processIds]) => ({
      sessionManagerId,
      processIds,
      // The daemon they ran under, so one a live upgrade or a crash recovery replaced is not taken for it: a process its
      // successor does not have was cut off, where the same daemon not having it means that it ended.
      ...(previousDaemonInstanceId ? { daemonInstanceId: previousDaemonInstanceId } : {})
    }));
    send('session:reconcile', { sessions });
  }

  /**
   * The daemon these processes ran under is gone (restarted, or replaced): nothing may be typed into
   * them, but they did not exit — no exit code is invented, and the casualty itself is reported by
   * the desktop store (inline-pty-interruption.ts).
   */
  function interruptProcesses(processIds: string[]): void {
    let next: Map<string, ProcessModel> | null = null;
    for (const processId of processIds) {
      const existing = processes.get(processId);
      if (!existing) continue;
      const newState = tryTransition(existing, 'exited');
      if (!newState) continue;
      next ??= new Map(processes);
      next.set(processId, { ...existing, state: newState, exitedAt: new Date().toISOString() });
      retireExited(next, processId);
    }
    if (!next) return;
    processes = next;
    flushSync();
  }

  /** The daemon holds a process that {@link interruptProcesses} had taken for gone: it runs, and its keys go to it again. */
  function reviveProcess(processId: string): void {
    const existing = processes.get(processId);
    if (existing?.state !== 'exited') return;
    exitedOrder.delete(processId);
    earlyExits.delete(processId);
    const next = new Map(processes);
    next.set(processId, { ...existing, state: 'running', exitCode: null, endedForGood: undefined, exitedAt: null });
    processes = next;
    flushSync();
  }

  /**
   * The daemon started the process again under the same id (a thread that was stopped, `claude-rests`): it runs, and its
   * frames are numbered from the start. Nothing kept of the old run is waited for or replayed.
   */
  function startedAgain(processId: string): void {
    output.startedAgain(processId);
    reviveProcess(processId);
  }

  function updateProcessState(processId: string, state: ProcessModelState): void {
    const existing = processes.get(processId);
    if (!existing) return;

    flushSync(() => {
      const next = new Map(processes);
      next.set(processId, { ...existing, state });
      processes = next;
    });
  }

  function selectFallbackForeground(excludeId: string): void {
    let fallback: string | null = null;
    for (const proc of processes.values()) {
      if (proc.id !== excludeId && proc.state !== 'exited') {
        fallback = proc.id;
      }
    }
    flushSync(() => { foregroundProcessId = fallback; });
  }

  function initialize(): void {
    cleanup();

    unsubscribes.push(
      on<ProcessCreatedPayload>('process:spawned', (payload) => {
        const pending = pendingSpawns.get(payload.correlationId);
        if (!pending) return;
        forgetPendingSpawn(payload.correlationId);

        const model: ProcessModel = {
          id: payload.processId,
          sessionManagerId: payload.sessionManagerId,
          pid: payload.pid,
          kind: pending.kind,
          command: pending.command,
          name: pending.command,
          state: 'running',
          exitCode: null,
          cols: pending.cols,
          rows: pending.rows,
          history: [],
          startedAt: new Date().toISOString(),
          exitedAt: null
        };

        flushSync(() => {
          const next = new Map(processes);
          next.set(payload.processId, model);
          processes = next;
        });
        // It already ended (its exit outran this reply): the model says so too. The memo stays
        // for the block that spawned it to claim (takeEarlyExit).
        const early = earlyExits.get(payload.processId);
        if (early) markExited(payload.processId, early.exitCode);
        else if (payload.ended) markExited(payload.processId, payload.ended.exitCode ?? null);
      })
    );

    unsubscribes.push(
      on<ProcessOutputPayload>('process:output', (payload) => {
        // Deliberately NOT gated on `processes.has(payload.processId)`.
        //
        // Output can arrive before the process is in the map at all. The daemon starts
        // notifying the moment the process writes, while process:spawned still has to travel
        // back — over a bridge, for a remote session. Dropping in that window loses whatever
        // the process said first, and for an interactive shell that is the prompt, which bash
        // prints exactly once: the terminal then renders nothing but whitespace forever.
        //
        // Measured against the WSL and SSH fixtures, that is exactly what happened — an xterm
        // visible and empty, which read as 'remote PTYs intermittently deliver no output' and
        // failed the Ctrl+C, ED25519, ECDSA and noserver specs alike. Locally the round trip is
        // short enough that the race rarely lands, which is why only remote sessions showed it.
        //
        // earlyOutput is keyed by processId and flushed by onOutput() independently of this
        // map, so buffering an id we have not seen yet replays correctly once its consumer
        // subscribes. It is byte-capped per process, and the number of distinct unknown ids is
        // capped below, so a stream for a process that never materialises cannot grow forever.

        // Session server sends output as base64-encoded bytes; decode before
        // passing to xterm so the terminal receives raw bytes, not base64 text.
        // The hot path of every flood (utils/base64.ts: why not Uint8Array.from(atob(...))).
        const bytes = base64ToBytes(payload.data);

        output.deliver(payload.processId, bytes, typeof payload.seq === 'number' ? payload.seq : undefined);
      })
    );

    // A refused attach: a live client other than this window holds the process. It is alive,
    // so nothing here is torn down — the record and the block stay, and the interruption store
    // says why the pane is quiet. (Spawn failures carry a correlationId and are handled by the
    // component that spawned; they never carry this code.)
    unsubscribes.push(
      on<ProcessErrorPayload>('process:error', (payload) => {
        // A refused spawn is answered: its bookkeeping goes (the component reports the failure).
        if (payload.correlationId && pendingSpawns.has(payload.correlationId)) {
          forgetPendingSpawn(payload.correlationId);
          return;
        }
        if (payload.code !== 'held-elsewhere' || !payload.processId) return;
        const existing = processes.get(payload.processId);
        interruptions.report({
          sessionManagerId: existing?.sessionManagerId ?? '',
          sessionIds: [payload.processId],
          reason: 'held-elsewhere',
          // Carried so the pane marker can offer a takeover. Without the holder there is nothing
          // to displace and the marker can only describe the problem.
          holderClientId: payload.holderClientId
        });
      })
    );

    // Another client named this window's bridge in a takeover and the daemon handed the
    // process over. Stop showing it as running here: it is detached from THIS client, not
    // exited, and the interruption says where it went.
    unsubscribes.push(
      on<ProcessDisplacedPayload>('process:displaced', (payload) => {
        const existing = processes.get(payload.processId);
        if (!existing) return;

        const newState = tryTransition(existing, 'detached');
        if (newState) {
          flushSync(() => {
            const next = new Map(processes);
            next.set(payload.processId, { ...existing, state: newState });
            processes = next;
          });
        }
        interruptions.report({
          sessionManagerId: payload.sessionManagerId ?? existing.sessionManagerId,
          sessionIds: [payload.processId],
          reason: 'held-elsewhere',
          // Who took it. A take-back is the same act as a takeover, and needs the same name.
          holderClientId: payload.byClientId
        });
      })
    );

    function markExited(processId: string, exitCode: number | null | undefined, forGood?: boolean): void {
      const existing = processes.get(processId);
      if (!existing) {
        rememberEarlyExit(processId, exitCode ?? null);
        return;
      }

      const newState = tryTransition(existing, 'exited');
      if (!newState) return;

      const next = new Map(processes);
      next.set(processId, {
        ...existing,
        state: newState,
        exitCode: exitCode ?? existing.exitCode,
        ...(forGood === undefined ? {} : { endedForGood: forGood }),
        exitedAt: new Date().toISOString()
      });
      retireExited(next, processId);
      processes = next;
      flushSync();
    }

    unsubscribes.push(
      on<ProcessExitedPayload>('process:exited', (payload) => {
        markExited(payload.processId, reportedExitCode(payload), endedForGood(payload));
      })
    );

    // The reply to a confirmed kill. The process is gone even when no `process:exited` follows it
    // (a pipes child, a daemon that answers the kill and drops the notification): without this the
    // model stayed `running` for the life of the page, and never became eligible to be forgotten.
    unsubscribes.push(
      on<{ processId?: string }>('process:killed', (payload) => {
        if (payload?.processId) markExited(payload.processId, null);
      })
    );

    // The daemon restarted under these processes (session:reconcile's `known: false`). They are
    // gone — nothing may be typed into them — but they did not exit: no exit code is invented, and
    // the casualty itself is reported by the desktop store (inline-pty-interruption.ts).
    unsubscribes.push(
      on<{ processIds?: string[]; reason?: string }>('process:interrupted', (payload) => {
        if (payload.reason !== 'daemon-restarted' || !payload.processIds?.length) return;
        interruptProcesses(payload.processIds);
      })
    );

    // This computer's daemon was replaced while the page and the backend stayed up: a crash, a restart, a live
    // upgrade. The link this page watches never dropped, so nothing below would ask — and a /claude chat, whose
    // process went with the daemon, kept saying "Ready".
    for (const event of ['connection:daemonRestarted', 'connection:daemonUpgraded']) {
      unsubscribes.push(
        on<{ connectionKey?: string; previousDaemonInstanceId?: string }>(event, (payload) => {
          if (payload?.connectionKey === 'local') reconcileLocalSessions(payload.previousDaemonInstanceId);
        })
      );
    }

    // Reconcile against the daemon whenever the backend link comes back after a drop
    // (a genuine reconnect, not the first connect). See reconcileLocalSessions.
    unsubscribes.push(
      onConnectionChange((change) => {
        if (change.status === 'connected' && change.reconnected) {
          reconcileLocalSessions();
        }
      })
    );
  }

  function cleanup(): void {
    for (const unsub of unsubscribes) {
      unsub();
    }
    unsubscribes = [];
    processes = new Map();
    foregroundProcessId = null;
    for (const dispose of pendingSpawnDeadlines.values()) dispose();
    pendingSpawnDeadlines.clear();
    pendingSpawns.clear();
    output.clear();
    earlyExits.clear();
    exitedOrder.clear();
  }

  return {
    get processes() {
      return processes;
    },
    get foregroundProcessId() {
      return foregroundProcessId;
    },
    getProcess,
    getProcessesForSessionManager,
    spawnProcess,
    adoptProcess,
    attachProcess,
    resyncProcess,
    takeOverProcess,
    interruptProcesses,
    reviveProcess,
    startedAgain,
    backgroundProcess,
    foregroundProcess,
    killProcess,
    sendInput,
    takeUnread,
    runCommand,
    resizeProcess,
    ackOutput,
    onOutput: output.onOutput,
    takeEarlyExit,
    whenRendered: output.whenRendered,
    /** Sizes of the per-process bookkeeping. Test/diagnostic use — growth with no live work is a leak. */
    retainedCounts: () => ({
      processes: processes.size,
      pendingSpawns: pendingSpawns.size,
      pendingSpawnDeadlines: pendingSpawnDeadlines.size,
      ...output.counts()
    }),
    initialize,
    cleanup
  };
}

export const processStore = createProcessStore();
