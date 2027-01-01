/** 
 * Gets the block its process: starts it once the terminal has a size, or attaches to the one it had, and follows what the
 * daemon says of it until the end.
 */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { spawnedLaunch } from '$lib/stores/launch';
import { on } from '$lib/stores/messages';
import { processStore } from '$lib/stores/process.svelte';
import { ptyReattach } from '$lib/stores/pty-reattach';
import { typingQueues } from '$lib/stores/typing-queues.svelte';
import { unreadTyping } from '$lib/stores/unread-typing.svelte';
import { cellSizeKnown } from '$lib/terminal/cell-pixels';
import { hasTerminalBox, onFirstBox } from '$lib/terminal/first-box';
import { reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
import { classifyAttachError, UNMEASURED_SPAWN, UNSEEN_START_MS } from '$lib/utils/pty-attach';
import type { ExecutionRenderState } from '$lib/types';
import type { PtyBlock, BlockProps } from './block.svelte';
import type { Waits } from './waits.svelte';
import type { Typing } from './typing.svelte';
import type { Sizing } from './sizing.svelte';
import type { KeptScreen } from './kept-screen.svelte';
import type { LiveFit } from './live-fit.svelte';
import type { Output } from './output.svelte';
import type { ProgramExit } from './program-exit';

/** What was before this start. */
export interface PastOfBlock {
  /** The block had ended when it was mounted: it asks for its last screen, and has nothing to report. */
  readonly ended: boolean;
  /** What is kept of such a block when it is older than the end: drawn if the daemon has no last screen. */
  readonly olderScreen: ExecutionRenderState['screen'];
  /** From now on the program is told the size of its box. */
  followBox(): void;
}

export function startSession(block: PtyBlock, props: BlockProps, waits: Waits, typing: Typing, sizing: Sizing, kept: KeptScreen, fit: LiveFit, output: Output, exit: ProgramExit,
  past: PastOfBlock) {
  /** Waiting for a first box (first-box.ts), and for the program to start without one. */
  let stopBoxWait: (() => void) | null = null;
  let unseenStartTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** Fallback kick for the first layout pass when rAF is suspended (hidden document). */
  let layoutKickTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let unsubProcessSpawned: (() => void) | null = null;
  let unsubProcessAttached: (() => void) | null = null;
  let unsubProcessExited: (() => void) | null = null;
  let unsubProcessError: (() => void) | null = null;
  let unsubSpawnFailed: (() => void) | null = null;
  let unsubSpawnResent: (() => void) | null = null;
  let unsubProcessOutput: (() => void) | null = null;
  let unsubReattach: (() => void) | null = null;
  /** The bound-but-blank resync (RESYNC_UNPAINTED_MS), cleared on teardown. */
  let unpaintedResyncId: ReturnType<typeof setTimeout> | null = null;

  function sessionReady() {
    past.followBox();
    if (block.processId && !block.exited) typing.bind(block.processId);
  }

  let spawnCorrelationId: string | null = null;
  /** The spawn in flight was adopted from the store, not sent at this terminal's measured size. */
  let spawnAdopted = false;
  /** This block's own `process:attach`, so its refusal is told apart from another window's. */
  let attachCorrelationId: string | null = null;
  /** This block starts a tile's command. Read now: the store may have dropped the block by the time the answer is here. */
  const startsTile = !!desktopStore.tileStartOf(props.executionId);
  /** The correlation id of a soft reattach still unanswered: its refusal is ignored (pty-reattach.ts). */
  let softAttachCorrelationId: string | null = null;
  let ourSessionCreated = false;

  /**
   * Makes this terminal show what the daemon's screen shows, whatever it missed. The ONE remedy
   * for every way the stream reaching this block can diverge from the process — a reconnect
   * that cut it (pty-reattach.ts), bytes this window lost before it subscribed (onOutput's
   * onGap), a block that is bound and still blank when the program should have drawn
   * (RESYNC_UNPAINTED_MS). The daemon holds the screen (PtyScreen), so the cure never depends
   * on having seen byte zero: an attach by the holder paints the current screen. The terminal
   * is reset first — through the write queue, so it lands after whatever old output is still
   * being parsed and before the paint, which assumes a fresh terminal.
   *
   * A reconnect puts the waiting strip back up (the user should see it) and makes the process
   * the foreground one, as any attach does; a gap or a blank block resyncs quietly and leaves
   * both alone.
   */
  function resyncFromScreen(id: string, reason: 'reattach' | 'gap' | 'unpainted', soft = false) {
    if (block.destroyed || block.exited || !block.pty || block.processId !== id) return;
    clearUnpaintedResync();
    // Whatever the gate still holds predates the reset below; the paint replaces it.
    output.outputGate?.reset();
    // The daemon starts a new flow-control window with every claim; the next output opens a
    // new one here too (flowFor), acked from zero.
    output.endFlow(false);
    block.maxCursorY = 0;
    if (reason === 'reattach') waits.startWaiting('reattaching');
    block.pendingWrites++;
    block.pty.terminal.write('\x1bc', () => { block.pendingWrites--; });
    output.awaitModes();
    attachCorrelationId = reason === 'reattach'
      ? processStore.attachProcess(id, block.routeManager(id), block.lastCols, block.lastRows)
      : processStore.resyncProcess(id, block.lastCols, block.lastRows, block.routeManager(id));
    if (reason === 'reattach') typingQueues.reattached(id);
    softAttachCorrelationId = soft ? attachCorrelationId : null;
  }

  /**
   * How long a freshly bound block may stay blank before it asks the daemon for its screen.
   * Under WAIT_SLOW_MS, so a block that lost its first burst has healed before it says it is
   * still waiting. Once per bind: a program that genuinely has not drawn (a slow starter, a
   * `sleep` on a PTY) costs one attach that paints a blank screen, never a loop.
   */
  const RESYNC_UNPAINTED_MS = 2500;
  function clearUnpaintedResync() {
    if (unpaintedResyncId !== null) clearTimeout(unpaintedResyncId);
    unpaintedResyncId = null;
  }
  function armUnpaintedResync(id: string) {
    clearUnpaintedResync();
    if (block.destroyed) return;
    unpaintedResyncId = setTimeout(() => {
      unpaintedResyncId = null;
      if (waits.painted) return;
      // Hidden output is held by the gate, not lost: ask again once it could have been written.
      if (output.outputGate?.mode === 'hidden') { armUnpaintedResync(id); return; }
      resyncFromScreen(id, 'unpainted');
    }, RESYNC_UNPAINTED_MS);
  }

  function listenForReattach(id: string) {
    unsubReattach?.();
    unsubReattach = ptyReattach.on(id, (o) => resyncFromScreen(id, 'reattach', o.soft));
  }

  /** When the first layout was asked for: how long this terminal has been without a box. */
  const layoutAskedAt = Date.now();

  async function sizeAndCreate() {
    // Awaited only while a font loads: a box is reported before its first paint, and the size belongs in that frame.
    if (document.fonts?.status === 'loading') {
      try { await document.fonts.ready; } catch {}
    }
    if (!block.pty || !block.containerRef || block.destroyed || block.exited) return;
    if (!hasTerminalBox(block.containerRef)) {
      waitForBox();
      return;
    }
    block.cellWidth = 0;
    block.cellHeight = 0;
    const result = sizing.fitTerminal();
    if (!result) return;
    if (unseenStartTimeoutId !== null) clearTimeout(unseenStartTimeoutId);
    unseenStartTimeoutId = null;
    const { height } = block.containerRef.getBoundingClientRect();
    block.lastCols = result.cols;
    block.lastRows = result.rows;
    if (sizing.cellsEstimated) sizing.refitOnceMeasured();
    fit.beginLiveFit(height);

    if (ourSessionCreated || spawnCorrelationId) {
      // Started unseen: the program learns its real size now, or once its spawn is answered (spawnAdopted).
      fit.growLiveFit();
      sizing.tellSize();
    } else if (props.attachSessionId) {
      block.processId = props.attachSessionId;
      ourSessionCreated = true;
      // Subscribe to output BEFORE attaching: the server replays its buffered scrollback as
      // part of the attach, so the listener must be registered first or the replay is dropped
      // (the attach path previously never subscribed — attaching showed nothing).
      // No onGap: the attach below paints the daemon's screen, which covers any gap.
      unsubProcessOutput = processStore.onOutput(props.attachSessionId, output.receiveOutput);
      // attach, NOT foreground. Only process.attach rebinds the server-side
      // ManagedProcess._attachedClient to this connection; foreground merely flips state and
      // drains into whatever client is bound — which, after an app restart, is nothing at all.
      // Using foreground here is why a restored /claude or htop came back with the right label
      // and a permanently empty terminal. See processStore.attachProcess.
      // Under the manager the process is bound to NOW (processStore, rebound by every re-verify),
      // not the one this block was created with: after the link to the backend comes back that
      // id is one the new backend never registered, and an attach under it was asked of the
      // local daemon — whose "not found" for a remote terminal is true of itself only.
      output.awaitModes();
      // An ended one is only read: it does not take the foreground from a terminal that runs.
      attachCorrelationId = past.ended
        ? processStore.resyncProcess(props.attachSessionId, block.lastCols, block.lastRows, block.routeManager(props.attachSessionId))
        : processStore.attachProcess(props.attachSessionId, block.routeManager(props.attachSessionId), block.lastCols, block.lastRows);
      listenForReattach(props.attachSessionId);
      if (!past.ended) props.onSessionCreated?.(props.attachSessionId);
      sessionReady();
    } else {
      startProgram();
    }
  }

  /**
   * A pane drawn as a strip or as text, a docked tile, a desktop nobody looks at: no box may ever come. The browser
   * says when one does, and the program is asked for all the same (it used to start only when the user went there).
   */
  function waitForBox() {
    if (block.destroyed || block.exited || stopBoxWait || !block.containerRef) return;
    stopBoxWait = onFirstBox(block.containerRef, () => {
      stopBoxWait = null;
      if (!block.exited) void sizeAndCreate();
    });
    if (unseenStartTimeoutId !== null) return;
    unseenStartTimeoutId = setTimeout(() => {
      if (!block.destroyed && !block.exited && !props.attachSessionId && !spawnCorrelationId) startUnseen();
    }, Math.max(0, layoutAskedAt + UNSEEN_START_MS - Date.now()));
  }

  /** Ask for the program at `lastCols` x `lastRows`. */
  function startProgram() {
    // The store ended this block while it waited for a box (its spawn was refused or cancelled): it stays ended.
    if (props.completed) return;
    // A spawn already in flight for this block means this component is the REPLACEMENT for
    // one that asked for it and was unmounted before the reply came back (a foreground
    // switch, a refresh — the window is spawn-latency wide). Adopt its correlation id
    // instead of spawning again: a second process would leave the first running unseen,
    // with nothing holding its id to kill it. The store outlives the component and carries
    // the binding either way (see desktopStore.registerInlineSpawn).
    const adopted = desktopStore.getPendingInlineSpawn(props.executionId);
    if (adopted) {
      spawnCorrelationId = adopted;
      waits.slotCorrelationId = adopted;
      // Its size was asked by someone else (a remount's predecessor, or the store's spawn of a restart sent
      // before this terminal had a box): the PTY is told this terminal's measured size once it binds.
      spawnAdopted = true;
      return;
    }
    // Before it starts: timg asks for the size of a cell once, at once.
    sizing.noteMeasuredCells();
    sizing.cellSizeTold = cellSizeKnown();
    spawnCorrelationId = processStore.spawnProcess(props.sessionManagerId!, props.command ?? '', block.lastCols, block.lastRows, props.args, true, props.cwd, props.respawnOf,
      desktopStore.inlineSpawnPlacement(props.executionId), props.continueOf, undefined, props.cwdOf, undefined,
      desktopStore.tileStartOf(props.executionId));
    waits.slotCorrelationId = spawnCorrelationId;
    // With what was asked for, so the store can send it again if the daemon answers that it
    // no longer knows the session manager (see desktopStore.respawnAfterSessionManagerGone).
    desktopStore.registerInlineSpawn(props.executionId, spawnCorrelationId,
      { command: props.command ?? '', args: props.args, cols: block.lastCols, rows: block.lastRows, cwd: props.cwd, ...(props.respawnOf ? { respawnOf: props.respawnOf } : {}),
        ...(props.continueOf ? { continueOf: props.continueOf } : {}), ...(props.cwdOf ? { cwdOf: props.cwdOf } : {}) });
  }

  /** The size of a program whose terminal has no box yet (UNMEASURED_SPAWN). */
  function sizeUnseen() {
    block.lastCols = UNMEASURED_SPAWN.cols;
    block.lastRows = UNMEASURED_SPAWN.rows;
    // The emulator is the size the program draws for, so what it draws before it is seen is not wrapped wrong.
    block.pty?.terminal.resize(block.lastCols, block.lastRows);
  }

  /** Start the program of a terminal that has no box. */
  function startUnseen() {
    sizeUnseen();
    spawnAdopted = true;
    startProgram();
  }

  // Kick off the first layout pass on the next frame when we can, but never
  // *depend* on a frame arriving: requestAnimationFrame is suspended while the
  // document is hidden (minimised window, background tab, an off-screen host
  // window). Gating session spawn on rAF alone meant a PTY launched while the
  // window was hidden never spawned at all — no process, no output, no error,
  // just an empty terminal pane that stayed blank until the tab was shown.
  // Whichever of the two fires first wins; startLayout is idempotent.
  let layoutStarted = false;
  function startLayout() {
    if (layoutStarted || block.destroyed) return;
    layoutStarted = true;
    void sizeAndCreate();
  }
  requestAnimationFrame(startLayout);
  layoutKickTimeoutId = setTimeout(startLayout, 100);

  // An attach sets the size it was sent with. The backend may still have been reaching the host when a later size was
  // sent, and that one is then dropped, or handled first and undone. The answer says which size the program has.
  unsubProcessAttached = on<{ processId?: string; cols?: number; rows?: number }>('process:attached', (payload) => {
    if (!block.processId || payload.processId !== block.processId || !payload.cols || !payload.rows) return;
    if (payload.cols !== block.lastCols || payload.rows !== block.lastRows) sizing.tellSize();
  });

  unsubProcessSpawned = on<{ correlationId: string; processId: string; pid: number; sessionManagerId: string; command?: string; args?: string[]; cwd?: string;
    existing?: boolean; ended?: { exitCode?: number | null; lostWith?: string | null } }>('process:spawned', (payload) => {
    if (ourSessionCreated) return;
    if (payload.correlationId !== spawnCorrelationId) return;
    // It ran on a server that stopped: the store brings the tile back in this block's place.
    if (startsTile && payload.ended?.lostWith) return;

    block.processId = payload.processId;
    if (payload.sessionManagerId) block.answeringManager = payload.sessionManagerId;
    ourSessionCreated = true;
    sessionReady();
    const cellsAreNews = !sizing.cellSizeTold && cellSizeKnown();
    if ((spawnAdopted || cellsAreNews) && !payload.existing && block.lastCols > 0 && block.lastRows > 0) sizing.tellSize();

    const boundId = payload.processId;
    unsubProcessOutput = processStore.onOutput(boundId, output.receiveOutput, () => resyncFromScreen(boundId, 'gap'));
    listenForReattach(boundId);
    armUnpaintedResync(boundId);

    props.onSessionCreated?.(payload.processId, spawnedLaunch(payload));

    // Its exit outran this reply (a program that quits at once): `process:exited` named an
    // id this block did not have yet, so it is claimed here or the block runs forever.
    const early = processStore.takeEarlyExit(payload.processId) ?? payload.ended;
    if (early) {
      if (!block.exited) exit.handleExit(early.exitCode ?? null);
      unreadTyping.ended(payload.processId, true);
    } else if (payload.existing) {
      // Another window started it (the daemon starts a tile's command once): this one attaches, which paints its screen.
      output.awaitModes();
      attachCorrelationId = processStore.attachProcess(boundId, block.routeManager(boundId), block.lastCols, block.lastRows);
    }
  });

  unsubProcessExited = on<{ processId: string } & ExitReport>('process:exited', (payload) => {
    // Once: a window that comes back after the end is told again, with the last screen (EndedScreens in the daemon).
    if (payload.processId === block.processId && block.pty && !block.exited) {
      exit.handleExit(reportedExitCode(payload));
    }
  });

  // Spawn failure. Without this the terminal waits forever for a process:spawned
  // that never arrives, leaving an empty PTY pane with no exit code and no
  // explanation — the same blank block for an unknown command, an unregistered
  // session, and an unreachable bridge alike. Match on correlationId so only the
  // component that requested this spawn reacts to it.
  unsubProcessError = on<{ error: string; correlationId?: string; code?: string; processId?: string }>('process:error', (payload) => {
    // A refusal of something typed here. Never silent: a pane that takes focus and drops every
    // key reads as a hung program. What it means is decided once (classifyInputError).
    if (payload.correlationId && typing.inputCorrelations.delete(payload.correlationId)) return typing.inputRefused(payload);
    // An attach's refusal. It used to be ignored (this handler only knew spawns), so a block
    // re-attaching to a process that died while it was unmounted sat live and empty for good.
    // A spawned block attaches too once a reconnect re-attaches it (listenForReattach).
    const attachTarget = props.attachSessionId ?? (attachCorrelationId ? block.processId : null);
    // A soft reattach (pty-reattach.ts) was asked before restore had a verdict: its refusal proves nothing here,
    // and restore's verdict — alive, exited, or lost with its daemon — is what the block shows.
    if (softAttachCorrelationId && payload.correlationId === softAttachCorrelationId) {
      softAttachCorrelationId = null;
      return;
    }
    if (attachTarget && !block.exited) {
      const verdict = classifyAttachError(payload, { processId: attachTarget, correlationId: attachCorrelationId });
      if (past.ended) {
        // Its last screen is not kept any more, or cannot be had: the block shows the older one, or stays the empty
        // record it was.
        if (verdict === 'ignore') return;
        if (past.olderScreen) kept.drawScreen(past.olderScreen);
        exit.handleExit(null);
        return;
      }
      if (verdict === 'restarted') {
        // Its daemon was replaced (the backend retired the manager it ran under): a casualty,
        // not an exit — a tombstone with Restart, and the record kept.
        typingQueues.ended(attachTarget);
        unreadTyping.ended(attachTarget, true);
        desktopStore.reportProcessesLostWithDaemon([attachTarget]);
      } else if (verdict === 'gone') {
        // The owning host says the process does not exist: end the block, and (through
        // onSessionExited) forget its restore record.
        block.pty?.terminal.writeln(`\x1b[90m[process no longer running]\x1b[0m`);
        exit.handleExit(-1);
        unreadTyping.ended(attachTarget, false);
      } else if (verdict === 'failed') {
        // Not proven gone: an `unverified` interruption, never a raw error line. The block keeps
        // its screen and record; it is retried quietly, then its pane marker (below) offers
        // Retry and Dismiss and the owner's dock card shows it (inline-attach-failure.ts).
        desktopStore.reportInlineAttachFailure(props.executionId, attachTarget, payload.error);
      }
      return;
    }
    if (ourSessionCreated || !spawnCorrelationId) return;
    if (payload.correlationId !== spawnCorrelationId) return;
    // The daemon no longer knows the session manager (it restarted). The store owns that
    // refusal: it rebinds and resends (onInlineSpawnResent below), or ends the block with the
    // error (onInlineSpawnFailed). Acting here too would race it.
    // So is a wait for an agent slot the user cancelled (`slot-cancelled`): the store ends the
    // block with a plain note, since nothing started, and tells this terminal to stop waiting.
    // And a question about the other computer (`remote-compile`): the block ends with it and a button.
    if (payload.code === 'session-manager-gone' || payload.code === 'slot-cancelled' || payload.code === 'remote-compile') return;
    waits.spawnFailure = payload.error;
    block.pty?.terminal.writeln(`\x1b[31m${payload.error}\x1b[0m`);
    typing.noteNeverSent();
    exit.handleExit(-1);
  });

  // The store ended this block's spawn — the link dropped, or the backend went silent past the
  // spawn's deadline. The error is on the block already; stop waiting and close the pane.
  // The request may be one this terminal has not adopted yet (it still waits for a box).
  unsubSpawnFailed = desktopStore.onInlineSpawnFailed(props.executionId, () => {
    if (ourSessionCreated || block.exited) return;
    spawnCorrelationId = null;
    waits.slotCorrelationId = null;
    typing.noteNeverSent();
    exit.handleExit(-1);
  });

  // The store sent this block's spawn again after rebinding its process: the reply that binds
  // the terminal now carries the new correlation id.
  unsubSpawnResent = desktopStore.onInlineSpawnResent(props.executionId, (correlationId) => {
    if (ourSessionCreated || block.exited) return;
    spawnCorrelationId = correlationId;
    waits.slotCorrelationId = correlationId;
    // Sent again as it was asked for first, which can be before this terminal was measured.
    if (!block.lastCols) sizeUnseen();
    spawnAdopted = true;
  });

  function dispose() {
    stopBoxWait?.();
    stopBoxWait = null;
    if (unseenStartTimeoutId !== null) clearTimeout(unseenStartTimeoutId);
    if (layoutKickTimeoutId !== null) clearTimeout(layoutKickTimeoutId);
    unsubProcessSpawned?.();
    unsubProcessAttached?.();
    unsubProcessExited?.();
    unsubProcessError?.();
    unsubSpawnFailed?.();
    unsubSpawnResent?.();
    unsubProcessOutput?.();
    unsubReattach?.();
    if (unpaintedResyncId !== null) clearTimeout(unpaintedResyncId);
    unpaintedResyncId = null;
  }

  return {
    resyncFromScreen, dispose
  };
}

export type PtySession = ReturnType<typeof startSession>;
