<script lang="ts" generics="T">
  /**
   * A vertical list the user reorders by dragging. Everything a sortable list needs lives here, so
   * every list sorts the same way:
   *
   * - The whole item is grabbed, not just its handle. With a mouse or pen a drag starts once the
   *   pointer has moved a few pixels, so a click still reaches the item; on touch it starts after a
   *   short hold, so a swipe still scrolls; from the handle on the left it starts at once.
   * - Controls inside an item (buttons, inputs, a terminal) are never a drag start.
   * - The dragged item follows the pointer, lifted (shadow, slight scale). The others slide aside
   *   as it crosses their middles. On release it settles into its slot.
   * - Items slide when the order changes, or one comes or goes, and at no other time (`slide`): an item that
   *   grew a line, or a list that got a scrollbar, is laid out anew at once.
   * - One `onReorder` per drag, on release, never one per row passed. A cancelled drag changes
   *   nothing.
   * - Alt+Up / Alt+Down on a focused item moves it one place.
   * - Optionally, a drop OUTSIDE the list (`outside` says where that is) hands the item to
   *   `onDropOutside` instead of reordering: the dock undocks a card dropped on the desktop.
   * - Optionally, `insertAt` marks where something dragged in from elsewhere would land (a static
   *   line, no animation).
   * - Optionally, `fixed` is one row that is no item: drawn before item `fixedAt`, never dragged,
   *   never in the order `onReorder` hands back.
   *
   * The press-to-drag gesture is `utils/pointer-drag.ts` (shared with the rail's desktop tree);
   * placement maths is `utils/drag-sort.ts`. The order itself is the caller's: it passes `items`
   * in its order and stores what `onReorder` hands back.
   */
  import type { Snippet } from 'svelte';
  import { flushSync, untrack } from 'svelte';
  import { cubicOut } from 'svelte/easing';
  import { dropIndex, moveBy, moveTo } from '$lib/utils/drag-sort';
  import { SETTLE_MS, startPointerDrag } from '$lib/utils/pointer-drag';

  interface Props {
    items: readonly T[];
    /** A stable, unique id for an item. */
    key: (item: T) => string;
    /** The new order, once per completed drag or keyboard move. */
    onReorder: (ids: string[]) => void;
    item: Snippet<[T, { dragging: boolean }]>;
    /** Draw the drag handle strip on each item's left. */
    showHandle?: boolean;
    /** No dragging at all (the items still render). Sorting is also off with fewer than two. */
    disabled?: boolean;
    /** The handle's tooltip. */
    handleTitle?: string;
    /** Test id for each handle. */
    handleTestId?: string;
    class?: string;
    /** Gap between items, as a CSS length. */
    gap?: string;
    /** Accessible name of the list. */
    label?: string;
    /** A point (client px) where a drop leaves the list rather than reordering it. */
    outside?: (x: number, y: number) => boolean;
    /** An item released where `outside` holds, with the release point. No reorder is sent for that drag. */
    onDropOutside?: (id: string, at: { x: number; y: number }) => void;
    /** Each move of a drag (client px), and null when it ends: where a caller marks a drop target. */
    onDragMove?: (at: { id: string; x: number; y: number } | null) => void;
    /** Mark the gap before item `insertAt` (== items.length: after the last) as a drop place. */
    insertAt?: number | null;
    /** One row among the items that is not sorted: the dock's failed background work. */
    fixed?: Snippet;
    /** The item `fixed` stands before (past the end: after the last). */
    fixedAt?: number;
  }

  let {
    items,
    key,
    onReorder,
    item,
    showHandle = true,
    disabled = false,
    handleTitle = 'Drag to reorder (or Alt+↑/↓)',
    handleTestId = 'sortable-handle',
    class: className = '',
    gap = '6px',
    label,
    outside,
    onDropOutside,
    onDragMove,
    insertAt = null,
    fixed,
    fixedAt = 0
  }: Props = $props();

  let listEl = $state<HTMLElement | null>(null);
  let dragId = $state<string | null>(null);
  let dragOrder = $state<string[] | null>(null);
  /** The dragged item's offset from where its slot now lays it out, in px. */
  let dragDy = $state(0);
  /** Sideways offset, only when an item can leave the list (it follows the pointer out). */
  let dragDx = $state(0);
  let lastPoint = { x: 0, y: 0 };
  /** The dragged item is over the place `outside` names: a release there leaves the list. */
  let dragOutside = $state(false);
  /** The item that just dropped: it animates the last few px home instead of jumping. */
  let settlingId = $state<string | null>(null);
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  /** Ends whatever drag or pending press is in flight (also on destroy). */
  let endPending: (() => void) | null = null;

  const ids = $derived(items.map((x) => key(x)));
  /** Sorting needs two items; dragging one out needs only one. */
  const sortable = $derived(!disabled && (items.length > 1 || (!!outside && items.length > 0)));
  const shown = $derived.by(() => {
    if (!dragOrder) return items;
    const byId = new Map(items.map((x) => [key(x), x] as const));
    // An item that arrived mid-drag goes at the end; one that left is skipped.
    const ordered = dragOrder.map((id) => byId.get(id)).filter((x): x is T => x !== undefined);
    const rest = items.filter((x) => !dragOrder!.includes(key(x)));
    return [...ordered, ...rest];
  });

  /** `shown` with the fixed row in its place: one keyed list, so items slide past it as past each other. */
  const FIXED_KEY = '\u001ffixed';
  const rows = $derived.by(() => {
    const all: { id: string; it: T | null; at: number }[] = shown.map((it, at) => ({ id: key(it), it, at }));
    if (fixed) all.splice(Math.max(0, fixedAt), 0, { id: FIXED_KEY, it: null, at: -1 });
    return all;
  });

  const SLIDE_MS = 200;
  /** When the slide of the latest change of order is over (`performance.now()`). Plain: nothing draws it. */
  let slideUntil = 0;
  let lastOrder: string | null = null;
  const order = $derived(rows.map((r) => r.id).join('\u001f'));
  // Before the rows are drawn in their new order: `slide` asks right after.
  $effect.pre(() => {
    const now = order;
    untrack(() => {
      if (lastOrder !== null && now !== lastOrder) slideUntil = performance.now() + SLIDE_MS;
      lastOrder = now;
    });
  });

  /**
   * From where the item was to where it is, at its own size. Svelte asks this of every item whose box is not what it
   * was, each time `items` is a new array, and the dock's is one with every word its terminals say. Its own `flip` also
   * scales between the two sizes, so a line or a scrollbar that came stretched and slid the whole column.
   */
  function slide(_: Element, { from, to }: { from: DOMRect; to: DOMRect }, { held }: { held: boolean }) {
    const left = slideUntil - performance.now();
    const [dx, dy] = [from.left - to.left, from.top - to.top];
    return {
      duration: held ? 0 : Math.max(0, left),
      easing: cubicOut,
      css: (_t: number, u: number) => `transform: translate(${u * dx}px, ${u * dy}px);`
    };
  }

  function press(e: PointerEvent, id: string, fromHandle: boolean): void {
    if (!sortable || e.button > 0) return;
    const slot = (e.currentTarget as HTMLElement).closest<HTMLElement>('.sortable-item');
    if (!slot) return;
    endPending?.(); // a press still in flight (a second pointer) is abandoned first
    const startY = e.clientY;
    const startX = e.clientX;
    let startTop = 0;
    const cancel = startPointerDrag(e, {
      el: slot,
      immediate: fromHandle,
      onStart: () => {
        startTop = slot.offsetTop;
        dragId = id;
        dragOrder = ids.slice();
        dragDy = 0;
        dragOutside = false;
        settlingId = null;
      },
      onMove: (ev) => {
        if (!listEl || !dragOrder) return;
        const mids = [...listEl.querySelectorAll<HTMLElement>(':scope > .sortable-item')]
          .filter((el) => el !== slot)
          .map((el) => el.offsetTop + el.offsetHeight / 2);
        const top = startTop + (ev.clientY - startY);
        const next = moveTo(dragOrder, id, dropIndex(mids, top + slot.offsetHeight / 2));
        if (next.join('\u001f') !== dragOrder.join('\u001f')) {
          dragOrder = next;
          flushSync(); // lay the slot out in its new place before measuring the offset below
        }
        dragDy = top - slot.offsetTop;
        dragDx = outside ? ev.clientX - startX : 0;
        lastPoint = { x: ev.clientX, y: ev.clientY };
        dragOutside = !!outside?.(ev.clientX, ev.clientY);
        onDragMove?.({ id, x: ev.clientX, y: ev.clientY });
      },
      onEnd: (commit) => {
        endPending = null;
        const order = dragOrder;
        const out = dragOutside;
        settlingId = id;
        dragId = null;
        dragOrder = null;
        dragDy = 0;
        dragDx = 0;
        dragOutside = false;
        onDragMove?.(null);
        if (commit && out && onDropOutside) onDropOutside(id, lastPoint);
        else if (commit && order && order.join('\u001f') !== ids.join('\u001f')) onReorder(order);
        if (settleTimer) clearTimeout(settleTimer);
        settleTimer = setTimeout(() => { settlingId = null; settleTimer = null; }, SETTLE_MS);
      }
    });
    if (cancel) endPending = cancel;
  }

  function keydown(e: KeyboardEvent, id: string): void {
    if (!sortable || !e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
    if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
    e.preventDefault();
    e.stopPropagation();
    const next = moveBy(ids, id, e.key === 'ArrowUp' ? -1 : 1);
    if (next.join('\u001f') === ids.join('\u001f')) return;
    onReorder(next);
    // Keep the keyboard on the item that moved.
    const focused = document.activeElement as HTMLElement | null;
    requestAnimationFrame(() => focused?.focus());
  }

  $effect(() => () => {
    endPending?.();
    if (settleTimer) clearTimeout(settleTimer);
  });
</script>

<div class="sortable-list {className}" class:is-dragging={dragId !== null} style:gap bind:this={listEl}
  role="list" aria-label={label}>
  {#each rows as { id, it, at } (id)}
    <!-- The item listens for the drag press and Alt+arrows; its content is what is interactive. -->
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      class={it === null ? 'sortable-fixed' : 'sortable-item'}
      class:sortable={sortable && it !== null}
      class:dragging={dragId === id}
      class:settling={settlingId === id}
      class:outside={dragId === id && dragOutside}
      class:insert-before={insertAt === at}
      class:insert-after={insertAt !== null && insertAt >= shown.length && at === shown.length - 1}
      role="listitem"
      data-sortable-id={it === null ? undefined : id}
      style:transform={dragId === id ? `translate(${dragDx}px, ${dragDy}px) scale(1.02)` : null}
      animate:slide={{ held: dragId === id }}
      onpointerdown={it === null ? undefined : (e) => press(e, id, false)}
      onkeydown={it === null ? undefined : (e) => keydown(e, id)}
    >
      {#if it === null}
        {@render fixed?.()}
      {:else}
        {#if showHandle && sortable}
          <span
            class="sortable-handle"
            data-testid={handleTestId}
            aria-hidden="true"
            title={handleTitle}
            onpointerdown={(e) => { e.stopPropagation(); press(e, id, true); }}>⋮⋮</span>
        {/if}
        <div class="sortable-body">{@render item(it, { dragging: dragId === id })}</div>
      {/if}
    </div>
  {/each}
</div>

<style>
  .sortable-list {
    position: relative;
    display: flex;
    flex-direction: column;
  }

  .sortable-item {
    position: relative;
    display: flex;
    align-items: stretch;
    min-width: 0;
    border-radius: 4px;
    transition: box-shadow 0.15s ease;
  }

  .sortable-fixed { min-width: 0; }

  .sortable-item.sortable {
    -webkit-user-select: none;
    user-select: none;
  }

  .sortable-body {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }

  .sortable-body > :global(*) {
    flex: 1;
    min-width: 0;
  }

  /* Lifted: above its neighbours, a shadow under it, a touch larger; it follows the pointer. */
  .sortable-item.dragging {
    z-index: 10;
    cursor: grabbing;
    box-shadow: 0 8px 22px rgba(0, 0, 0, 0.35), 0 0 0 1px var(--accent, #4a9eff);
  }

  .sortable-item.dragging :global(*) {
    cursor: grabbing;
  }

  /* Over the place a release leaves the list (the desktop, for a dock card): a dashed edge says
     "this goes out", not "this goes here". Static, like every drop mark. */
  .sortable-item.dragging.outside {
    box-shadow: 0 8px 22px rgba(0, 0, 0, 0.35);
    outline: 1px dashed var(--accent, #4a9eff);
    opacity: 0.8;
  }

  /* Where something dragged in from elsewhere lands: a line in the gap, no movement. */
  .sortable-item.insert-before::before,
  .sortable-item.insert-after::after {
    content: '';
    position: absolute;
    left: 0;
    right: 0;
    height: 2px;
    border-radius: 1px;
    background: var(--accent, #4a9eff);
    pointer-events: none;
  }
  .sortable-item.insert-before::before { top: -4px; }
  .sortable-item.insert-after::after { bottom: -4px; }

  /* Dropped: the last few px home and the shadow fading, instead of a jump. */
  .sortable-item.settling {
    transition: transform 0.2s cubic-bezier(0.2, 0.8, 0.2, 1), box-shadow 0.2s ease;
  }

  /* While one item is lifted, the rest dim slightly so the one in hand reads as selected. */
  .sortable-list.is-dragging > .sortable-item:not(.dragging) {
    opacity: 0.85;
    transition: opacity 0.15s ease;
  }

  .sortable-handle {
    display: flex;
    align-items: center;
    justify-content: center;
    width: 14px;
    flex-shrink: 0;
    cursor: grab;
    touch-action: none;
    -webkit-user-select: none;
    user-select: none;
    color: var(--text-muted, #888);
    font-size: calc(11 * var(--px));
    line-height: 1;
    border-radius: 4px 0 0 4px;
    transition: background-color 0.15s ease, color 0.15s ease;
  }

  .sortable-handle:hover {
    background-color: var(--bg-hover, rgba(127, 127, 127, 0.15));
    color: var(--text-primary);
  }

  @media (prefers-reduced-motion: reduce) {
    .sortable-item,
    .sortable-item.settling,
    .sortable-handle,
    .sortable-list.is-dragging > .sortable-item:not(.dragging) {
      transition: none;
    }
  }
</style>
