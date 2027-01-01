<script lang="ts">
  /** What the Inbox watches: the desktops open here, and how many are closed. */
  import { desktopStore } from '$lib/stores/desktop.svelte';

  let { onDesktops }: { onDesktops: () => void } = $props();

  const closed = $derived(desktopStore.detachedDesktops.length);
</script>

<div class="scope-line" data-testid="inbox-scope">
  {#if closed > 0}
    <!-- What needs the user comes from every desktop; what ended and what works, only from those open here. -->
    <span class="scope-long">What ended and what works: open desktops only, {closed} closed</span>
    <span class="scope-short">Open desktops only, {closed} closed</span>
    <button type="button" class="scope-view" onclick={onDesktops}>View</button>
  {:else}
    <span class="scope-long">Watching the desktops open here</span>
    <span class="scope-short">Open desktops</span>
  {/if}
</div>

<style>
  .scope-line {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 4px 10px;
    border-top: 1px solid var(--border);
    font-size: var(--fs-meta);
    color: var(--text-muted);
    container-type: inline-size;
    white-space: nowrap;
    overflow: hidden;
  }

  .scope-short {
    display: none;
  }

  @container (max-width: 230px) {
    .scope-long { display: none; }
    .scope-short { display: inline; }
  }

  .scope-view {
    margin-left: auto;
    padding: 0 6px;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
    text-decoration: underline;
  }

  .scope-view:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
