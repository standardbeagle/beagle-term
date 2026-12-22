<script lang="ts">
  /**
   * buckets: sort items into named columns (Must / Should / Won't). Three ways to move an item, so a
   * mouse, a finger and a keyboard all get there:
   *
   * - drag it (mouse: after a few px; touch: after a short hold, so a swipe still scrolls) and drop it
   *   on a column, at the place among that column's items where it is let go;
   * - tap it to pick it up, then tap a column's "Move here";
   * - Alt+←/→ on a focused item moves it one column.
   *
   * Items no column holds yet wait in "To sort". The user may add items; they start there.
   */
  import { dropIndex } from '$lib/utils/drag-sort';
  import {
    addItem, itemLabel, MAX_ADDED, placeItem, removeAdded, unplaced, type Draft, type InterviewQuestion
  } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const TRAY = '';
  const DRAG_SLOP_PX = 5;
  const TOUCH_HOLD_MS = 280;
  const TOUCH_CANCEL_PX = 10;

  let root = $state<HTMLElement | null>(null);
  let selected = $state<string | null>(null);
  let drag = $state<{ id: string; dx: number; dy: number; over: string | null } | null>(null);
  let addText = $state('');
  let endPending: (() => void) | null = null;

  const columns = $derived([
    { id: TRAY, label: 'To sort', items: unplaced(question, draft) },
    ...question.buckets.map((b) => ({ id: b.id, label: b.label, items: draft.buckets?.[b.id] ?? [] }))
  ]);
  const isAdded = (id: string) => (draft.added ?? []).some((x) => x.id === id);
  const recommendedBucket = (id: string) => {
    const rec = question.recommended && typeof question.recommended === 'object' && !Array.isArray(question.recommended)
      ? (question.recommended as Record<string, unknown>) : {};
    const b = Object.entries(rec).find(([, v]) => Array.isArray(v) && v.includes(id))?.[0];
    return b ? question.buckets.find((x) => x.id === b)?.label : undefined;
  };

  function place(id: string, bucket: string, index?: number) {
    placeItem(draft, id, bucket === TRAY ? null : bucket, index);
    delete draft.delegated;
    selected = null;
  }

  function columnAt(x: number, y: number): HTMLElement | null {
    const hit = document.elementFromPoint?.(x, y) as HTMLElement | null;
    const col = hit?.closest<HTMLElement>('[data-bucket]') ?? null;
    return col && root?.contains(col) ? col : null;
  }

  function press(e: PointerEvent, id: string) {
    if (locked || e.button > 0 || (e.target as HTMLElement).closest('button, input')) return;
    endPending?.();
    const chip = e.currentTarget as HTMLElement;
    const startX = e.clientX;
    const startY = e.clientY;
    const pointerId = e.pointerId;
    const touchHold = e.pointerType === 'touch';
    let started = false;
    let holdTimer: ReturnType<typeof setTimeout> | null = null;

    const begin = () => {
      started = true;
      drag = { id, dx: 0, dy: 0, over: null };
      selected = null;
      try { chip.setPointerCapture(pointerId); } catch { /* the pointer is already gone */ }
      navigator.vibrate?.(8);
    };
    const onMove = (ev: PointerEvent) => {
      if (ev.pointerId !== pointerId) return;
      const moved = Math.hypot(ev.clientX - startX, ev.clientY - startY);
      if (!started) {
        if (touchHold) { if (moved > TOUCH_CANCEL_PX) finish(false); return; }
        if (moved < DRAG_SLOP_PX) return;
        begin();
      }
      ev.preventDefault();
      const col = columnAt(ev.clientX, ev.clientY);
      drag = { id, dx: ev.clientX - startX, dy: ev.clientY - startY, over: col?.dataset.bucket ?? null };
    };
    const finish = (commit: boolean, ev?: PointerEvent) => {
      if (holdTimer) clearTimeout(holdTimer);
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onUp);
      window.removeEventListener('pointercancel', onCancel);
      endPending = null;
      if (!started) {
        // A tap: pick the item up (or put it down again), to be placed by "Move here".
        if (commit) selected = selected === id ? null : id;
        return;
      }
      const target = drag?.over;
      drag = null;
      if (!commit || target === null || target === undefined || !ev) return;
      const col = root?.querySelector<HTMLElement>(`[data-bucket="${CSS.escape(target)}"]`);
      const mids = [...(col?.querySelectorAll<HTMLElement>('[data-item]') ?? [])]
        .filter((el) => el.dataset.item !== id)
        .map((el) => { const r = el.getBoundingClientRect(); return r.top + r.height / 2; });
      place(id, target, target === TRAY ? undefined : dropIndex(mids, ev.clientY));
    };
    const onUp = (ev: PointerEvent) => { if (ev.pointerId === pointerId) finish(true, ev); };
    const onCancel = (ev: PointerEvent) => { if (ev.pointerId === pointerId) finish(false); };
    window.addEventListener('pointermove', onMove, { passive: false });
    window.addEventListener('pointerup', onUp);
    window.addEventListener('pointercancel', onCancel);
    endPending = () => finish(false);
    if (touchHold) holdTimer = setTimeout(() => { holdTimer = null; begin(); }, TOUCH_HOLD_MS);
  }

  function keydown(e: KeyboardEvent, id: string, column: number) {
    if (locked) return;
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      selected = selected === id ? null : id;
      return;
    }
    if (!e.altKey || (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight')) return;
    e.preventDefault();
    const next = column + (e.key === 'ArrowLeft' ? -1 : 1);
    if (next < 0 || next >= columns.length) return;
    place(id, columns[next].id);
    const target = e.currentTarget as HTMLElement;
    requestAnimationFrame(() => root?.querySelector<HTMLElement>(`[data-item="${CSS.escape(id)}"]`)?.focus() ?? target.blur());
  }

  function add() {
    if (addItem(draft, addText, null) === null) return;
    addText = '';
  }

  $effect(() => () => endPending?.());
</script>

<div class="buckets" bind:this={root} style:--cols={columns.length}>
  {#each columns as col, c (col.id)}
    <div class="col" class:tray={col.id === TRAY} class:over={drag?.over === col.id} data-bucket={col.id}
      role="group" aria-label={col.label}>
      <div class="head">
        <span class="name">{col.label}</span>
        <span class="count">{col.items.length}</span>
        {#if selected && !col.items.includes(selected) && !locked}
          <button type="button" class="small here" onclick={() => place(selected!, col.id)}>Move here</button>
        {/if}
      </div>
      <div class="items">
        {#each col.items as id (id)}
          {@const rec = recommendedBucket(id)}
          <!-- Pressing it picks it up (aria-pressed); the column's "Move here" puts it down. -->
          <div class="item" class:selected={selected === id} class:dragging={drag?.id === id} data-item={id} tabindex="0"
            role="button" aria-pressed={selected === id}
            style:transform={drag?.id === id ? `translate(${drag.dx}px, ${drag.dy}px) scale(1.03)` : null}
            onpointerdown={(e) => press(e, id)} onkeydown={(e) => keydown(e, id, c)}>
            <span class="label">{itemLabel(question, draft, id)}</span>
            {#if isAdded(id)}<span class="tag">added</span>{:else if rec && col.id === TRAY}<span class="tag rec" title="Recommended bucket">{rec}?</span>{/if}
            {#if isAdded(id) && !locked}
              <button type="button" class="x" aria-label="Remove {itemLabel(question, draft, id)}"
                onclick={() => removeAdded(draft, id)}>×</button>
            {/if}
          </div>
        {:else}
          <div class="empty">{col.id === TRAY ? 'All sorted' : 'Drop items here'}</div>
        {/each}
      </div>
    </div>
  {/each}
</div>
{#if !locked && question.allowAdd !== false}
  <div class="add">
    <input type="text" placeholder="Add an item" maxlength="200" aria-label="Add an item to sort" bind:value={addText}
      onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); add(); } }} />
    <button type="button" class="small" disabled={(draft.added?.length ?? 0) >= MAX_ADDED} onclick={add}>Add</button>
  </div>
{/if}
<div class="hint">Drag items into a column, or tap one and then "Move here". Alt+←/→ moves the focused item.</div>

<style>
  .buckets {
    display: grid;
    gap: 6px;
    margin-top: 8px;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 140px), 1fr));
  }
  .col {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-primary);
    display: flex;
    flex-direction: column;
    min-height: 90px;
    transition: border-color 0.12s ease, background-color 0.12s ease;
  }
  .col.tray {
    border-style: dashed;
  }
  .col.over {
    border-color: var(--accent);
    background: color-mix(in srgb, var(--accent) 8%, var(--bg-primary));
  }
  .head {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 6px;
    border-bottom: 1px solid var(--border-color);
  }
  .name {
    font-weight: 600;
    flex: 1;
    min-width: 0;
  }
  .count {
    color: var(--fg-muted);
    font-variant-numeric: tabular-nums;
  }
  .items {
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 6px;
    flex: 1;
  }
  .item {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 6px 8px;
    min-height: 32px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    cursor: grab;
    touch-action: pan-y;
    -webkit-user-select: none;
    user-select: none;
  }
  .item:focus-visible {
    outline: 1px solid var(--accent);
  }
  .item.selected {
    border-color: var(--accent);
    box-shadow: inset 0 0 0 1px var(--accent);
  }
  .item.dragging {
    position: relative;
    z-index: 10;
    pointer-events: none;
    cursor: grabbing;
    box-shadow: 0 8px 22px rgba(0, 0, 0, 0.35), 0 0 0 1px var(--accent);
  }
  .label {
    flex: 1;
    min-width: 0;
  }
  .tag {
    font-size: calc(10 * var(--px));
    color: var(--fg-muted);
  }
  .tag.rec {
    color: var(--accent);
  }
  .x {
    border: none;
    background: none;
    color: var(--fg-muted);
    cursor: pointer;
    padding: 0 4px;
  }
  .empty {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
    padding: 6px 2px;
  }
  .add {
    display: flex;
    gap: 6px;
    margin-top: 6px;
  }
  .add input {
    flex: 1;
    min-width: 0;
  }
  .hint {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
    margin-top: 4px;
  }
  @media (prefers-reduced-motion: reduce) {
    .col {
      transition: none;
    }
  }
</style>
