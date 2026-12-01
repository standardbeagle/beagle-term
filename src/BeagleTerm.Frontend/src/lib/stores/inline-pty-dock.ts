/**
 * Docking a terminal that runs INSIDE a block — `htop` typed at a PowerShell prompt.
 *
 * Docking is per desktop PROCESS (dock.svelte.ts), and the only place it was offered was the
 * process taskbar's context menu. A PTY started from the prompt is not a desktop process: it is
 * a block in the PowerShell process's transcript. So on a tab with one PowerShell process the
 * taskbar does not even render, and nothing on screen could dock the terminal the user was
 * looking at — "couldn't dock htop": the dock action never ran, so nothing reached the backend.
 *
 * Docking such a terminal promotes it to what docking is defined on: a desktop-level PTY tile on
 * the same desktop, bound to the SAME daemon process (nothing is respawned; the tile attaches to
 * the running one), recorded on the tile's own process record — so restore verifies it as a tile —
 * and then docked. The block leaves the transcript without ending its process, and its inline
 * attachment record goes, since the tile's record now holds the linkage. A terminal that already
 * IS a tile's is simply docked.
 */
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import type { DesktopContext } from './desktop-shared';
import { successorForegroundProcessId } from './desktop-shared';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import { turnIndex, ptyWorkKey } from './turn-index.svelte';

export interface InlinePtyDockDeps {
  ctx: DesktopContext;
  createDesktopPtyTerminal(
    processId: string,
    tile: TileCommandSource,
    opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string }
  ): string | null;
  dock(desktopId: string, processId: string): void;
  /** Retires the inline record — the layout row AND the page's reconnect re-verify entry. */
  retireInlineRecord(sessionId: string): void;
}

export type DockOutcome = { ok: true; processId: string } | { ok: false; reason: string };

export function createInlinePtyDock(deps: InlinePtyDockDeps) {
  const { ctx } = deps;

  /** Docks the terminal block `executionId` holds. */
  function dockTerminal(executionId: string): DockOutcome {
    const ownerId = ctx.getExecutionProcess(executionId);
    const owner = ownerId ? ctx.ownerOf(ownerId) : undefined;
    if (!ownerId || !owner) return { ok: false, reason: 'This terminal does not belong to a tab any more.' };
    const desktopId = owner.desktopId;

    // A tile's own terminal: the tile is the process, so the tile is docked.
    if (owner.process.type === 'pty') {
      deps.dock(desktopId, ownerId);
      moveForegroundOff(desktopId, ownerId);
      return { ok: true, processId: ownerId };
    }

    const daemonProcessId = ctx.getLiveInlinePtySession(executionId);
    if (!daemonProcessId) {
      return { ok: false, reason: 'This terminal has not started yet — dock it once it is running.' };
    }
    const block = ctx.getProcessState(ownerId)?.executions.find((e) => e.id === executionId);
    const pty = block?.outputs.find((o) => o.type === 'pty');
    const sessionManagerId = (pty && pty.type === 'pty' ? pty.sessionManagerId : undefined)
      ?? owner.process.sessionManagerId;
    if (!block || !pty || pty.type !== 'pty' || !sessionManagerId) {
      return { ok: false, reason: 'This terminal has no session to dock.' };
    }

    const tileId = crypto.randomUUID();
    const tile: DesktopProcess = {
      id: tileId,
      type: 'pty',
      name: pty.command || block.command || 'terminal',
      command: pty.command ?? '',
      args: pty.args ?? [],
      sessionManagerId,
      state: 'running',
      startedAt: new Date().toISOString(),
      // The running process, the daemon that owns it, and the session it lives in — the PowerShell
      // process's own, keyed on its id — so a reload verifies THIS process on THAT session.
      daemonProcessId,
      daemonInstanceId: sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId,
      sessionKey: owner.process.sessionKey ?? ownerId,
      // Where the program started (stamped from its spawn): what a restart of the tile spawns in,
      // and what its header shows. Without it a docked terminal lost by a daemon restart could not
      // be restarted at all (planTileRestart refuses a tile with no recorded directory).
      ...(pty.cwd ? { startCwd: pty.cwd } : {}),
      // The repository the daemon read at the spawn: what the dock card leads with.
      ...(pty.cwd && pty.repo ? { startRepo: pty.repo } : {}),
      // On the host the prompt ran on: a WSL or SSH terminal stays a WSL or SSH tile.
      ...(owner.process.source ? { source: { ...owner.process.source } } : {})
    };

    // The tile first, then the block goes — in this order so a failure loses nothing. Nothing may
    // flush between `addProcess` and the retire below: for that moment the block and the tile's
    // terminal both name one daemon process, and a mounted tile block sends `process:attach` and
    // takes the stream, so a flush in between would attach twice. `addProcess` and the terminal's
    // creation only mutate state and send layout commands; `dock` (which flushes) comes last.
    const foregroundBefore = ctx.getDesktops().find((d) => d.id === desktopId)?.foregroundProcessId ?? null;
    ctx.addProcess(desktopId, tile);
    const tileBlock = deps.createDesktopPtyTerminal(tileId, { command: tile.command, args: tile.args }, {
      sessionManagerId,
      attachSessionId: daemonProcessId,
      ...(pty.cwd ? { cwd: pty.cwd } : {})
    });
    if (!tileBlock) {
      // Nothing is retired: the terminal stays in its block, and its turn still points there.
      ctx.removeProcess(desktopId, tileId);
      if (foregroundBefore) ctx.setForeground(desktopId, foregroundBefore);
      return { ok: false, reason: 'The terminal could not be moved to a tile.' };
    }
    // The same work, now the tile's: same work key and start, no block pointing at it, so the
    // retire below leaves the turn alone.
    turnIndex.adopt(ptyWorkKey(daemonProcessId), { processId: tileId });

    // Out of the transcript without ending the process: the binding is taken, not killed, and
    // the block's own unmount is a detach.
    ctx.takeLiveInlinePtySession(executionId);
    ctx.updateProcessState(ownerId, (s) => {
      s.executions = s.executions.filter((e) => e.id !== executionId);
      s.activeExecutionIds = s.activeExecutionIds.filter((id) => id !== executionId);
    });
    ctx.retireExecution(executionId);
    // The tile's process record holds the linkage now; a second, inline record would be
    // restored as a second terminal on the same process. The page's own copy goes too: left in
    // the reconnect set, the tab's next re-verify found no block of its own, made a new one, and
    // that block's attach took the stream from the tile — frozen, while its dock card updated.
    deps.retireInlineRecord(daemonProcessId);

    // addProcess put the new tile in front; docking is "not taking room", so the prompt the
    // user typed into stays where it was. Put it back BEFORE docking: `dock` flushes (dock.svelte
    // `setDocked`), and a flush with the tile in front paints the owner's transcript out and back
    // in — every block in it remounts. A completed inline terminal then came back empty, and one
    // whose process had exited but not yet been reported (the daemon drains a ConPTY for ~2s
    // before `process.exited`) re-attached to a dead process: "Cannot attach process in state
    // 'Exited'" where its output had been.
    ctx.setForeground(desktopId, ownerId);
    deps.dock(desktopId, tileId);
    return { ok: true, processId: tileId };
  }

  /** A docked process must not stay the one the desktop shows. */
  function moveForegroundOff(desktopId: string, processId: string) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop || desktop.foregroundProcessId !== processId) return;
    // A LIVE successor: an exited tile beside it would take the front and leave nothing to type into.
    const next = successorForegroundProcessId(desktop.processes, processId);
    if (next !== processId) ctx.setForeground(desktopId, next);
  }

  return { dockTerminal };
}
