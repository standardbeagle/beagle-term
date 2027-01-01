/**
 * The placement acts one desktop process offers from its own header — split, move to another
 * desktop, dock — as data over the desktop and dock stores (PaneControls.svelte draws them).
 *
 * A process is placed by the layout, whatever it shows: a terminal tile, an agent chat, a browser
 * panel. These are the same acts the rail's menu, the keyboard and `bctl desktop` perform, so a
 * panel's header buttons never grow their own notion of where a panel is (single-source-of-truth).
 * Pure over its deps; `paneActions` wires the real stores.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import type { ConnectionKind } from '$lib/types/session-models';
import type { SplitOptions } from '$lib/utils/pane-layout';

/** A pane header's Split right / Split down: the new half beside the pane, or below it. */
export type PaneSplitSide = 'right' | 'down';

/** What a split can start in the new half instead of a shell: an agent's command-line program, in a terminal. */
export type SplitProgram = 'claude' | 'codex';

/** The layout's split for a side (tmux split-window -h / -v). */
export function splitOptionsFor(side: PaneSplitSide): SplitOptions {
  return { dir: side === 'right' ? 'h' : 'v' };
}

/** Where a terminal opened by splitting a pane runs: the pane's host, in the pane's directory. */
export interface NewTerminalPlace {
  source?: { kind: ConnectionKind; uri: string };
  cwd?: string;
  /**
   * The pane's own terminal, by its daemon id, when the pane is one: the daemon opens the new terminal where that
   * terminal is NOW (`process:spawn {cwdOf}`). Only the daemon can see that — a shell that has `cd`'d, or a live
   * upgrade since — and `cwd` is then only its fallback.
   */
  cwdOf?: string;
}

/**
 * The host and directory of the pane being split, so the new terminal opens where the user was
 * working (a WSL pane splits into a WSL shell, not a local one) — the rule a chat's "Terminal here"
 * follows. A remote session manager names the host; the session's live directory wins, then the
 * directory a terminal tile was started in. A pane with no session (a browser page) opens locally.
 */
export function newTerminalPlaceFor(
  process: Pick<DesktopProcess, 'sessionManagerId' | 'startCwd'> & Partial<Pick<DesktopProcess, 'type' | 'daemonProcessId'>> | undefined,
  sessionManager: { connectionKind: ConnectionKind; connectionUri: string | null } | undefined,
  cwdOf: (sessionManagerId: string) => string | undefined
): NewTerminalPlace {
  if (!process) return {};
  const source = sessionManager && sessionManager.connectionKind !== 'local' && sessionManager.connectionUri
    ? { kind: sessionManager.connectionKind, uri: sessionManager.connectionUri }
    : undefined;
  const cwd = (process.sessionManagerId ? cwdOf(process.sessionManagerId) : undefined) ?? process.startCwd;
  // A terminal tile names itself: the daemon reads where it is now (WorkCwd.ForSpawn), and `cwd` is the fallback.
  const beside = process.type === 'pty' && process.daemonProcessId ? process.daemonProcessId : undefined;
  return { ...(source ? { source } : {}), ...(cwd ? { cwd } : {}), ...(beside ? { cwdOf: beside } : {}) };
}

export interface PaneActionDeps {
  desktops(): readonly Desktop[];
  /** The panes drawn on a desktop now (desktop-panes `visiblePanes`). */
  visiblePanes(desktopId: string): string[];
  isDocked(desktopId: string, processId: string): boolean;
  tile(desktopId: string, processId: string): void;
  closeSplit(desktopId: string): void;
  foreground(desktopId: string, processId: string): void;
  dock(desktopId: string, processId: string): void;
  undock(desktopId: string, processId: string): void;
  move(processId: string, toDesktopId: string): boolean;
  /**
   * Puts a terminal tile back into the desktop's main panel (inline-pty-dock `mergeTile`). True when
   * it did; false for anything that is not a terminal the main panel can hold.
   */
  merge?(desktopId: string, processId: string): boolean;
  /**
   * Opens a new terminal as a pane made by splitting `processId`'s (desktop-panes `addPane`, the
   * layout tmux split-window and `bctl desktop split` change) and focuses it. It runs `program`, or the host's
   * default shell when there is none.
   */
  openTerminalSplit?(desktopId: string, processId: string, split: SplitOptions, program?: SplitProgram): void;
  /** The pane the desktop's layout is zoomed to, or null (desktop-panes, tmux resize-pane -Z). */
  zoomedPane?(desktopId: string): string | null;
  /** Zooms the layout to `processId`, or back to every pane. */
  zoom?(desktopId: string, processId: string): void;
}

/** What a process's header shows: its placement now, and where it could move. */
export interface PaneState {
  /** It is one of the panes drawn beside another. */
  split: boolean;
  docked: boolean;
  /** The layout is zoomed to this pane. */
  zoomed: boolean;
  /** The other open desktops, in tab order. */
  targets: { id: string; name: string }[];
}

export function createPaneActions(deps: PaneActionDeps) {
  function state(desktopId: string, processId: string): PaneState {
    const panes = deps.visiblePanes(desktopId);
    return {
      split: panes.length >= 2 && panes.includes(processId),
      docked: deps.isDocked(desktopId, processId),
      zoomed: deps.zoomedPane?.(desktopId) === processId,
      targets: deps.desktops().filter((d) => d.id !== desktopId).map((d) => ({ id: d.id, name: d.name }))
    };
  }

  /** Split beside what is in front; or, already split, back to a tab of its own, in front. */
  function toggleSplit(desktopId: string, processId: string): void {
    if (state(desktopId, processId).split) {
      deps.closeSplit(desktopId);
      deps.foreground(desktopId, processId);
    } else {
      deps.tile(desktopId, processId);
    }
  }

  /**
   * Into the dock drawer; or, docked, back out: a terminal into the main panel it came from, anything
   * else (or a terminal nothing there can hold) in front, its place in the list kept (a dock card's click).
   */
  function toggleDock(desktopId: string, processId: string): void {
    if (deps.isDocked(desktopId, processId)) {
      if (deps.merge?.(desktopId, processId)) return;
      deps.undock(desktopId, processId);
      deps.foreground(desktopId, processId);
    } else {
      deps.dock(desktopId, processId);
    }
  }

  /** To another open desktop, still running (tmux join-pane's path). False when it could not. */
  function moveTo(processId: string, toDesktopId: string): boolean {
    return deps.move(processId, toDesktopId);
  }

  /**
   * Split right / Split down from a pane's header: the pane is halved and a new terminal takes the
   * new half, running `program` when one is chosen. A modal or docked process is shown first by its own control (PaneControls leaves the
   * modal; a docked one is not drawn, so it has no header to split from).
   */
  function splitNew(desktopId: string, processId: string, side: PaneSplitSide, program?: SplitProgram): void {
    deps.openTerminalSplit?.(desktopId, processId, splitOptionsFor(side), program);
  }

  /** The header's Zoom: this pane alone, the layout kept; again, every pane. */
  function toggleZoom(desktopId: string, processId: string): void {
    deps.zoom?.(desktopId, processId);
  }

  return { state, toggleSplit, toggleDock, moveTo, splitNew, toggleZoom };
}

export type PaneActions = ReturnType<typeof createPaneActions>;
