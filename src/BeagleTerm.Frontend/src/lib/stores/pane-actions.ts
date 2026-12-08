/**
 * The placement acts one desktop process offers from its own header — split, move to another
 * desktop, dock — as data over the desktop and dock stores (PaneControls.svelte draws them).
 *
 * A process is placed by the layout, whatever it shows: a terminal tile, an agent chat, a browser
 * panel. These are the same acts the rail's menu, the keyboard and `beaglectl desktop` perform, so a
 * panel's header buttons never grow their own notion of where a panel is (single-source-of-truth).
 * Pure over its deps; `paneActions` wires the real stores.
 */
import type { Desktop } from '$lib/types/desktop';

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
}

/** What a process's header shows: its placement now, and where it could move. */
export interface PaneState {
  /** It is one of the panes drawn beside another. */
  split: boolean;
  docked: boolean;
  /** The other open desktops, in tab order. */
  targets: { id: string; name: string }[];
}

export function createPaneActions(deps: PaneActionDeps) {
  function state(desktopId: string, processId: string): PaneState {
    const panes = deps.visiblePanes(desktopId);
    return {
      split: panes.length >= 2 && panes.includes(processId),
      docked: deps.isDocked(desktopId, processId),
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
   * else (or a terminal nothing there can hold) in front at the end of the list (a dock card's click).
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

  return { state, toggleSplit, toggleDock, moveTo };
}

export type PaneActions = ReturnType<typeof createPaneActions>;
