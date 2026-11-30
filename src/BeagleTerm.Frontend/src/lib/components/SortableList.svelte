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
   *   as it crosses their middles (animate:flip). On release it settles into its slot.
   * - One `onReorder` per drag, on release, never one per row passed. A cancelled drag changes
   *   nothing.
   * - Alt+Up / Alt+Down on a focused item moves it one place.
   *
   * Placement maths is `utils/drag-sort.ts`. The order itself is the caller's: it passes `items`
   * in its order and stores what `onReorder` hands back.
   */
  import type { Snippet } from 'svelte';
  import { flushSync } from 'svelte';
  import { flip } from 'svelte/animate';
  import { cubicOut } from 'svelte/easing';
  import { dropIndex, moveBy, moveTo } from '$lib/utils/drag-sort';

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
    label
  }: Props = $props();

  const DRAG_SLOP_PX = 5;
  const TOUCH_HOLD_MS = 280;
  const TOUCH_CANCEL_PX = 10;
  const SETTLE_MS = 220;
  const INTERACTIVE = 'button, a, input, textarea, select, [contenteditable="true"], .xterm';

  let listEl = $state<HTMLElement | null>(null);
  let dragId = $state<string | null>(null);
  let dragOrder = $state<string[] | null>(null);
  /** The dragged item's offset from where its slot now lays it out, in px. */
  let dragDy = $state(0);
  /** The item that just dropped: it animates the last few px home instead of jumping. */
  let settlingId = $state<string | null>(null);
  let settleTimer: ReturnType<typeof setTimeout> | null = null;
  /** Ends whatever drag or pending press is in flight (also on destroy). */
  let endPending: (() => void) | null = null;

  const ids = $derived(items.map((x) => key(x)));
  const sortable = $derived(!disabled && items.length > 1);
  const shown = $derived.by(() => {
    if (!dragOrder) return items;
    const byId = new Map(items.map((x) => [key(x), x] as const));
    // An item that arrived mid-drag goes at the end; one that left is skipped.
    const ordered = dragOrder.map((id) => byId.get(id)).filter((x): x is T => x !== undefined);
    const rest = items.filter((x) => !dragOrder!.includes(key(x)));
    return [...ordered, ...rest];
  });

  function press(e: PointerEvent, id: string, fromHandle: boolean): void {
    if (!sortable || e.button > 0) return;
    if (!fromHandle && (e.target as HTMLElement | null)?.closest(INTERACTIVE)) return;
    const slot = (e.currentTarget as HTMLElement).closest<HTMLElement>('.sortable-item');
    if (!slot) return;
    endPending?.();
    if (fromHandle) e.preventDefault();

    const startX = e.clientX;
    const startY = e.clientY;
    const pointerId = e.pointerId;
    const touchHold = e.pointerType === 'touch' && !fromHandle;
    let started = false;
    let startTop = 0;
    let holdTimer: ReturnType<typeof setTimeout> | null = null;

    const begin = () => {
      started = true;
      startTop = slot.offsetTop;
      dragId = id;
      dragOrder = ids.slice();
      dragDy = 0;
      settlingId = null;
      try { slot.setPointerCapture(pointerId); } catch { /* the pointer is already gone */ }
      navigator.vibrate?.(8);
    };

    const onMove = (ev: PointerEvent) => {
      if (ev.pointerId !== pointerId) return;
      if (!started) {
        const moved = Math.hypot(ev.clientX - startX, ev.clientY - startY);
        if (touchHold) {
          if (moved > TOUCH_CANCEL_PX) finish(false); // a swipe: let the list scroll
          return;
        }
        if (moved < DRAG_SLOP_PX) return;
        begin();
      }
      ev.preventDefault();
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
    };

    const swallowClick = (ce: Event) => { ce.stopPropagation(); ce.preventDefault(); };

    const finish = (commit: boolean) => {
      if (holdTimer) clearTimeout(holdTimer);
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
      window.removeEventListener('pointercancel', onCancel);
      endPending = null;
      if (!started) return;
      // The click that ends a drag is not a click on the item.
      slot.addEventListener('click', swallowClick, { capture: true, once: true });
      setTimeout(() => slot.removeEventListener('click', swallowClick, { capture: true }), 0);
      const order = dragOrder;
      settlingId = id;
      dragId = null;
      dragOrder = null;
      dragDy = 0;
      if (commit && order && order.join('\u001f') !== ids.join('\u001f')) onReorder(order);
      if (settleTimer) clearTimeout(settleTimer);
      settleTimer = setTimeout(() => { settlingId = null; settleTimer = null; }, SETTLE_MS);
    };
    const onUp = (ev: PointerEvent) => { if (ev.pointerId === pointerId) finish(true); };
    const onCancel = (ev: PointerEvent) => { if (ev.pointerId === pointerId) finish(false); };

    window.addEventListener('pointermove', onMove, { passive: false });
    window.addEventListener('pointerup', onUp);
    window.addEventListener('pointercancel', onCancel);
    endPending = () => finish(false);
    if (fromHandle) begin();
    else if (touchHold) holdTimer = setTimeout(() => { holdTimer = null; begin(); }, TOUCH_HOLD_MS);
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
  {#each shown as it (key(it))}
    {@const id = key(it)}
    <!-- The item listens for the drag press and Alt+arrows; its content is what is interactive. -->
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      class="sortable-item"
      class:sortable
      class:dragging={dragId === id}
      class:settling={settlingId === id}
      role="listitem"
      data-sortable-id={id}
      style:transform={dragId === id ? `translateY(${dragDy}px) scale(1.02)` : null}
      animate:flip={{ duration: dragId === id ? 0 : 200, easing: cubicOut }}
      onpointerdown={(e) => press(e, id, false)}
      onkeydown={(e) => keydown(e, id)}
    >
      {#if showHandle && sortable}
        <span
          class="sortable-handle"
          data-testid={handleTestId}
          aria-hidden="true"
          title={handleTitle}
          onpointerdown={(e) => { e.stopPropagation(); press(e, id, true); }}>⋮⋮</span>
      {/if}
      <div class="sortable-body">{@render item(it, { dragging: dragId === id })}</div>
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
    font-size: 11px;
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
