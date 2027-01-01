/**
 * The connects restore has out, and where a process is once one settles: still on its tab, moved to another desktop,
 * detached, or closed meanwhile, in which case what the connect brought up is ended.
 */
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { recordDiagnostic } from '$lib/utils/client-diagnostics';
import type { DesktopProcess } from '$lib/types/desktop';
import { endingOf, processPresence, type ConnectStanding } from './desktop-shared';
import { endThroughItsHost, settleClosedTerminal } from './process-state.svelte';
import type { RestoreDeps } from './desktop-restore';

interface ConnectsOut { inFlight: number; closed: DesktopProcess | null; ended: boolean; bound: boolean }

/** Runs a step that draws, recording rather than propagating a render failure (see connectProcess). */
export function drawSafely(step: () => void): void {
  try {
    step();
  } catch (err) {
    recordDiagnostic('error', '[desktop] a reconnected process failed to draw:', err);
  }
}

export type RestoreConnects = ReturnType<typeof createRestoreConnects>;

export function createRestoreConnects({ ctx }: Pick<RestoreDeps, 'ctx'>) {

  /**
   * Ends `p` in the session manager a restore connected for it (desktop-shared `endingOf`): the
   * backend reads what that names from the layout record, and the daemon keeps whatever else lives
   * there (SessionManagerStopRule); this never judges who else uses the manager.
   */
  function releaseFor(sessionManagerId: string, desktopId: string,
    p: Pick<DesktopProcess, 'id' | 'type' | 'sessionKey' | 'daemonProcessId'>) {
    void sessionManagerStore.disconnect(sessionManagerId, endingOf(desktopId, p));
  }

  /** A tile the user closed while its session was being connected: its terminal ends too, or the user is told. */
  function releaseClosedTile(sessionManagerId: string, desktopId: string, p: DesktopProcess): void {
    void sessionManagerStore.disconnect(sessionManagerId, endingOf(desktopId, p)).then((terminal) => settleClosedTerminal(p, terminal));
  }

  /**
   * The desktop that holds a process once a connect started for it on `desktopId` settles. The user can move it meanwhile,
   * and its old desktop alone would read as "closed", which ends a terminal that is on screen elsewhere.
   */
  function holderOf(processId: string, desktopId: string): string {
    return ctx.ownerOf(processId)?.desktopId ?? desktopId;
  }

  /** Processes another client moved to a desktop that is no tab here, since their last connect started. */
  const movedAway = new Set<string>();

  /** `processPresence`, except that one moved to a desktop this window does not show runs on there: nobody closed it. */
  function presenceOf(desktopId: string, processId: string): ReturnType<typeof processPresence> {
    const presence = processPresence(ctx.getDesktops(), desktopId, processId);
    return presence === 'killed' && movedAway.has(processId) ? 'detached' : presence;
  }

  /** Where a process is once a connect started for it on `desktopId` settles; `elsewhere`: on a desktop only other windows show. */
  function standingOf(desktopId: string, processId: string): ConnectStanding {
    const holder = holderOf(processId, desktopId);
    const presence = presenceOf(holder, processId);
    return { desktopId: holder, presence, elsewhere: presence !== 'present' && movedAway.has(processId) };
  }

  /**
   * Processes whose session is being connected (two can overlap: a tab closed and opened again meanwhile). `closed`: the
   * terminal tile as it was when the user closed it before it had one, so a connect here ends its terminal, once (`ended`).
   * Kept here and not read off the desktops: the tab may go too. `bound`: it has the session one of the overlapping connects
   * got, and nobody has asked for another since.
   */
  const connectsOut = new Map<string, ConnectsOut>();

  /** Tiles whose host answered a check since the last one was asked for: another check that fails has nothing to add. */
  const checked = new Set<string>();

  /** A connect of `processId` starts: what an earlier one reported is over. */
  function connectStarted(processId: string) {
    restoreStatus.clearConnectFailure(processId);
    restoreStatus.clearVerifyFailureOf(processId);
    checked.delete(processId);
    movedAway.delete(processId);
    const connecting: ConnectsOut = connectsOut.get(processId) ?? { inFlight: 0, closed: null, ended: false, bound: false };
    connecting.inFlight++;
    connecting.bound = false;
    connectsOut.set(processId, connecting);
    return connecting;
  }

  function closedWhileConnecting(tile: DesktopProcess): boolean {
    const connecting = connectsOut.get(tile.id);
    if (connecting) connecting.closed = tile;
    return !!connecting;
  }

  /**
   * One connect of `processId` settled: it is still `open`, or a tile closed meanwhile and this one `ends` its terminal or
   * not. `overtaken`: this one failed, and the process has a session from another, or that one is still out.
   */
  function connectSettled(processId: string, connected: boolean): 'open' | 'overtaken' | 'ends' | 'closed' {
    const connecting = connectsOut.get(processId);
    if (!connecting) return 'open';
    connecting.inFlight--;
    if (connecting.inFlight === 0) connectsOut.delete(processId);
    // A failed one leaves it to a connect still out.
    if (!connecting.closed) return !connected && (connecting.bound || connecting.inFlight > 0) ? 'overtaken' : 'open';
    if (connecting.ended || (!connected && connecting.inFlight > 0)) return 'closed';
    connecting.ended = true;
    return 'ends';
  }

  /** A connect landed for a tile closed meanwhile (`connectSettled`). False when the tile is still open. */
  function closedAsItLanded(settled: ReturnType<typeof connectSettled>, sessionManagerId: string, desktopId: string, closed: DesktopProcess | null): boolean {
    if (settled === 'open' || !closed) return false;
    if (settled === 'ends') releaseClosedTile(sessionManagerId, desktopId, closed);
    // Its terminal is dealt with, but this connect can have made a session of its own after that.
    else releaseFor(sessionManagerId, desktopId, closed);
    return true;
  }

  /** A connect failed that has nothing to report on its process (`connectSettled`). False when it has. */
  function settledAsItFailed(settled: ReturnType<typeof connectSettled>, closed: DesktopProcess | null, err: Error): boolean {
    if (settled === 'open') return false;
    // Only this connect failed; its host may still be reached another way.
    if (settled === 'ends' && closed) endThroughItsHost(closed, `Its session could not be connected, so it could not be ended: ${err.message}`);
    return true;
  }

  return {
    releaseFor,
    holderOf,
    presenceOf,
    standingOf,
    connectStarted,
    isConnecting: (processId: string) => connectsOut.has(processId),
    closedWhileConnecting,
    connectSettled,
    closedAsItLanded,
    settledAsItFailed,
    hasMovedAway: (processId: string) => movedAway.has(processId),
    movedOffTabs: (processId: string) => {
      movedAway.add(processId);
      restoreStatus.clearVerifyFailureOf(processId);
    },
    hostAnswered: (processId: string) => checked.has(processId),
    noteHostAnswered: (processId: string) => { checked.add(processId); },
    reset() {
      connectsOut.clear();
      movedAway.clear();
      checked.clear();
    }
  };
}
