/**
 * The window side of the fake tmux (daemon: ProcessRpcHandler.Panes.cs, FakeTmuxEnvironment.cs).
 *
 * Every terminal looks like a tmux pane to the programs in it, so an agent built for tmux — Claude
 * Code's agent teams — runs `tmux split-window` and the daemon starts a terminal for the teammate.
 * The daemon then tells the window holding the leader's terminal, and this module shows the new
 * terminal where the user can see it: a PTY tile on the SAME desktop as the terminal that opened it,
 * bound to the daemon process that is already running (nothing is spawned from here — the tile
 * attaches, exactly as a docked inline terminal does in inline-pty-dock.ts).
 *
 *   process:paneOpened    → a tile beside the leader; the leader keeps the focus. The split is
 *                           two-way, so only the first teammate takes the split; later ones are tabs.
 *   process:paneRespawned → the tile is swapped in place for the new process (respawn-pane -k: the
 *                           agent replaced the placeholder `cat` with itself). Removing the old tile
 *                           does not kill anything; the daemon ends the old process itself.
 *   process:paneClosed    → the tile goes (kill-pane; the daemon already ended it).
 *   process:paneTitled    → the tile is renamed (select-pane -T: a teammate's name).
 *
 * Only tiles on open tabs are touched. A pane whose window is on a detached desktop runs headless
 * until that desktop comes back — tmux's own contract for a pane nobody is looking at.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import type { DesktopContext } from './desktop-shared';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';

/** A pane as the daemon describes it (PaneWire). */
export interface TmuxPaneWire {
  processId: string;
  paneId?: string;
  windowId?: string;
  sessionManagerId?: string;
  command?: string;
  args?: string[];
  cwd?: string | null;
  title?: string | null;
}

export interface PaneOpenedPayload {
  pane?: TmuxPaneWire;
  sourceProcessId?: string;
  rootProcessId?: string | null;
}

export interface PaneRespawnedPayload {
  pane?: TmuxPaneWire;
  replacesProcessId?: string;
}

export interface PaneClosedPayload {
  processId?: string;
  paneId?: string;
}

export interface PaneTitledPayload {
  processId?: string;
  title?: string;
}

type Unsubscribe = () => void;

export interface TmuxPanesDeps {
  ctx: Pick<DesktopContext, 'getDesktops' | 'getActiveDesktopId' | 'ownerOf' | 'addProcess' | 'removeProcess' | 'setForeground'>;
  /** The desktop process showing a daemon process: its tile, or the process whose block runs it. */
  findDaemonProcessOwner(daemonProcessId: string): { desktopId: string; processId: string; detached: boolean } | undefined;
  createDesktopPtyTerminal(
    processId: string,
    tile: TileCommandSource,
    opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string }
  ): string | null;
  /** The process shown beside the foreground one, or null when the desktop is not split. */
  splitPartner(desktopId: string): string | null;
  splitWith(desktopId: string, processId: string): void;
  renameProcess(desktopId: string, processId: string, name: string): void;
  /** The daemon instance that owns a session manager's processes, for restore. */
  daemonInstanceOf(sessionManagerId: string): string | undefined;
  on<T>(type: string, handler: (payload: T) => void): Unsubscribe;
  /** Paint now: these handlers run from WebSocket callbacks (`.claude/rules/flush-sync`). */
  flush(): void;
  newId?: () => string;
}

/** The name a tile takes: the pane's title, else its program's file name. */
export function paneName(pane: Pick<TmuxPaneWire, 'title' | 'command'>): string {
  const title = pane.title?.trim();
  if (title) return title;
  const base = (pane.command ?? '').split(/[\\/]/).filter(Boolean).pop() ?? '';
  return base.replace(/\.exe$/i, '') || 'terminal';
}

export function createTmuxPanes(deps: TmuxPanesDeps) {
  const { ctx } = deps;
  const newId = deps.newId ?? (() => crypto.randomUUID());

  /** The tile on an open tab bound to a daemon process — never a prompt whose block runs it. */
  function tileOf(daemonProcessId: string): { desktopId: string; process: DesktopProcess } | undefined {
    for (const d of ctx.getDesktops()) {
      const process = d.processes.find((p) => p.type === 'pty' && p.daemonProcessId === daemonProcessId);
      if (process) return { desktopId: d.id, process };
    }
    return undefined;
  }

  /**
   * Where a new pane goes: the desktop holding the terminal that split, else the window's leader,
   * else the active tab. A source or leader on a DETACHED desktop is an answer too — the pane stays
   * headless rather than appearing on whatever tab happens to be open.
   */
  function placeFor(payload: PaneOpenedPayload): { desktopId: string; owner?: DesktopProcess } | 'headless' | undefined {
    for (const id of [payload.sourceProcessId, payload.rootProcessId]) {
      if (!id) continue;
      const found = deps.findDaemonProcessOwner(id);
      if (!found) continue;
      if (found.detached) return 'headless';
      return { desktopId: found.desktopId, owner: ctx.ownerOf(found.processId)?.process };
    }
    const active = ctx.getActiveDesktopId();
    return active ? { desktopId: active } : undefined;
  }

  function tileFor(pane: TmuxPaneWire, owner: DesktopProcess | undefined, sessionManagerId: string): DesktopProcess {
    return {
      id: newId(),
      type: 'pty',
      name: paneName(pane),
      command: pane.command ?? '',
      args: pane.args ?? [],
      sessionManagerId,
      state: 'running',
      startedAt: new Date().toISOString(),
      // The running process, the daemon that owns it, and the session it lives in — the leader's
      // own — so a reload verifies THIS process on THAT session (inline-pty-dock.ts, same shape).
      daemonProcessId: pane.processId,
      daemonInstanceId: deps.daemonInstanceOf(sessionManagerId),
      sessionKey: owner ? (owner.sessionKey ?? owner.id) : undefined,
      ...(pane.cwd ? { startCwd: pane.cwd } : {}),
      // On the leader's host: a teammate of a WSL or SSH terminal is a WSL or SSH tile.
      ...(owner?.source ? { source: { ...owner.source } } : {})
    };
  }

  /** Adds `tile` behind the current foreground and attaches its terminal to the running process. */
  function showTile(desktopId: string, tile: DesktopProcess, pane: TmuxPaneWire) {
    const before = ctx.getDesktops().find((d) => d.id === desktopId)?.foregroundProcessId ?? null;
    ctx.addProcess(desktopId, tile);
    // addProcess put the tile in front. The agent that split is where the user is working: it keeps
    // the focus, and the teammate appears beside it (or as a tab).
    if (before) ctx.setForeground(desktopId, before);
    deps.createDesktopPtyTerminal(tile.id, { command: tile.command, args: tile.args }, {
      sessionManagerId: tile.sessionManagerId!,
      attachSessionId: pane.processId,
      ...(pane.cwd ? { cwd: pane.cwd } : {})
    });
  }

  /** process:paneOpened. True when the page changed. */
  function opened(payload: PaneOpenedPayload): boolean {
    const pane = payload?.pane;
    if (!pane?.processId || tileOf(pane.processId)) return false;
    const place = placeFor(payload);
    if (!place || place === 'headless') return false;
    if (!ctx.getDesktops().some((d) => d.id === place.desktopId)) return false;
    const sessionManagerId = pane.sessionManagerId ?? place.owner?.sessionManagerId;
    if (!sessionManagerId) return false;

    const tile = tileFor(pane, place.owner, sessionManagerId);
    showTile(place.desktopId, tile, pane);
    if (!deps.splitPartner(place.desktopId)) deps.splitWith(place.desktopId, tile.id);
    return true;
  }

  /** process:paneRespawned: the same pane, a new process. */
  function respawned(payload: PaneRespawnedPayload): boolean {
    const pane = payload?.pane;
    if (!pane?.processId) return false;
    const old = payload.replacesProcessId ? tileOf(payload.replacesProcessId) : undefined;
    if (!old) return opened({ pane, sourceProcessId: payload.replacesProcessId });
    if (tileOf(pane.processId)) return false;

    const { desktopId } = old;
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    const foreground = d?.foregroundProcessId ?? null;
    const wasPartner = deps.splitPartner(desktopId) === old.process.id;
    const sessionManagerId = pane.sessionManagerId ?? old.process.sessionManagerId;
    if (!sessionManagerId) return false;

    const tile = tileFor(pane, old.process, sessionManagerId);
    // The old tile's own record: its host, its session; the new process inherits them.
    tile.sessionKey = old.process.sessionKey ?? tile.sessionKey;
    if (!pane.title) tile.name = old.process.name;
    showTile(desktopId, tile, pane);
    // Never kills (removeProcess): the daemon ends the replaced process itself.
    ctx.removeProcess(desktopId, old.process.id);
    if (foreground === old.process.id) ctx.setForeground(desktopId, tile.id);
    if (wasPartner) deps.splitWith(desktopId, tile.id);
    return true;
  }

  /** process:paneClosed: the daemon ended the pane's process; its tile goes. */
  function closed(payload: PaneClosedPayload): boolean {
    const tile = payload?.processId ? tileOf(payload.processId) : undefined;
    if (!tile) return false;
    ctx.removeProcess(tile.desktopId, tile.process.id);
    return true;
  }

  /** process:paneTitled: the tile takes the pane's title. */
  function titled(payload: PaneTitledPayload): boolean {
    const title = payload?.title?.trim();
    const tile = payload?.processId ? tileOf(payload.processId) : undefined;
    if (!tile || !title || tile.process.name === title) return false;
    deps.renameProcess(tile.desktopId, tile.process.id, title);
    return true;
  }

  function subscribe(): Unsubscribe[] {
    const paint = <T>(handle: (payload: T) => boolean) => (payload: T) => {
      if (handle(payload)) deps.flush();
    };
    return [
      deps.on<PaneOpenedPayload>('process:paneOpened', paint(opened)),
      deps.on<PaneRespawnedPayload>('process:paneRespawned', paint(respawned)),
      deps.on<PaneClosedPayload>('process:paneClosed', paint(closed)),
      deps.on<PaneTitledPayload>('process:paneTitled', paint(titled))
    ];
  }

  return { opened, respawned, closed, titled, subscribe };
}
