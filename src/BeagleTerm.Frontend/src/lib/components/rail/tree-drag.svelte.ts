import { flushSync } from 'svelte';
import { dropIndex, moveTo } from '$lib/utils/drag-sort';
import { listSlide } from '$lib/utils/list-slide.svelte';
import { DRAG_INTERACTIVE, SETTLE_MS, startPointerDrag } from '$lib/utils/pointer-drag';
import { processDrag } from '$lib/stores/process-drag-live';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { desktopRowKey, railStore } from '$lib/stores/rail.svelte';
import type { RailNode } from '$lib/utils/rail-nodes';
import type { Desktop } from '$lib/types/desktop';

type DragState =
  | { kind: 'desktop'; id: string; order: string[]; dy: number }
  | { kind: 'process'; key: string; desktopId: string; processId: string; dy: number; target: string | null };

/** A press on these is the control's own, never a drag (the row buttons are spans, §5.3). */
const ROW_DRAG_IGNORE = `${DRAG_INTERACTIVE}, .chev, .acts, .activity-badge.pressable, .count-mark`;

/**
 * Dragging in the "Open desktops" tree: desktops reorder, processes move to another desktop.
 *
 * The press-to-drag gesture is the one SortableList uses (utils/pointer-drag.ts): a mouse or pen
 * drags after a few pixels, a touch after a short hold, and a press on a row's own controls
 * (chevron, more, close, the rename field) is never a drag. A tree is not a flat list — each
 * desktop is a treeitem followed by its group of children, and both must stay in the tree's ARIA
 * structure — so the tree lays its own rows out and shares the gesture and the placement maths
 * (utils/drag-sort.ts) rather than the list component.
 *
 * - A desktop row drags its whole block (row + children); the others slide aside as it passes
 *   their middles, and release sends ONE `desktop:reorder` (the daemon's LayoutService owns the
 *   order). Ctrl+Up / Ctrl+Down on a focused desktop do the same from the keyboard.
 * - A process row (a process, or a chat that is a desktop process) lifts and follows the pointer;
 *   released over another desktop's block it moves there, still running
 *   (desktopStore.moveProcess, the path tmux join-pane takes: `desktop:addProcess` onto the new
 *   desktop, which the LayoutService treats as a move). Released over the active desktop's dock it
 *   docks there (process-drag.svelte.ts). Released anywhere else it settles back. Processes
 *   are not reordered within a desktop: that order is the daemon's and it has no command for it.
 */
export function createTreeDrag(tree: () => HTMLElement | undefined) {
  let drag = $state<DragState | null>(null);
  /** The row that was just dropped: it animates home instead of jumping. */
  let settlingKey = $state<string | null>(null);
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  /** Ends whatever drag or pending press is in flight (also on destroy). */
  let endDrag: (() => void) | null = null;

  /** The desktops in the order they are drawn: the drag's order while a desktop is in hand. */
  const shownDesktops = $derived.by(() => {
    const all = desktopStore.desktops;
    const d = drag;
    if (d?.kind !== 'desktop') return all;
    const byId = new Map(all.map((x) => [x.id, x] as const));
    // A desktop that arrived mid-drag goes at the end; one that left is skipped.
    const ordered = d.order.map((id) => byId.get(id)).filter((x): x is Desktop => x !== undefined);
    return [...ordered, ...all.filter((x) => !d.order.includes(x.id))];
  });

  const slide = listSlide(() => shownDesktops.map((d) => d.id));

  function blockEls(): HTMLElement[] {
    return [...(tree()?.querySelectorAll<HTMLElement>(':scope > [data-desktop-block]') ?? [])];
  }

  function settle(key: string) {
    settlingKey = key;
    if (settleTimer) clearTimeout(settleTimer);
    settleTimer = setTimeout(() => { settlingKey = null; settleTimer = null; }, SETTLE_MS);
  }

  function pressDesktop(e: PointerEvent, desktopId: string) {
    if (e.button > 0 || desktopStore.desktops.length < 2) return;
    const block = (e.currentTarget as HTMLElement).closest<HTMLElement>('[data-desktop-block]');
    if (!block) return;
    endDrag?.();
    const startY = e.clientY;
    let startTop = 0;
    const cancel = startPointerDrag(e, {
      el: block,
      ignore: ROW_DRAG_IGNORE,
      onStart: () => {
        startTop = block.offsetTop;
        settlingKey = null;
        drag = { kind: 'desktop', id: desktopId, order: desktopStore.desktops.map((d) => d.id), dy: 0 };
      },
      onMove: (ev) => {
        const d = drag;
        if (d?.kind !== 'desktop') return;
        const mids = blockEls()
          .filter((el) => el !== block)
          .map((el) => el.offsetTop + el.offsetHeight / 2);
        const top = startTop + (ev.clientY - startY);
        const next = moveTo(d.order, desktopId, dropIndex(mids, top + block.offsetHeight / 2));
        let order = d.order;
        if (next.join('\u001f') !== order.join('\u001f')) {
          order = next;
          drag = { ...d, order };
          flushSync(); // lay the block out in its new slot before measuring the offset below
        }
        drag = { ...d, order, dy: top - block.offsetTop };
      },
      onEnd: (commit) => {
        endDrag = null;
        const final = shownDesktops.map((d) => d.id);
        drag = null;
        settle(desktopRowKey(desktopId));
        if (!commit) return;
        const from = desktopStore.desktops.findIndex((d) => d.id === desktopId);
        const to = final.indexOf(desktopId);
        if (from >= 0 && to >= 0 && from !== to) desktopStore.reorderDesktops(from, to);
      }
    });
    if (cancel) endDrag = cancel;
  }

  /** The open desktop whose block is under the pointer, other than `except`. */
  function desktopAt(x: number, y: number, except: string): string | null {
    const list = tree()?.getBoundingClientRect();
    if (list && (x < list.left || x > list.right)) return null;
    for (const el of blockEls()) {
      const r = el.getBoundingClientRect();
      if (y >= r.top && y < r.bottom) {
        const id = el.dataset.desktopBlock ?? null;
        return id && id !== except ? id : null;
      }
    }
    return null;
  }

  function pressProcess(e: PointerEvent, desktopId: string, node: RailNode, processId: string) {
    // Another desktop to move to, or this desktop's dock to drop on (process-drag.svelte.ts: only
    // the active desktop's dock takes a drop).
    const canDock = desktopId === desktopStore.activeDesktopId;
    if (e.button > 0 || (desktopStore.desktops.length < 2 && !canDock)) return;
    const row = e.currentTarget as HTMLElement;
    // A console stays on its desktop (desktopStore.moveProcess refuses it), so no other desktop lights up to take it.
    const stays = desktopStore.desktops.find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId)?.type === 'powershell';
    endDrag?.();
    const startY = e.clientY;
    const cancel = startPointerDrag(e, {
      el: row,
      ignore: ROW_DRAG_IGNORE,
      onStart: () => {
        settlingKey = null;
        drag = { kind: 'process', key: node.key, desktopId, processId, dy: 0, target: null };
        // The row lifts itself; no chip follows the pointer.
        processDrag.begin(desktopId, processId, e.clientX, e.clientY, false);
      },
      onMove: (ev) => {
        const d = drag;
        if (d?.kind !== 'process') return;
        processDrag.move(ev.clientX, ev.clientY);
        const target = stays || processDrag.current?.overDock || processDrag.current?.pane ? null : desktopAt(ev.clientX, ev.clientY, desktopId);
        drag = { ...d, dy: ev.clientY - startY, target };
      },
      onEnd: (commit) => {
        endDrag = null;
        const d = drag;
        drag = null;
        const dropped = processDrag.end(commit);
        if (dropped) {
          settle(node.key);
          railStore.say(dropped === 'dock' ? `Docked ${node.title}.` : `Placed ${node.title}.`);
          return;
        }
        const target = commit && d?.kind === 'process' ? d.target : null;
        if (!target || !desktopStore.moveProcess(processId, target)) {
          settle(node.key);
          return;
        }
        // Show it where it landed: the target unfolds, and the move is said for a screen reader.
        railStore.setExpanded(target, true);
        const name = desktopStore.desktops.find((x) => x.id === target)?.name ?? 'the desktop';
        railStore.say(`Moved ${node.title} to ${name}.`);
      }
    });
    if (cancel) endDrag = cancel;
  }

  // A pane's header dragged over the rail: another desktop's row takes it (process-drag.svelte.ts
  // moves it there, as this tree's own row drag does).
  $effect(() => processDrag.registerDesktops({ desktopAt }));

  $effect(() => () => {
    endDrag?.();
    if (settleTimer) clearTimeout(settleTimer);
  });

  return {
    get current() { return drag; },
    get settlingKey() { return settlingKey; },
    get desktops() { return shownDesktops; },
    slide, pressDesktop, pressProcess
  };
}
