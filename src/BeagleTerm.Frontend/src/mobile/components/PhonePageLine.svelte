<script lang="ts">
  /** Which computers' localhost pages this phone has open (`phone-page.svelte.ts`), Close for each, and another try for one that did not load. Shown for as long as they are open. */
  import { phonePage, type PhonePage } from '../phone-page.svelte';

  let { pages = phonePage }: { pages?: PhonePage } = $props();
</script>

{#each pages.open as page (page.id)}
  <div class="line" data-testid="phone-page">
    <span class="text" role="status">
      <span data-testid="phone-page-name">localhost:{page.port} on {page.computer}</span>
      {#if pages.problem?.id === page.id}<span class="more" data-testid="phone-page-problem">{pages.problem.text}</span>{/if}
      {#if pages.lost.includes(page.id)}
        <span class="more">It did not load. <button type="button" class="again" onclick={() => void pages.openAgain(page.id)} data-testid="phone-page-again">Open it again</button></span>
      {:else if pages.link?.id === page.id}
        <span class="more">No new tab? <a href={pages.link.url} target="_blank" rel="noopener noreferrer" data-testid="phone-page-link">Open the page</a></span>
      {/if}
    </span>
    <button type="button" data-panel-close onclick={() => void pages.close(page.id)} aria-label="Close the page of localhost:{page.port} on {page.computer}" data-testid="phone-page-close">Close</button>
  </div>
{/each}

<style>
  .line {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 0 calc(8px + env(safe-area-inset-right)) 0 calc(16px + env(safe-area-inset-left));
    border-bottom: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font-size: 14px;
  }

  .text {
    flex: 1;
    min-width: 0;
    padding: 8px 0;
    overflow-wrap: anywhere;
  }

  .more {
    display: block;
    margin-top: 2px;
    font-size: 13px;
    color: var(--text-muted);
  }

  a {
    display: inline-block;
    padding: 6px 0;
    color: var(--accent);
  }

  button {
    flex: none;
    min-width: 44px;
    min-height: 44px;
    padding: 0 12px;
    border: none;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
  }

  .again {
    padding: 0 8px;
  }
</style>
