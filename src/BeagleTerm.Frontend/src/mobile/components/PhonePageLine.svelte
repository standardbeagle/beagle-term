<script lang="ts">
  /** Which computer's localhost page this phone has open (`phone-page.svelte.ts`), and its Close. Shown for as long as it is open. */
  import { phonePage, type PhonePage } from '../phone-page.svelte';

  let { pages = phonePage }: { pages?: PhonePage } = $props();
</script>

{#if pages.page}
  <div class="line" data-testid="phone-page">
    <span class="text" role="status">
      <span data-testid="phone-page-name">localhost:{pages.page.port} on {pages.page.computer}</span>
      {#if pages.problem}<span class="more" data-testid="phone-page-problem">{pages.problem}</span>{/if}
      {#if pages.earlier}
        <span class="more" data-testid="phone-page-earlier">localhost:{pages.earlier.port} on {pages.earlier.computer} was closed. Close its tab too.</span>
      {/if}
      {#if pages.link}
        <span class="more">No new tab? <a href={pages.link} target="_blank" rel="noopener noreferrer" data-testid="phone-page-link">Open the page</a></span>
      {/if}
    </span>
    <button type="button" data-panel-close onclick={() => void pages.close()} aria-label="Close the page of localhost:{pages.page.port}" data-testid="phone-page-close">Close</button>
  </div>
{/if}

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
</style>
