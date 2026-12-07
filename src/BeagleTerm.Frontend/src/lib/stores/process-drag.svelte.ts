/**
 * Dragging a full-size process onto the dock: the one drag in flight, where it is, and what a drop
 * there does. The gesture is the app's one press-to-drag (utils/pointer-drag.ts); this owns only
 * what the drag MEANS.
 *
 * Who takes part:
 * - The handles a process is picked up by — a split pane's title, the grip in a panel's placement
 *   controls (PaneControls), and its row in the left rail (DesktopTree, which also drops onto
 *   another desktop) — call `begin` / `move` / `end`.
 * - The dock (DockSidebar) registers itself as the drop zone for the desktop it shows, highlights
 *   while `current.overDock`, and marks `current.index` between its cards.
 *
 * A drop on the dock docks through `dockProcess` — the path Ctrl+Shift+D takes (placement, then the
 * daemon's SetPlacement) — and then puts the card where it was dropped (`reorder`, the dock's own
 * order). Only the ACTIVE desktop's dock is a target: a process from another desktop (a rail row)
 * is never over it. A release anywhere else, Esc, or a cancelled pointer moves nothing.
 *
 * The state is transient by nature — a drag cannot outlive the pointer — so it is a plain store,
 * not desktop render state.
 */
import { flushSync } from 'svelte';
import { moveTo } from '$lib/utils/drag-sort';
import { startPointerDrag } from '$lib/utils/pointer-drag';

/** The dock's half: where it is on screen, and where among its cards a point falls. */
export interface DockDropZone {
  /** The desktop whose dock this is (the active one). */
  desktopId: string;
  contains(x: number, y: number): boolean;
  /** The drop index among the docked cards other than `exceptId`, for a pointer at `y`. */
  indexAt(y: number, exceptId: string): number;
}

export interface ProcessDragState {
  desktopId: string;
  processId: string;
  /** The pointer, for the chip that follows it. */
  x: number;
  y: number;
  /** Over the active desktop's dock: a release here docks. */
  overDock: boolean;
  /** Where among the dock's cards it would land (counted among the others); null when not over it. */
  index: number | null;
  /** Draw the following chip (a rail row lifts itself instead). */
  ghost: boolean;
}

export interface ProcessDragDeps {
  /** The Ctrl+Shift+D path: placement, the front handed on, the daemon told. */
  dockProcess(desktopId: string, processId: string): void;
  isDocked(desktopId: string, processId: string): boolean;
  dockedFor(desktopId: string): string[];
  reorder(desktopId: string, ids: string[]): void;
}

export function createProcessDrag(deps: ProcessDragDeps) {
  let current = $state<ProcessDragState | null>(null);
  /** Plain: read on each move, never rendered. */
  let zone: DockDropZone | null = null;

  function hit(x: number, y: number, d: { desktopId: string; processId: string }) {
    const z = zone;
    if (!z || z.desktopId !== d.desktopId || !z.contains(x, y)) return { overDock: false, index: null };
    return { overDock: true, index: z.indexAt(y, d.processId) };
  }

  /**
   * Dock `processId` at `index` among the cards (null: the end). A process already docked (a rail
   * row for a docked process) only moves to the new place.
   */
  function dropOnDock(desktopId: string, processId: string, index: number | null): void {
    if (!deps.isDocked(desktopId, processId)) deps.dockProcess(desktopId, processId);
    if (!deps.isDocked(desktopId, processId) || index === null) return;
    const order = deps.dockedFor(desktopId);
    const next = moveTo(order, processId, index);
    if (next.join('\u001f') !== order.join('\u001f')) deps.reorder(desktopId, next);
  }

  function begin(desktopId: string, processId: string, x: number, y: number, ghost = true): void {
    current = { desktopId, processId, x, y, ghost, overDock: false, index: null };
    // From a window pointer listener, outside Svelte's events: draw now, so the dock (shown for the
    // drop while it was put away) has a place on screen before the next move is measured.
    flushSync();
    move(x, y);
  }

  function move(x: number, y: number): void {
    const d = current;
    if (!d) return;
    const { overDock, index } = hit(x, y, d);
    if (d.x === x && d.y === y && d.overDock === overDock && d.index === index) return;
    current = { ...d, x, y, overDock, index };
    flushSync();
  }

  /** Released (`commit`) or cancelled. True when the drop docked the process. */
  function end(commit: boolean): boolean {
    const d = current;
    current = null;
    flushSync();
    if (!d || !commit || !d.overDock) return false;
    dropOnDock(d.desktopId, d.processId, d.index);
    return true;
  }

  /** A drag handle's press: picks the process up through the shared gesture. */
  function press(
    e: PointerEvent,
    desktopId: string,
    processId: string,
    opts: { el: HTMLElement; immediate?: boolean; beforeDock?: () => void }
  ): void {
    // pointer-drag removes its own listeners on release, cancel or Esc.
    startPointerDrag(e, {
      el: opts.el,
      immediate: opts.immediate,
      onStart: () => begin(desktopId, processId, e.clientX, e.clientY),
      onMove: (ev) => move(ev.clientX, ev.clientY),
      onEnd: (commit) => {
        if (commit && current?.overDock) opts.beforeDock?.();
        end(commit);
      }
    });
  }

  return {
    get current() {
      return current;
    },
    /** The dock showing `zone.desktopId` takes drops; returns the unregister. */
    registerDock(z: DockDropZone): () => void {
      zone = z;
      return () => { if (zone === z) zone = null; };
    },
    begin,
    move,
    end,
    press,
    dropOnDock
  };
}

export type ProcessDrag = ReturnType<typeof createProcessDrag>;
