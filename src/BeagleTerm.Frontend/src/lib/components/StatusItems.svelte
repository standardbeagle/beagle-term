<script lang="ts">
  /**
   * The user's status-bar items (docs/features/status-items.md): what terminals pushed with `bctl status set` and
   * what the commands configured in Settings → Status bar printed, from every connected host. They share the space the
   * bar has left: each shortens with an ellipsis (the whole text is in its tooltip), and what does not fit goes behind
   * a "+N" menu. The daemon decided each item's text, tone and what a click does; this renders and carries it out.
   */
  import { onDestroy, onMount } from 'svelte';
  import { statusItemsStore } from '$lib/stores/status-items.svelte';
  import { clickStatusItem, wireStatusItems } from '$lib/stores/status-items-wiring';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { itemDisplay, itemsThatFit, type HostedStatusItem } from '$lib/utils/status-items';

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
    unwire?.();
    observer?.disconnect();
  });

  async function press(item: HostedStatusItem) {
    menuOpen = false;
    const problem = await onItemClick(item);
    if (problem) notificationStore.showToast('Status item', problem, 'info');
  }

  function onWindowPointer(event: PointerEvent) {
    if (!menuOpen) return;
    const target = event.target as Node | null;
    if (target && container?.contains(target)) return;
    menuOpen = false;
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
  {#each shown as item (item.uid)}
    {@const d = itemDisplay(item, withHost)}
    <button
      type="button"
      class="status-item tone-{item.tone ?? 'none'}"
      class:running={item.running}
      title={d.title}
      aria-label={d.title}
      onclick={() => press(item)}
    >
      <!-- The tone is a 6 px dot, never the text's colour: green text means "done" and nothing else (Decision 4). -->
      {#if item.running || item.tone}<span class="run-dot" class:still={!item.running} aria-hidden="true"></span>{/if}
      <span class="status-text">{d.text}</span>
    </button>
  {/each}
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
            {@const d = itemDisplay(item, withHost)}
            <button type="button" role="menuitem" class="menu-item tone-{item.tone ?? 'none'}" title={d.title} onclick={() => press(item)}>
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
    max-width: 260px;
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

  .tone-ok .run-dot { --dot: var(--intent-success); }
  .tone-warn .run-dot { --dot: var(--intent-warning); }
  .tone-bad .run-dot { --dot: var(--intent-error); }
  .tone-info .run-dot { --dot: var(--intent-info); }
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
    z-index: 50;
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
