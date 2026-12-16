<script lang="ts">
  /**
   * Sections you swipe between: a horizontal scroll-snap track, so the browser's own momentum and snap do the
   * gesture (nothing here interprets a drag), with a tab strip above that follows the scroll and scrolls to a tab on
   * tap. Each panel scrolls vertically on its own.
   */
  import type { Snippet } from 'svelte';
  import { tabAt } from '../swipe-tabs';

  interface Props {
    tabs: readonly { id: string; label: string }[];
    /** A panel's content, given its tab id and whether it is the one showing (all panels stay mounted). */
    panel: Snippet<[string, boolean]>;
    /** The tab shown first. */
    initial?: string;
    testid?: string;
  }

  let { tabs, panel, initial, testid = 'mobile-swipe-tabs' }: Props = $props();
  // svelte-ignore state_referenced_locally
  let active = $state(initial ?? tabs[0]?.id ?? '');
  let track = $state<HTMLElement | null>(null);

  /**
   * The tab a tap is scrolling to. On the way the track passes the tabs between, and first the one it leaves: none of
   * those is showing. Without this a tap showed the new tab, then the old one, then the new one again, and a panel that
   * acts on being left (the Messages tab lets go of what was read) acted in the middle. A finger on the track ends it.
   */
  let heading: string | null = null;

  function onScroll(): void {
    if (!track) return;
    const i = tabAt(track.scrollLeft, track.clientWidth, tabs.length);
    if (heading !== null && tabs[i]?.id !== heading) return;
    heading = null;
    if (tabs[i] && tabs[i].id !== active) active = tabs[i].id;
  }

  function go(id: string): void {
    active = id;
    const i = tabs.findIndex((t) => t.id === id);
    if (!track || i < 0) return;
    heading = tabAt(track.scrollLeft, track.clientWidth, tabs.length) === i ? null : id;
    if (typeof track.scrollTo === 'function') track.scrollTo({ left: i * track.clientWidth, behavior: 'smooth' });
    else track.scrollLeft = i * track.clientWidth;
  }

  $effect(() => {
    // The first tab named shows first, without an animation.
    if (!track || !initial) return;
    const i = tabs.findIndex((t) => t.id === initial);
    if (i > 0) track.scrollLeft = i * track.clientWidth;
  });
</script>

<div class="tabs" role="tablist" data-testid={testid}>
  {#each tabs as t (t.id)}
    <button type="button" role="tab" class="tab" aria-selected={active === t.id} data-tab={t.id}
      data-testid="{testid}-tab" onclick={() => go(t.id)}>{t.label}</button>
  {/each}
</div>
<div class="track" bind:this={track} onscroll={onScroll} ontouchstart={() => { heading = null; }} onwheel={() => { heading = null; }} data-testid="{testid}-track">
  {#each tabs as t (t.id)}
    <div class="panel" role="tabpanel" aria-label={t.label} data-panel={t.id} inert={active !== t.id || undefined}>
      {@render panel(t.id, active === t.id)}
    </div>
  {/each}
</div>

<style>
  .tabs {
    display: flex;
    gap: 4px;
    padding: 0 calc(12px + env(safe-area-inset-right)) 8px calc(12px + env(safe-area-inset-left));
    flex: none;
    overflow-x: auto;
    scrollbar-width: none;
  }

  .tab {
    flex: 1 0 auto;
    min-height: 44px;
    padding: 0 14px;
    border: none;
    border-bottom: 3px solid transparent;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-weight: 600;
  }

  .tab[aria-selected='true'] {
    color: var(--text-primary);
    border-bottom-color: var(--accent, var(--intent-info));
  }

  .track {
    flex: 1;
    min-height: 0;
    display: flex;
    overflow-x: auto;
    overflow-y: hidden;
    scroll-snap-type: x mandatory;
    overscroll-behavior-x: contain;
    scrollbar-width: none;
    -webkit-overflow-scrolling: touch;
  }

  .track::-webkit-scrollbar {
    display: none;
  }

  .panel {
    flex: 0 0 100%;
    min-width: 0;
    scroll-snap-align: start;
    scroll-snap-stop: always;
    overflow-y: auto;
    overscroll-behavior-y: contain;
    -webkit-overflow-scrolling: touch;
    padding: 4px calc(12px + env(safe-area-inset-right)) 24px calc(12px + env(safe-area-inset-left));
    display: flex;
    flex-direction: column;
    gap: 10px;
  }
</style>
