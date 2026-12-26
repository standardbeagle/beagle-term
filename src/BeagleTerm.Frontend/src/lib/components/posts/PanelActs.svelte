<script lang="ts">
  /**
   * The one row of buttons under what the panel shows (ActRow): a live surface's own, the answer, and what puts the item away.
   * It is outside what scrolls, so it is on screen however long the page above it is; and notifications keep clear of it.
   */
  import type { Snippet } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import SurfaceButtons, { type SurfaceButtonsCard } from '$lib/components/surfaces/SurfaceButtons.svelte';
  import ActRow from './ActRow.svelte';

  interface Props {
    /** The surface card above, whose buttons are drawn here and not under its page. */
    card?: SurfaceButtonsCard | null;
    children?: Snippet;
  }

  let { card = null, children }: Props = $props();
  const appActs = $derived(card?.appActs?.() ?? null);
</script>

<div class="stays" data-testid="panel-acts" use:keepClear>
  <ActRow>
    {@render appActs?.()}
    {#if card}<SurfaceButtons {card} />{/if}
    {@render children?.()}
  </ActRow>
</div>

<style>
  .stays {
    flex: none;
    /* In a panel too low to hold its rows, all of the item scrolls: the buttons still stay. */
    position: sticky;
    bottom: 0;
    z-index: 1;
    background: var(--surface-base);
  }
</style>
