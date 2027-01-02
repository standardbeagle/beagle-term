/**
 * Dragging a full-size process — onto the dock, onto a pane, or onto another desktop: the one drag
 * in flight, where it is, and what a drop there does. The gesture is the app's one press-to-drag
 * (utils/pointer-drag.ts); this owns only what the drag MEANS.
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
 * Panes (terminal/pane-sizes.svelte.ts) register the active desktop's pane boxes. Over a pane the zone under
 * the pointer lights, Windows-snap style (utils/pane-drop.ts): an edge band splits that pane on
 * that side, the middle swaps the two panes. A drop is a layout operation on the desktop's pane
 * tree — `dropOnPane`, which is desktop-panes `movePane` (tmux join-pane) or `swap` (swap-pane),
 * after `moveProcess` (break-pane / join-pane across windows) when it came from another desktop —
 * so it is persisted and restored like any split, and does what the tmux command would.
 *
 * The rail (DesktopTree) registers its desktop rows. A header drag released on another desktop's
 * row moves the process there (`moveProcess`, the path `bctl desktop move` takes). A rail
 * row's own drag keeps its own desktop targets (it lifts itself and settles in place); it takes
 * the dock and the panes from here.
 *
 * The state is transient by nature — a drag cannot outlive the pointer — so it is a plain store,
 * not desktop render state.
 */
import { flushSync } from 'svelte';
import { moveTo } from '$lib/utils/drag-sort';
import { startPointerDrag } from '$lib/utils/pointer-drag';
import { dropPreview, dropZoneAt, splitForZone, type Box, type PaneDropZone } from '$lib/utils/pane-drop';
import type { SplitOptions } from '$lib/utils/pane-layout';

/** The dock's half: where it is on screen, and where among its cards a point falls. */
export interface DockDropZone {
  /** The desktop whose dock this is (the active one). */
  desktopId: string;
  contains(x: number, y: number): boolean;
  /** The drop index among the docked cards other than `exceptId`, for a pointer at `y`. */
  indexAt(y: number, exceptId: string): number;
  /**
   * The dock column under (x, y) and the docked card a drop there lands before (null: its end).
   * Absent, or null back: the drop docks into the first column, at `indexAt`.
   */
  columnAt?(x: number, y: number, exceptId: string): { column: string; before: string | null } | null;
}

/** One desktop's panes, as drawn now (terminal/pane-sizes.svelte.ts registers the panes of its desktop). */
export interface PaneDropTargets {
  desktopId: string;
  /**
   * The pane under (x, y): its process, its box in viewport pixels, and whether it is one of the
   * layout's panes (false for a process shown alone, which has no layout to swap within).
   */
  paneAt(x: number, y: number): { processId: string; box: Box; inLayout: boolean } | null;
  /** Whether `processId` is one of the panes drawn now. */
  isPane(processId: string): boolean;
}

/** The rail's desktop rows: which desktop a point is over (never `except`). */
export interface DesktopDropTargets {
  desktopAt(x: number, y: number, except: string): string | null;
}

/** Where over a pane a release lands, and the space the pane will take there. */
export interface PaneDropHit {
  desktopId: string;
  targetId: string;
  zone: PaneDropZone;
  preview: Box;
}

/**
 * A drop target of its own (the console's drop bar — `Pane right · Pane below · Dock · New desktop` — and the
 * console's list, which takes back a tile it started). Checked before the dock, the panes and the rail, so while
 * the pointer is over one, only it is lit.
 */
export interface ExtraDropZone {
  id: string;
  /** Higher is checked first (the bar over the list it sits on). */
  priority: number;
  contains(x: number, y: number): boolean;
  /** Whether this zone has anything to say about this drag at all (else it is not a target, lit or refused). */
  applies(d: { desktopId: string; processId: string }): boolean;
  /** Null: a release here drops. A sentence: lit as refused, with why, and a release moves nothing. */
  refusal(d: { desktopId: string; processId: string }): string | null;
  /** The carried thing may be a stand-in (a terminal block not yet a tile): the zone places it itself. */
  takesStandIn?: boolean;
  drop(desktopId: string, processId: string): boolean;
  /** What a drop here did, as `end` reports it. */
  result: Exclude<ProcessDropResult, null>;
}

/** What a released drag did. */
export type ProcessDropResult = 'dock' | 'pane' | 'desktop' | 'console' | null;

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
  /** The dock column it is over, and the card it would land before; null when not over one. */
  column?: { column: string; before: string | null } | null;
  /** Draw the following chip (a rail row lifts itself instead). */
  ghost: boolean;
  /** The chip's name when the thing carried is not a process yet (a terminal block, `press`'s `resolve`). */
  label?: string;
  /** Over a pane of the active desktop: where a release lands. Null over the dock or nothing. */
  pane: PaneDropHit | null;
  /** Over another desktop's row in the rail: a release moves it there (header drags only). */
  desktop: string | null;
  /** Over an extra zone (ExtraDropZone): its id, and why it refuses this drag (null: it takes it). */
  zone?: { id: string; refused: string | null } | null;
}

export interface ProcessDragDeps {
  /** The Ctrl+Shift+D path: placement, the front handed on, the daemon told. */
  dockProcess(desktopId: string, processId: string): void;
  isDocked(desktopId: string, processId: string): boolean;
  dockedFor(desktopId: string): string[];
  reorder(desktopId: string, ids: string[]): void;
  /** Puts a process in a dock column, before `before` (null: at its end), docking it if it was not. */
  moveToColumn?(desktopId: string, processId: string, column: string, before: string | null): void;
  /** The desktop on screen: only its panes take a drop. */
  activeDesktopId?(): string | null;
  /**
   * Places `processId` (now on `fromDesktopId`) on `toDesktopId` by splitting `targetId` (`split`)
   * or swapping with it (null). True when it did.
   */
  dropOnPane?(fromDesktopId: string, processId: string, toDesktopId: string, targetId: string, split: SplitOptions | null): boolean;
  /** Moves a process to another desktop, still running. True when it did. */
  moveProcess?(processId: string, toDesktopId: string): boolean;
}

export function createProcessDrag(deps: ProcessDragDeps) {
  let current = $state<ProcessDragState | null>(null);
  /** Plain: read on each move, never rendered. */
  let zone: DockDropZone | null = null;
  const paneTargets = new Map<string, PaneDropTargets>();
  let desktopTargets: DesktopDropTargets | null = null;
  const extraZones = new Set<ExtraDropZone>();

  function zoneHit(x: number, y: number, d: { desktopId: string; processId: string }): ExtraDropZone | null {
    let best: ExtraDropZone | null = null;
    for (const z of extraZones) {
      if ((best === null || z.priority > best.priority) && z.applies(d) && z.contains(x, y)) best = z;
    }
    return best;
  }

  function hit(x: number, y: number, d: { desktopId: string; processId: string }) {
    const z = zone;
    if (!z || z.desktopId !== d.desktopId || !z.contains(x, y)) return { overDock: false, index: null, column: null };
    return { overDock: true, index: z.indexAt(y, d.processId), column: z.columnAt?.(x, y, d.processId) ?? null };
  }

  /** The pane zone under the pointer, if a release there would place the process. */
  function paneHit(x: number, y: number, d: { desktopId: string; processId: string }): PaneDropHit | null {
    const active = deps.activeDesktopId?.() ?? null;
    const t = active ? paneTargets.get(active) : undefined;
    if (!t || !deps.dropOnPane) return null;
    const p = t.paneAt(x, y);
    if (!p || p.processId === d.processId) return null;
    const zoneHere = dropZoneAt(p.box, x, y);
    if (!zoneHere) return null;
    // A swap needs both in the same layout; otherwise the middle is no target (the edges are).
    if (zoneHere === 'center' && !(p.inLayout && d.desktopId === t.desktopId && t.isPane(d.processId))) return null;
    return { desktopId: t.desktopId, targetId: p.processId, zone: zoneHere, preview: dropPreview(p.box, zoneHere) };
  }

  function desktopHit(x: number, y: number, d: { desktopId: string; ghost: boolean }): string | null {
    // A rail row's drag owns its desktop targets (DesktopTree); a header drag takes them from here.
    if (!d.ghost || !desktopTargets || !deps.moveProcess) return null;
    return desktopTargets.desktopAt(x, y, d.desktopId);
  }

  const samePane = (a: PaneDropHit | null, b: PaneDropHit | null) =>
    a === b || (!!a && !!b && a.targetId === b.targetId && a.zone === b.zone && a.preview.left === b.preview.left
      && a.preview.top === b.preview.top && a.preview.width === b.preview.width && a.preview.height === b.preview.height);

  /**
   * Dock `processId` at `index` among the cards (null: the end). A process already docked (a rail
   * row for a docked process) only moves to the new place.
   */
  function dropOnDock(desktopId: string, processId: string, index: number | null,
    column?: { column: string; before: string | null } | null): void {
    if (!deps.isDocked(desktopId, processId)) deps.dockProcess(desktopId, processId);
    if (column && deps.moveToColumn && deps.isDocked(desktopId, processId)) {
      deps.moveToColumn(desktopId, processId, column.column, column.before);
      return;
    }
    if (!deps.isDocked(desktopId, processId) || index === null) return;
    const order = deps.dockedFor(desktopId);
    const next = moveTo(order, processId, index);
    if (next.join('\u001f') !== order.join('\u001f')) deps.reorder(desktopId, next);
  }

  function begin(desktopId: string, processId: string, x: number, y: number, ghost = true, label?: string): void {
    current = { desktopId, processId, x, y, ghost, ...(label ? { label } : {}), overDock: false, index: null, column: null, pane: null, desktop: null, zone: null };
    // From a window pointer listener, outside Svelte's events: draw now, so the dock (shown for the
    // drop while it was put away) has a place on screen before the next move is measured.
    flushSync();
    move(x, y);
  }

  function move(x: number, y: number): void {
    const d = current;
    if (!d) return;
    const z = zoneHit(x, y, d);
    const zone = z ? { id: z.id, refused: z.refusal(d) } : null;
    const { overDock, index, column } = z ? { overDock: false, index: null, column: null } : hit(x, y, d);
    const pane = z || overDock ? null : paneHit(x, y, d);
    const desktop = z || overDock || pane ? null : desktopHit(x, y, d);
    if (d.x === x && d.y === y && d.overDock === overDock && d.index === index && samePane(d.pane, pane)
      && d.desktop === desktop && d.column?.column === column?.column && d.column?.before === column?.before
      && d.zone?.id === zone?.id && d.zone?.refused === zone?.refused) return;
    current = { ...d, x, y, overDock, index, column, pane, desktop, zone };
    flushSync();
  }

  /** Released (`commit`) or cancelled. What the drop did: docked, placed on a pane, moved, or nothing. */
  function end(commit: boolean): ProcessDropResult {
    const d = current;
    // Taken BEFORE the drag ends: a zone drawn only while dragging (the console's drop bar) unregisters as soon as
    // `current` clears, and its drop must still run.
    const z = d?.zone ? [...extraZones].find((x) => x.id === d.zone!.id) : undefined;
    current = null;
    flushSync();
    if (!d || !commit) return null;
    if (d.zone) {
      if (!z || d.zone.refused) return null;
      return z.drop(d.desktopId, d.processId) ? z.result : null;
    }
    if (d.overDock) {
      dropOnDock(d.desktopId, d.processId, d.index, d.column);
      return 'dock';
    }
    if (d.pane) {
      const ok = deps.dropOnPane?.(d.desktopId, d.processId, d.pane.desktopId, d.pane.targetId, splitForZone(d.pane.zone));
      return ok ? 'pane' : null;
    }
    if (d.desktop) return deps.moveProcess?.(d.processId, d.desktop) ? 'desktop' : null;
    return null;
  }

  /** A drag handle's press: picks the process up through the shared gesture. */
  function press(
    e: PointerEvent,
    desktopId: string,
    processId: string,
    opts: {
      el: HTMLElement; immediate?: boolean; beforeDock?: () => void;
      /**
       * What is carried is not a process yet (a terminal block in a shell's transcript): `processId`
       * is a stand-in for the drag, and a release on a target first asks this for the process to
       * place — null drops nothing. Never called for a cancel or a release on no target.
       */
      resolve?: () => string | null;
      /** The chip's name for a stand-in. */
      label?: string;
    }
  ): void {
    // pointer-drag removes its own listeners on release, cancel or Esc.
    startPointerDrag(e, {
      el: opts.el,
      immediate: opts.immediate,
      onStart: () => begin(desktopId, processId, e.clientX, e.clientY, true, opts.label),
      onMove: (ev) => move(ev.clientX, ev.clientY),
      onEnd: (commit) => {
        const onZone = current?.zone && !current.zone.refused ? [...extraZones].find((x) => x.id === current!.zone!.id) : undefined;
        const placed = commit && !!(current?.overDock || current?.pane || current?.desktop || onZone);
        // A zone that places a stand-in itself (the console's drop bar lifts the block its own way) is given it as is.
        if (placed && opts.resolve && current && !onZone?.takesStandIn) {
          const real = opts.resolve();
          if (!real) { end(false); return; }
          current = { ...current, processId: real };
        }
        // Any placement shows the panel where it was put: a modal ends first.
        if (placed) opts.beforeDock?.();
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
    /** A desktop's panes take drops while it is on screen; returns the unregister. */
    registerPanes(t: PaneDropTargets): () => void {
      paneTargets.set(t.desktopId, t);
      return () => { if (paneTargets.get(t.desktopId) === t) paneTargets.delete(t.desktopId); };
    },
    /** An extra drop target (ExtraDropZone) takes drops while registered; returns the unregister. */
    registerZone(z: ExtraDropZone): () => void {
      extraZones.add(z);
      return () => { extraZones.delete(z); };
    },
    /** The rail's desktop rows take header drags; returns the unregister. */
    registerDesktops(t: DesktopDropTargets): () => void {
      desktopTargets = t;
      return () => { if (desktopTargets === t) desktopTargets = null; };
    },
    begin,
    move,
    end,
    press,
    dropOnDock
  };
}

export type ProcessDrag = ReturnType<typeof createProcessDrag>;
