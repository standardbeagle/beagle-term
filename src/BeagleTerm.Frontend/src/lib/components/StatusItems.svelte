<script lang="ts">
  /**
   * The user's status-bar items (docs/features/status-items.md): what terminals pushed with `bctl status set` and
   * what the commands configured in Settings → Add-ons printed, from every connected host. They share the space the
   * bar has left: each shortens with an ellipsis (the whole text is in its tooltip), and what does not fit goes behind
   * a "+N" menu. The daemon decided each item's text, tone and what a click does; this renders and carries it out.
   */
  import { onDestroy, onMount } from 'svelte';
  import { statusItemsStore } from '$lib/stores/status-items.svelte';
  import { clickStatusItem, wireStatusItems } from '$lib/stores/status-items-wiring';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import StatusCard from './StatusCard.svelte';
  import {
    itemDisplay, itemsThatFit, meterFraction, segmentClick, segmentTitle,
    type HostedStatusItem, type StatusCard as Card, type StatusSegment
  } from '$lib/utils/status-items';

  interface Props {
    /** Test seam: the items, instead of the store's. */
    items?: HostedStatusItem[];
    manyHosts?: boolean;
    onItemClick?: (item: HostedStatusItem) => Promise<string | null>;
    /** Test seam: the width the items have, instead of the measured one. */
    width?: number;
  }

  let { items: given, manyHosts: givenMany, onItemClick = clickStatusItem, width: givenWidth }: Props = $props();

  const items = $derived(given ?? statusItemsStore.items);
  const withHost = $derived(givenMany ?? statusItemsStore.manyHosts);

  let container: HTMLElement | undefined = $state();
  let measured = $state(Number.POSITIVE_INFINITY);
  const width = $derived(givenWidth ?? measured);
  let menuOpen = $state(false);

  const fit = $derived(itemsThatFit(items.length, width));
  const shown = $derived(items.slice(0, fit));
  const hidden = $derived(items.slice(fit));
  const MAX_ITEM_PX = 320;
  /** The room each shown item has, so a rich item can choose its long or short text. */
  const room = $derived(Number.isFinite(width) && fit > 0
    ? Math.min(MAX_ITEM_PX, (width - (hidden.length > 0 ? 36 : 0)) / fit)
    : undefined);

  // The structured tooltip of the item (or segment) under the pointer or focus.
  const cardId = `status-card-${Math.random().toString(36).slice(2, 8)}`;
  let open: { card: Card; anchor: { top: number; left: number; right: number; bottom: number }; uid: string } | null = $state(null);
  let openTimer: ReturnType<typeof setTimeout> | null = null;
  const CARD_DELAY_MS = 350;

  function showCard(uid: string, card: Card | undefined, el: HTMLElement, at = CARD_DELAY_MS) {
    if (openTimer) clearTimeout(openTimer);
    openTimer = null;
    if (!card) { open = null; return; }
    const r = el.getBoundingClientRect();
    const go = () => { open = { card, anchor: { top: r.top, left: r.left, right: r.right, bottom: r.bottom }, uid }; };
    if (at <= 0 || open) go();
    else openTimer = setTimeout(go, at);
  }

  function hideCard() {
    if (openTimer) clearTimeout(openTimer);
    openTimer = null;
    open = null;
  }

  /** A segment's card: its own title under its text when it has one, else the item's card. */
  function segmentCard(item: HostedStatusItem, seg: StatusSegment, itemCard: Card | undefined): Card | undefined {
    if (!itemCard) return undefined;
    if (!seg.title) return itemCard;
    return { lead: seg.text, sections: [{ heading: null, rows: [], note: seg.title }], running: false,
      click: segmentTitle(item, { ...seg, title: null }) };
  }

  let unwire: (() => void) | null = null;
  let observer: ResizeObserver | null = null;

  onMount(() => {
    if (!given) unwire = wireStatusItems();
    if (container && typeof ResizeObserver !== 'undefined') {
      observer = new ResizeObserver((entries) => {
        const w = entries[0]?.contentRect.width;
        if (typeof w === 'number' && w > 0) measured = w;
      });
      observer.observe(container);
    }
  });

  onDestroy(() => {
    if (openTimer) clearTimeout(openTimer);
    unwire?.();
    observer?.disconnect();
  });

  async function press(item: HostedStatusItem) {
    menuOpen = false;
    hideCard();
    const problem = await onItemClick(item);
    if (problem) notificationStore.showToast('Status item', problem, 'info');
  }

  function onWindowPointer(event: PointerEvent) {
    if (!menuOpen) return;
    const target = event.target as Node | null;
    if (target && container?.contains(target)) return;
    menuOpen = false;
  }

  function onItemKey(event: KeyboardEvent) {
    if (event.key === 'Escape' && open) {
      event.stopPropagation();
      hideCard();
    }
  }

  function onMenuKey(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      event.stopPropagation();
      menuOpen = false;
    }
  }
</script>

<svelte:window onpointerdown={onWindowPointer} />

<div class="status-items" bind:this={container} data-testid="status-items">
  {#snippet decor(icon: string | null | undefined, meter: { value: number; max: number } | null | undefined, label: string)}
    {#if icon}<span class="status-icon" aria-hidden="true">{icon}</span>{/if}
    {#if meter}
      <span class="status-meter" role="meter" aria-valuemin="0" aria-valuemax={meter.max} aria-valuenow={meter.value}
        aria-label={label}><span class="fill" style:width="{meterFraction(meter) * 100}%"></span></span>
    {/if}
  {/snippet}
  {#each shown as item (item.uid)}
    {@const d = itemDisplay(item, withHost, room)}
    {@const segments = item.rich?.segments ?? []}
    {#if segments.length > 0}
      <div
        class="status-item segmented tone-{item.tone ?? 'none'}"
        role="group"
        aria-label={d.label}
        aria-describedby={open?.uid === item.uid ? cardId : undefined}
        data-testid="status-item-segmented"
      >
        {#if d.prefix}<span class="status-host">{d.prefix}</span>{/if}
        {@render decor(item.rich?.icon, item.rich?.meter, d.label)}
        {#each segments as seg, i (i)}
          {@const sc = segmentCard(item, seg, d.card)}
          <button
            type="button"
            class="segment tone-{seg.tone ?? 'none'}"
            data-testid="status-segment"
            title={sc ? undefined : segmentTitle(item, seg)}
            aria-label={`${seg.text}${seg.title ? ` — ${seg.title}` : ''}`}
            onclick={() => press(segmentClick(item, seg))}
            onpointerenter={(e) => showCard(item.uid, sc, e.currentTarget)}
            onpointerleave={hideCard}
            onfocus={(e) => showCard(item.uid, sc, e.currentTarget, 0)}
            onblur={hideCard}
            onkeydown={onItemKey}
          >
            {#if seg.tone}<span class="run-dot still" aria-hidden="true"></span>{/if}
            {@render decor(seg.icon, seg.meter, seg.text)}
            <span class="status-text">{seg.text}</span>
          </button>
        {/each}
      </div>
    {:else}
      <button
        type="button"
        class="status-item tone-{item.tone ?? 'none'}"
        class:running={item.running}
        title={d.title || undefined}
        aria-label={d.label}
        aria-describedby={open?.uid === item.uid ? cardId : undefined}
        onclick={() => press(item)}
        onpointerenter={(e) => showCard(item.uid, d.card, e.currentTarget)}
        onpointerleave={hideCard}
        onfocus={(e) => showCard(item.uid, d.card, e.currentTarget, 0)}
        onblur={hideCard}
        onkeydown={onItemKey}
      >
        <!-- The tone is a 6 px dot, never the text's colour: green text means "done" and nothing else (Decision 4). -->
        {#if item.running || item.tone}<span class="run-dot" class:still={!item.running} aria-hidden="true"></span>{/if}
        {@render decor(item.rich?.icon, item.rich?.meter, d.label)}
        <span class="status-text">{d.text}</span>
      </button>
    {/if}
  {/each}
  {#if open}<StatusCard id={cardId} card={open.card} anchor={open.anchor} />{/if}
  {#if hidden.length > 0}
    <div class="overflow">
      <button
        type="button"
        class="status-more"
        aria-haspopup="menu"
        aria-expanded={menuOpen}
        title={`${hidden.length} more status item${hidden.length === 1 ? '' : 's'}`}
        onclick={() => (menuOpen = !menuOpen)}
      >+{hidden.length}</button>
      {#if menuOpen}
        <!-- svelte-ignore a11y_interactive_supports_focus -->
        <div class="status-menu" role="menu" tabindex="-1" onkeydown={onMenuKey}>
          {#each hidden as item (item.uid)}
            {@const d = itemDisplay(item, withHost, MAX_ITEM_PX * 2)}
            <button type="button" role="menuitem" class="menu-item tone-{item.tone ?? 'none'}" title={d.label} onclick={() => press(item)}>
              {#if item.running}<span class="run-dot" aria-hidden="true"></span>{/if}
              <span class="status-text">{d.text}</span>
            </button>
          {/each}
        </div>
      {/if}
    </div>
  {/if}
</div>

<style>
  .status-items {
    /* Takes the room the bar has left, so its width never depends on its own items (the fit is measured from it). */
    flex: 1 1 0;
    min-width: 0;
    display: flex;
    align-items: center;
    justify-content: flex-end;
    gap: 4px;
    margin: 0 var(--spacing-sm);
  }

  .status-item,
  .status-more,
  .menu-item {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 6px;
    border: none;
    border-radius: 3px;
    background-color: transparent;
    color: var(--fg-secondary);
    font-size: inherit;
    font-family: inherit;
    cursor: pointer;
    transition: background-color 0.15s ease;
  }

  .status-item {
    flex: 0 1 auto;
    min-width: 48px;
    max-width: 320px;
  }

  .status-item.segmented {
    gap: 0;
    padding: 0 2px;
    cursor: default;
    overflow: hidden;
  }

  .segment {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    min-width: 0;
    padding: 2px 5px;
    border: none;
    border-radius: 3px;
    background: transparent;
    color: inherit;
    font: inherit;
    cursor: pointer;
  }

  .segment:hover {
    background-color: var(--bg-tertiary, var(--bg-primary));
  }

  .segment + .segment {
    border-left: 1px solid color-mix(in srgb, var(--border-color) 70%, transparent);
    border-radius: 0 3px 3px 0;
  }

  .status-host {
    padding: 0 4px;
    color: var(--fg-muted);
    white-space: nowrap;
  }

  .status-icon {
    flex-shrink: 0;
    line-height: 1;
  }

  .status-meter {
    flex-shrink: 0;
    width: 24px;
    height: 5px;
    border-radius: 3px;
    background: color-mix(in srgb, var(--fg-muted) 30%, transparent);
    overflow: hidden;
  }

  .status-meter .fill {
    display: block;
    height: 100%;
    background: var(--dot, var(--fg-secondary));
  }

  .status-more {
    flex-shrink: 0;
    color: var(--fg-muted);
  }

  .status-item:hover,
  .status-more:hover,
  .menu-item:hover {
    background-color: var(--bg-secondary);
  }

  .status-text {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .tone-ok { --dot: var(--intent-success); }
  .tone-warn { --dot: var(--intent-warning); }
  .tone-bad { --dot: var(--intent-error); }
  .tone-info { --dot: var(--intent-info); }
  .menu-item.tone-ok { color: var(--fg-secondary); }
  /* Still, running or not: the item's own text says what runs, and a pulse in the status bar beside the rings read as
     "needs you". Running is a ring (hollow), a settled tone a disc, so the two differ without motion or colour. */
  .run-dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
    background-color: var(--dot, currentColor);
  }

  .run-dot:not(.still) {
    background-color: transparent;
    box-shadow: inset 0 0 0 1.5px var(--dot, currentColor);
  }

  .overflow {
    position: relative;
    flex-shrink: 0;
  }

  .status-menu {
    position: absolute;
    bottom: calc(100% + 4px);
    right: 0;
    /* Over the toasts, as the ⋯ menu beside it (WindowStatusBar.svelte). */
    z-index: 10001;
    display: flex;
    flex-direction: column;
    min-width: 200px;
    max-width: 420px;
    max-height: 60vh;
    overflow-y: auto;
    padding: 4px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.3);
  }

  .menu-item {
    width: 100%;
    justify-content: flex-start;
    text-align: left;
  }
</style>
