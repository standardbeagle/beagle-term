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
 *
 * Move to another desktop is the same promotion followed by the layout's own move
 * (`moveProcess`, what a tile's PaneControls run).
 *
 * And the way back: a terminal tile goes back INTO the main panel — the transcript of the shell it
 * was started from — as an inline block bound to the same daemon process (`mergeTile`). Undocking a
 * terminal does this whenever it can, so a docked terminal comes back where it was, not as a tab or
 * a pane of its own. It can when the desktop has a shell on the terminal's own session manager: an
 * inline terminal is verified on restore against its owner's session (`sm:list-processes`), and a
 * daemon process belongs to exactly one session manager, so a block under any other shell would be
 * a terminal restore cannot find. A tile with no such shell stays a tile.
 */
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import type { DesktopContext } from './desktop-shared';
import { successorForegroundProcessId } from './desktop-shared';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import { turnIndex, ptyWorkKey } from './turn-index.svelte';
import { centerFocus } from './center-focus.svelte';

export interface InlinePtyDockDeps {
  ctx: DesktopContext;
  createDesktopPtyTerminal(
    processId: string,
    tile: TileCommandSource,
    opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string }
  ): string | null;
  dock(desktopId: string, processId: string): void;
  /** On the dock now (dock.svelte `isDocked`). */
  isDocked(desktopId: string, processId: string): boolean;
  /** An inline terminal block in `ownerProcessId`'s transcript (execution-actions createPtyExecutionForProcess). */
  createPtyExecution(
    ownerProcessId: string,
    command: string,
    opts: { command?: string; args: string[]; attachSessionId: string; sessionManagerId: string; cwd?: string }
  ): string | null;
  /** Brings a process to the front (process-state foregroundProcess). */
  foreground(desktopId: string, processId: string): void;
  /** `fg` for a Ctrl+Z-suspended terminal; a no-op for one that is not (process-suspension). */
  resume?(daemonProcessId: string, sessionManagerId: string): void;
  /** Moves a process to another open desktop, still running (desktopStore.moveProcess). */
  move(processId: string, toDesktopId: string): boolean;
  /** Retires the inline record — the layout row AND the page's reconnect re-verify entry. */
  retireInlineRecord(sessionId: string): void;
}

export type DockOutcome = { ok: true; processId: string } | { ok: false; reason: string };

/** The shell a tile went back into, and the daemon process its new block attaches to. */
export type MergeOutcome = { ok: true; processId: string; daemonProcessId: string } | { ok: false; reason: string };

/** A terminal promoted to (or already) a tile: the tile and the desktop it is on. */
type Promoted = { ok: true; processId: string; desktopId: string; promoted: boolean } | { ok: false; reason: string };

export function createInlinePtyDock(deps: InlinePtyDockDeps) {
  const { ctx } = deps;

  /** Docks the terminal block `executionId` holds. */
  function dockTerminal(executionId: string): DockOutcome {
    const tile = promote(executionId, 'dock');
    if (!tile.ok) return tile;
    deps.dock(tile.desktopId, tile.processId);
    // A tile's own terminal: the tile is the process, so the tile was docked and leaves the front.
    if (!tile.promoted) moveForegroundOff(tile.desktopId, tile.processId);
    return { ok: true, processId: tile.processId };
  }

  /** Moves the terminal block `executionId` holds to another open desktop, as a tile of its own. */
  function moveTerminal(executionId: string, toDesktopId: string): DockOutcome {
    const ownerId = ctx.getExecutionProcess(executionId);
    const owner = ownerId ? ctx.ownerOf(ownerId) : undefined;
    // Checked before promoting: a move that cannot happen must not leave the terminal broken out.
    if (owner && (owner.desktopId === toDesktopId || !ctx.getDesktops().some((d) => d.id === toDesktopId))) {
      return { ok: false, reason: 'That desktop is not open.' };
    }
    const tile = promote(executionId, 'move');
    if (!tile.ok) return tile;
    if (!deps.move(tile.processId, toDesktopId)) {
      return { ok: false, reason: 'The terminal could not be moved to that desktop.' };
    }
    return { ok: true, processId: tile.processId };
  }

  /**
   * The tile a running terminal block becomes when it is carried by its grip: promoted beside the
   * prompt, for the drop to place. The prompt keeps the front.
   */
  function liftTerminal(executionId: string): DockOutcome {
    const tile = promote(executionId, 'move');
    return tile.ok ? { ok: true, processId: tile.processId } : tile;
  }

  /**
   * The shell whose transcript a terminal tile can go back into — the main panel — or null when
   * none can hold it (see the header): a live, not read-only terminal tile, on a desktop with a
   * shell on the tile's session manager. The one in front first, then the one it was started from.
   *
   * A DOCKED shell is not one: showing the terminal in its transcript would take the shell off the
   * dock too, and undocking one process must never undock another. The terminal comes out as a tile.
   */
  function mainPanelFor(desktopId: string, tileId: string): string | null {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    const tile = desktop?.processes.find((p) => p.id === tileId);
    if (!desktop || !tile || tile.type !== 'pty' || tile.readonly || tile.state === 'exited') return null;
    if (!tile.sessionManagerId || !tileTerminal(tileId, tile.daemonProcessId)) return null;
    const shells = desktop.processes.filter((p) => p.type === 'powershell'
      && p.sessionManagerId === tile.sessionManagerId && !deps.isDocked(desktopId, p.id));
    return (shells.find((p) => p.id === desktop.foregroundProcessId)
      ?? shells.find((p) => (p.sessionKey ?? p.id) === tile.sessionKey)
      ?? shells[0])?.id ?? null;
  }

  /** The tile's terminal: its block and the daemon process it runs. */
  function tileTerminal(tileId: string, recorded: string | undefined) {
    const blocks = ctx.getProcessState(tileId)?.executions ?? [];
    for (let i = blocks.length - 1; i >= 0; i--) {
      const e = blocks[i];
      if (e.endTime || e.lostSessionId) continue;
      const pty = e.outputs.find((o) => o.type === 'pty');
      if (!pty || pty.type !== 'pty') continue;
      const daemonProcessId = ctx.getLiveInlinePtySession(e.id) ?? pty.attachSessionId ?? recorded;
      if (daemonProcessId) return { execution: e, pty, daemonProcessId };
    }
    return null;
  }

  /**
   * Puts terminal tile `tileId` back into the main panel: an inline block in the shell's transcript,
   * attached to the same daemon process (nothing is respawned or ended), the tile gone, the shell in
   * front. The block records its own inline attachment when it attaches, as every inline terminal
   * does, so a reload restores it where it now is.
   */
  function mergeTile(desktopId: string, tileId: string): MergeOutcome {
    const shellId = mainPanelFor(desktopId, tileId);
    const tile = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === tileId);
    const terminal = tile ? tileTerminal(tileId, tile.daemonProcessId) : null;
    if (!shellId || !tile || !terminal || !tile.sessionManagerId) {
      return { ok: false, reason: 'This terminal cannot go into the main panel: no shell on this desktop runs in its session.' };
    }
    const { pty, daemonProcessId } = terminal;
    const args = pty.args ?? tile.args ?? [];
    const command = pty.command || tile.command;
    // The block first, then the tile goes, in one turn: nothing flushes between them, so the
    // block's attach is the only one (a tile's unmount sends nothing, and its binding is taken
    // here so retiring it forgets rather than ends).
    const executionId = deps.createPtyExecution(shellId, [command, ...args].join(' ').trim() || tile.name, {
      command,
      args,
      attachSessionId: daemonProcessId,
      sessionManagerId: tile.sessionManagerId,
      ...(pty.cwd ?? tile.startCwd ? { cwd: pty.cwd ?? tile.startCwd } : {})
    });
    if (!executionId) return { ok: false, reason: 'The terminal could not be moved into the main panel.' };
    turnIndex.adopt(ptyWorkKey(daemonProcessId), { processId: shellId });
    for (const e of ctx.getProcessState(tileId)?.executions ?? []) ctx.takeLiveInlinePtySession(e.id);
    ctx.removeProcess(desktopId, tileId);
    deps.foreground(desktopId, shellId);
    // Back on screen is `fg`, as bringing the tile to the front was: a program left stopped in the
    // main panel would be a terminal that ignores every key.
    deps.resume?.(daemonProcessId, tile.sessionManagerId);
    return { ok: true, processId: shellId, daemonProcessId };
  }

  /**
   * The tile the terminal block `executionId` is — or becomes. A block in a prompt's transcript is
   * promoted to a desktop-level tile bound to the same daemon process, left beside the prompt (the
   * prompt stays in front); the caller then places the tile.
   */
  function promote(executionId: string, verb: string): Promoted {
    const ownerId = ctx.getExecutionProcess(executionId);
    const owner = ownerId ? ctx.ownerOf(ownerId) : undefined;
    if (!ownerId || !owner) return { ok: false, reason: 'This terminal does not belong to a tab any more.' };
    const desktopId = owner.desktopId;

    if (owner.process.type === 'pty') return { ok: true, processId: ownerId, desktopId, promoted: false };

    const daemonProcessId = ctx.getLiveInlinePtySession(executionId);
    if (!daemonProcessId) {
      return { ok: false, reason: `This terminal has not started yet — ${verb} it once it is running.` };
    }
    const block = ctx.getProcessState(ownerId)?.executions.find((e) => e.id === executionId);
    const pty = block?.outputs.find((o) => o.type === 'pty');
    const sessionManagerId = (pty && pty.type === 'pty' ? pty.sessionManagerId : undefined)
      ?? owner.process.sessionManagerId;
    if (!block || !pty || pty.type !== 'pty' || !sessionManagerId) {
      return { ok: false, reason: `This terminal has no session to ${verb}.` };
    }

    const tileId = crypto.randomUUID();
    const tile: DesktopProcess = {
      id: tileId,
      type: 'pty',
      name: pty.command || block.command || 'terminal',
      // The line it was launched under, never a choice: its project leads wherever it is listed.
      nameSource: 'auto',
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

    // A line typed into the prompt from here on is the prompt's, also when this terminal comes back.
    centerFocus.noteTakenOut(executionId);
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

    // addProcess put the new tile in front; the prompt the user typed into stays where it was
    // (docking is "not taking room", a split lays the tile out BESIDE the prompt, a move takes it
    // elsewhere). Put it back BEFORE the caller places the tile: `dock` flushes (dock.svelte
    // `setDocked`), and a flush with the tile in front paints the owner's transcript out and back
    // in — every block in it remounts. A completed inline terminal then came back empty, and one
    // whose process had exited but not yet been reported (the daemon drains a ConPTY for ~2s
    // before `process.exited`) re-attached to a dead process: "Cannot attach process in state
    // 'Exited'" where its output had been.
    ctx.setForeground(desktopId, ownerId);
    return { ok: true, processId: tileId, desktopId, promoted: true };
  }

  /** A docked process must not stay the one the desktop shows. */
  function moveForegroundOff(desktopId: string, processId: string) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop || desktop.foregroundProcessId !== processId) return;
    // A LIVE successor: an exited tile beside it would take the front and leave nothing to type into.
    const next = successorForegroundProcessId(desktop.processes, processId, (id) => deps.isDocked(desktopId, id));
    if (next !== processId) ctx.setForeground(desktopId, next);
  }

  return { dockTerminal, moveTerminal, liftTerminal, mergeTile, canMerge: (desktopId: string, tileId: string) => mainPanelFor(desktopId, tileId) !== null };
}
