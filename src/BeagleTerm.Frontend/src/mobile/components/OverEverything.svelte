<script lang="ts">
  /**
   * Holds a sheet over everything, a page read in the whole screen too: that one is in the browser's top layer, above any z-index.
   * A program's page chooses where its link is and what it says, so the second tap of a double tap must not press what comes up there:
   * the sheet takes no tap for a moment. Escape closes the sheet alone, not the ones below it.
   */
  import { onMount, type Snippet } from 'svelte';
  import { HOLD_MS } from '$lib/utils/question-hold.svelte';

  let { onclose, children }: { onclose: () => void; children: Snippet } = $props();

  let holding = $state(true);
  // Before the sheet is there and takes the focus.
  const opener = document.activeElement;

  function topLayer(node: HTMLElement) {
    node.setAttribute('popover', 'manual');
    node.showPopover?.();
  }

  onMount(() => {
    const timer = setTimeout(() => (holding = false), HOLD_MS);
    return () => {
      clearTimeout(timer);
      // A page that was replaced meanwhile has another frame: its reader's Back button then.
      const to = opener?.isConnected ? opener : document.querySelector('[data-testid="page-full"][aria-pressed="true"]');
      if (to instanceof HTMLElement) to.focus({ preventScroll: true });
    };
  });

  function onkeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape') return;
    e.preventDefault();
    e.stopImmediatePropagation();
    onclose();
  }
</script>

<svelte:window onkeydowncapture={onkeydown} />

<div class="over" use:topLayer>
  {@render children()}
  {#if holding}<div class="shield" data-testid="sheet-shield"></div>{/if}
</div>

<style>
  /* Without the look a browser gives a popover. */
  .over {
    position: fixed;
    inset: 0;
    z-index: 25;
    width: auto;
    height: auto;
    margin: 0;
    padding: 0;
    border: none;
    overflow: visible;
    background: transparent;
    color: inherit;
  }
  .shield {
    position: fixed;
    inset: 0;
    z-index: 26;
  }
</style>
