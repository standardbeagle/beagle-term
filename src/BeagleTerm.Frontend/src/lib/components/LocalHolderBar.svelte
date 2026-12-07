<script lang="ts">
  /**
   * The window's header line for a local session server it will not use (`local-holder.svelte.ts`): an elevated or
   * unidentifiable daemon holds this computer's socket. Says which process and where, and offers the one way out.
   */
  import { localHolder, describeLocalHolder } from '$lib/stores/local-holder.svelte';

  const h = $derived(localHolder.holder);
</script>

{#if h}
  <div class="holder-bar" role="alert" data-testid="local-holder-bar">
    <span class="icon" aria-hidden="true">!</span>
    <span class="summary">{describeLocalHolder(h)}</span>
    <button
      type="button"
      class="primary"
      data-testid="local-holder-stop"
      disabled={localHolder.stopping}
      aria-busy={localHolder.stopping}
      title="Ask that session server to shut down (a kill if it does not), then start this window's own. Work running in it ends."
      onclick={() => void localHolder.stopAndStartFresh()}
    >{localHolder.stopping ? 'Stopping…' : 'Stop it and start fresh'}</button>
    {#if localHolder.error}
      <span class="error" data-testid="local-holder-error">{localHolder.error}</span>
    {/if}
  </div>
{/if}

<style>
  .holder-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 4px 10px;
    border-bottom: 1px solid var(--border);
    background: color-mix(in srgb, var(--intent-error) 12%, var(--surface-raised));
    color: var(--text-primary);
    font-size: var(--fs-meta, 0.85em);
  }

  .icon {
    font-weight: 700;
    color: var(--intent-error);
  }

  .summary {
    flex: 1;
    min-width: 0;
  }

  .error {
    flex-basis: 100%;
    color: var(--intent-error);
  }

  button {
    font: inherit;
    padding: 1px 10px;
    border-radius: 4px;
    border: 1px solid transparent;
    background: var(--accent);
    color: var(--on-accent);
    cursor: pointer;
  }

  button:disabled {
    cursor: progress;
    opacity: 0.8;
  }

  button:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
