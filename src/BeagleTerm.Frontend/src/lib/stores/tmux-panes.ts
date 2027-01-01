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
 *   process:paneOpened    → a tile, laid into the desktop's pane layout by splitting the pane it
 *                           names (split-window -h/-v/-b/-p/-f, desktop-panes.ts); the leader keeps
 *                           the focus. Past MAX_PANES a further pane is a taskbar tab.
 *   process:paneRespawned → the tile is swapped in place for the new process (respawn-pane -k: the
 *                           agent replaced the placeholder `cat` with itself). Removing the old tile
 *                           does not kill anything; the daemon ends the old process itself.
 *   process:paneClosed    → the tile goes (kill-pane; the daemon already ended it).
 *   process:paneTitled    → the tile is renamed (select-pane -T: a teammate's name).
 *   process:paneLayout    → select-layout, select-pane -t/-L/-R/-U/-D, resize-pane, swap-pane, join-pane,
 *                           applied to the layout of the desktop showing the pane.
 *   process:windowOpened  → new-window / new-session / break-pane: a desktop the host made, named by the
 *                           window; a new pane's tile, or the broken-out tile, goes there. It becomes the
 *                           active tab only when the window has focus (and not for -d); otherwise its tab
 *                           is lit. One event, kept small: the general desktop-change broadcast replaces it.
 *
 * Only tiles on open tabs are touched. A pane whose window is on a detached desktop runs headless
 * until that desktop comes back — tmux's own contract for a pane nobody is looking at.
 */
import type { DesktopProcess } from '$lib/types/desktop';
import type { DesktopContext } from './desktop-shared';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import type { DesktopPanes } from './desktop-panes';
import { isPreset, leaves, MAX_PANES, presetLayout, rects, type Direction, type SplitOptions } from '$lib/utils/pane-layout';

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
  /** The daemon says it is a read-only terminal (process.createReadonly). */
  readonly?: boolean;
  /** The daemon that runs it, when its session manager cannot say (a terminal shown by its host). */
  daemonInstanceId?: string;
}

/** How split-window placed the pane: -h/-v, -b, -p/-l (as a share of the target), -f. */
export interface PaneSplitWire {
  dir?: 'h' | 'v';
  before?: boolean;
  percent?: number | null;
  full?: boolean;
}

export interface PaneOpenedPayload {
  pane?: TmuxPaneWire;
  sourceProcessId?: string;
  rootProcessId?: string | null;
  split?: PaneSplitWire;
}

/** A layout command from the fake tmux, about the pane `processId` (a daemon process). */
export interface PaneLayoutPayload {
  processId?: string;
  op?: 'select-layout' | 'focus' | 'select-dir' | 'resize' | 'resize-to' | 'zoom' | 'swap' | 'join';
  /** select-layout: the tmux layout name. */
  layout?: string;
  /** select-layout: every pane of the window, in tmux order, so tabs join the layout too. */
  panes?: string[];
  /** select-dir / resize: L R U D. */
  direction?: Direction;
  /** resize: cells to move by; resize-to: cells to size to. The pane's current size comes with it. */
  cells?: number;
  /** resize-to: a percentage of the window instead of cells. */
  percent?: number;
  axis?: 'x' | 'y';
  paneCols?: number;
  paneRows?: number;
  /** swap / join: the other pane. */
  otherProcessId?: string;
  split?: PaneSplitWire;
}

export interface WindowOpenedPayload {
  /** The desktop the host created for the window. */
  desktop?: { id?: string; name?: string };
  /** A new pane (new-window); absent for break-pane, which moves `movedProcessId` instead. */
  pane?: TmuxPaneWire;
  movedProcessId?: string;
  /** The pane whose terminal ran the command: its host owns the desktop. */
  sourceProcessId?: string;
  /** tmux -d: do not make it the current window. */
  detached?: boolean;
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
  /** Makes a program this page did not start known to it, with the session manager its requests go to. */
  adoptProcess(processId: string, sessionManagerId: string, command: string): void;
  /** Connects a session for a tile that has none and attaches it to its running process (restore-terminal-tiles.ts). */
  bringUp(desktopId: string, tile: DesktopProcess): void;
  panes: Pick<DesktopPanes, 'addPane' | 'movePane' | 'replaceProcess' | 'selectLayout' | 'swap' | 'zoom' | 'resize' | 'setShare'
    | 'neighborOf' | 'layoutOf' | 'setLayout'>;
  /** A tab for a desktop the host made (`id`), on that host; active only when `activate`. */
  createDesktop(name: string, host: string | undefined, opts: { id: string; activate: boolean }): string;
  /** Whether a desktop process is in the dock drawer (dock.svelte.ts) — out of the pane tree. */
  isDocked(desktopId: string, processId: string): boolean;
  /** Out of the drawer, its place in its desktop's list kept; its pane is the caller's (dockStore.undock). */
  undock(desktopId: string, processId: string): void;
  /** Into the drawer (a respawned pane keeps its predecessor's place there). */
  dock(desktopId: string, processId: string): void;
  /** Moves a desktop process to another desktop, its terminal kept running (break-pane, join-pane). */
  moveProcess(processId: string, toDesktopId: string): boolean;
  /** Whether the window has the OS focus — a new window takes the tab only then. */
  windowFocused(): boolean;
  /** Lights a tab the user is not looking at. */
  lightDesktop(desktopId: string, reason: string): void;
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

/** split-window's placement as layout options. tmux's default is -v: the new pane below. */
export function splitOptions(split: PaneSplitWire | undefined): SplitOptions {
  const percent = typeof split?.percent === 'number' && split.percent > 0 && split.percent < 100 ? split.percent : null;
  return {
    dir: split?.dir === 'h' ? 'h' : 'v',
    before: !!split?.before,
    full: !!split?.full,
    ...(percent ? { share: percent / 100 } : {})
  };
}

export type TmuxPanes = ReturnType<typeof createTmuxPanes>;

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

  function tileFor(pane: TmuxPaneWire, owner: DesktopProcess | undefined, sessionManagerId: string | undefined): DesktopProcess {
    return {
      id: newId(),
      type: 'pty',
      name: paneName(pane),
      // A pane title is set on purpose (select-pane -T, a team's teammate name); else it is the program.
      nameSource: pane.title?.trim() ? 'user' : 'auto',
      command: pane.command ?? '',
      args: pane.args ?? [],
      sessionManagerId,
      state: 'running',
      startedAt: new Date().toISOString(),
      // The running process, the daemon that owns it, and the session it lives in — the leader's
      // own — so a reload verifies THIS process on THAT session (inline-pty-dock.ts, same shape).
      daemonProcessId: pane.processId,
      daemonInstanceId: sessionManagerId ? deps.daemonInstanceOf(sessionManagerId) : pane.daemonInstanceId,
      sessionKey: owner ? (owner.sessionKey ?? owner.id) : undefined,
      ...(pane.cwd ? { startCwd: pane.cwd } : {}),
      ...(pane.readonly ? { readonly: true } : {}),
      // On the leader's host: a teammate of a WSL or SSH terminal is a WSL or SSH tile.
      ...(owner?.source ? { source: { ...owner.source } } : {})
    };
  }

  /**
   * Adds `tile` behind the current foreground and attaches its terminal to the running process. A tile with no session
   * manager attaches once it has connected one on its own host.
   */
  function showTile(desktopId: string, tile: DesktopProcess, pane: TmuxPaneWire) {
    const before = ctx.getDesktops().find((d) => d.id === desktopId)?.foregroundProcessId ?? null;
    ctx.addProcess(desktopId, tile);
    // addProcess put the tile in front. The agent that split is where the user is working: it keeps
    // the focus, and the teammate appears beside it (or as a tab).
    if (before) ctx.setForeground(desktopId, before);
    if (!tile.sessionManagerId) return deps.bringUp(desktopId, tile);
    deps.adoptProcess(pane.processId, tile.sessionManagerId, tile.command);
    deps.createDesktopPtyTerminal(tile.id, { command: tile.command, args: tile.args }, {
      sessionManagerId: tile.sessionManagerId,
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

    // A docked terminal is outside the pane tree (desktop-panes layoutOf prunes it), so a pane split
    // off it used to be laid in beside whatever else was a pane — or, with no layout, become a tab
    // no one could see. A split is a layout of the two, as the user's own Split of a docked process
    // does (desktop-placement tileProcess): it comes out of the drawer, the same act as a click on its
    // dock card, recorded on its desktop.
    if (place.owner && deps.isDocked(place.desktopId, place.owner.id)) deps.undock(place.desktopId, place.owner.id);

    const tile = tileFor(pane, place.owner, sessionManagerId);
    showTile(place.desktopId, tile, pane);
    // Laid in beside the pane it split; past the cap it stays a tab.
    deps.panes.addPane(place.desktopId, tile.id, place.owner?.id ?? null, splitOptions(payload.split));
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
    const sessionManagerId = pane.sessionManagerId ?? old.process.sessionManagerId;
    if (!sessionManagerId) return false;

    const tile = tileFor(pane, old.process, sessionManagerId);
    // The old tile's own record: its host, its session; the new process inherits them.
    tile.sessionKey = old.process.sessionKey ?? tile.sessionKey;
    if (!pane.title) tile.name = old.process.name;
    showTile(desktopId, tile, pane);
    // The new process takes the old one's place in the layout before the old one leaves it.
    deps.panes.replaceProcess(desktopId, old.process.id, tile.id);
    // A docked placeholder's replacement takes its place in the drawer too, not a tab of its own.
    if (deps.isDocked(desktopId, old.process.id)) deps.dock(desktopId, tile.id);
    // Never kills (removeProcess): the daemon ends the replaced process itself.
    ctx.removeProcess(desktopId, old.process.id);
    if (foreground === old.process.id) ctx.setForeground(desktopId, tile.id);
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

  /** The desktop process showing a daemon process on an open tab. */
  function shown(daemonProcessId: string | undefined): { desktopId: string; processId: string } | undefined {
    if (!daemonProcessId) return undefined;
    const found = deps.findDaemonProcessOwner(daemonProcessId);
    return found && !found.detached ? { desktopId: found.desktopId, processId: found.processId } : undefined;
  }

  /** process:paneLayout. */
  function layout(payload: PaneLayoutPayload): boolean {
    const at = shown(payload?.processId);
    if (!at) return false;
    const { desktopId, processId } = at;
    switch (payload.op) {
      case 'select-layout': {
        if (!payload.layout || !isPreset(payload.layout)) return false;
        const d = ctx.getDesktops().find((x) => x.id === desktopId);
        if (!d) return false;
        // Every pane of the window shown on this desktop joins the layout, the layout's current
        // order first — so a pane that became a tab earlier is laid out too (up to the cap).
        const current = leaves(deps.panes.layoutOf(d)?.root);
        const members = (payload.panes ?? [])
          .map((id) => shown(id))
          .filter((x): x is { desktopId: string; processId: string } => !!x && x.desktopId === desktopId)
          .map((x) => x.processId);
        const extra = [processId, ...members].filter((id, i, all) => !current.includes(id) && all.indexOf(id) === i);
        const order = [...current, ...extra].slice(0, MAX_PANES);
        const root = presetLayout(payload.layout, order);
        if (!root || order.length < 2) return false;
        deps.panes.setLayout(desktopId, { root, zoomed: null });
        return true;
      }
      case 'focus':
        ctx.setForeground(desktopId, processId);
        return true;
      case 'select-dir': {
        const d = ctx.getDesktops().find((x) => x.id === desktopId);
        const from = d?.foregroundProcessId ?? processId;
        const next = payload.direction ? deps.panes.neighborOf(desktopId, from, payload.direction) : null;
        if (!next || next === from) return false;
        ctx.setForeground(desktopId, next);
        return true;
      }
      case 'zoom':
        if (!deps.panes.zoom(desktopId, processId)) return false;
        ctx.setForeground(desktopId, processId);
        return true;
      case 'resize': {
        if (!payload.direction) return false;
        const r = paneRect(desktopId, processId);
        const horizontal = payload.direction === 'L' || payload.direction === 'R';
        const current = (horizontal ? payload.paneCols : payload.paneRows) || (horizontal ? 80 : 24);
        const amount = ((payload.cells ?? 1) / current) * (horizontal ? r.w : r.h);
        return deps.panes.resize(desktopId, processId, payload.direction, amount);
      }
      case 'resize-to': {
        if (payload.axis !== 'x' && payload.axis !== 'y') return false;
        const r = paneRect(desktopId, processId);
        const horizontal = payload.axis === 'x';
        let share: number;
        if (typeof payload.percent === 'number') share = payload.percent / 100;
        else {
          const current = (horizontal ? payload.paneCols : payload.paneRows) || (horizontal ? 80 : 24);
          share = ((payload.cells ?? current) / current) * (horizontal ? r.w : r.h);
        }
        return deps.panes.setShare(desktopId, processId, horizontal ? 'h' : 'v', share);
      }
      case 'swap': {
        const other = shown(payload.otherProcessId);
        if (!other || other.desktopId !== desktopId) return false;
        return deps.panes.swap(desktopId, processId, other.processId);
      }
      case 'join': {
        // join-pane -s <processId> -t <other>: the pane moves to the target's desktop, split beside it
        // — and within one desktop it leaves its old place (movePane), as a pane dragged onto
        // another does (process-drag.svelte.ts): the same layout operation either way.
        const target = shown(payload.otherProcessId);
        if (!target || target.processId === processId) return false;
        if (target.desktopId !== desktopId && !deps.moveProcess(processId, target.desktopId)) return false;
        return deps.panes.movePane(target.desktopId, processId, target.processId, splitOptions(payload.split));
      }
    }
    return false;
  }

  /** The pane's box on its desktop, or the whole area when it is shown alone. */
  function paneRect(desktopId: string, processId: string) {
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    const current = d ? deps.panes.layoutOf(d) : null;
    return rects(current).find((r) => r.id === processId) ?? { id: processId, x: 0, y: 0, w: 1, h: 1 };
  }

  /** process:windowOpened: a desktop the host made for a tmux window. */
  function windowOpened(payload: WindowOpenedPayload): boolean {
    const id = payload?.desktop?.id;
    if (!id) return false;
    const source = payload.sourceProcessId ? deps.findDaemonProcessOwner(payload.sourceProcessId) : undefined;
    if (source?.detached) return false; // asked from a desktop nobody is looking at: headless, as tmux
    const owner = source ? ctx.ownerOf(source.processId)?.process : undefined;
    const host = owner?.source && owner.source.kind !== 'local' ? owner.source.uri : undefined;
    const name = payload.desktop?.name?.trim() || 'window';
    const existed = ctx.getDesktops().some((d) => d.id === id);
    // The tab is taken only when the user is in this window; otherwise it is lit, never switched to.
    const activate = !payload.detached && deps.windowFocused();
    deps.createDesktop(name, host, { id, activate });
    if (!existed && !activate && !payload.detached) deps.lightDesktop(id, `New window ${name}`);

    if (payload.pane?.processId) {
      if (!tileOf(payload.pane.processId)) {
        const sessionManagerId = payload.pane.sessionManagerId ?? owner?.sessionManagerId;
        if (sessionManagerId) showTile(id, tileFor(payload.pane, owner, sessionManagerId), payload.pane);
      }
    } else if (payload.movedProcessId) {
      const moved = tileOf(payload.movedProcessId);
      if (moved && moved.desktopId !== id) deps.moveProcess(moved.process.id, id);
    }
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
      deps.on<PaneTitledPayload>('process:paneTitled', paint(titled)),
      deps.on<PaneLayoutPayload>('process:paneLayout', paint(layout)),
      deps.on<WindowOpenedPayload>('process:windowOpened', paint(windowOpened))
    ];
  }

  /**
   * Shows a running terminal no desktop shows (the dock's Unplaced section) as a pane on
   * `desktopId`, beside the pane in front, and brings it forward. `source` puts the tile on the
   * terminal's host; without a `sessionManagerId` the tile connects a session of its own there. True when the
   * page changed; a terminal already on a tab is focused there.
   */
  function adopt(desktopId: string, pane: TmuxPaneWire, source?: DesktopProcess['source']): boolean {
    if (!pane?.processId) return false;
    const existing = tileOf(pane.processId);
    if (existing) {
      ctx.setForeground(existing.desktopId, existing.process.id);
      return true;
    }
    const d = ctx.getDesktops().find((x) => x.id === desktopId);
    if (!d) return false;
    const beside = d.foregroundProcessId ?? null;
    const tile = tileFor(pane, undefined, pane.sessionManagerId);
    if (source) tile.source = { ...source };
    showTile(desktopId, tile, pane);
    // Side by side, as every other "beside" (tileProcess, Split right). tmux's own default, a stack, is for the splits
    // tmux asks for (`opened`): it put "A tile beside me" underneath.
    deps.panes.addPane(desktopId, tile.id, beside, { dir: 'h' });
    ctx.setForeground(desktopId, tile.id);
    return true;
  }

  return { opened, respawned, closed, titled, layout, windowOpened, adopt, subscribe };
}
