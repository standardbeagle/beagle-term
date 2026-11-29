<script lang="ts">
  /**
   * The outermost boundary. App's own effects, and any region App does not isolate, fail HERE
   * rather than out of every `flushSync()` in the stores (see IsolatedRegion.svelte for why that
   * froze the window silently). A failure this high has no part of the window left to keep, so it
   * says so and offers a reload — a window that visibly needs a reload is better than one that takes
   * clicks and draws nothing. The session server holds every session, so a reload loses nothing.
   */
  import App from './App.svelte';
  import { recordDiagnostic } from '$lib/utils/client-diagnostics';

  function handleError(error: unknown) {
    recordDiagnostic('render', '[window]', error);
  }
</script>

<svelte:boundary onerror={handleError}>
  <App />
  {#snippet failed(error)}
    <div class="window-failed" role="alert" data-testid="window-failed">
      <h1>The window hit an error and stopped drawing.</h1>
      <p>Your terminals and agents are still running in the session server. Reloading the window reattaches them.</p>
      <pre>{error instanceof Error ? error.message : String(error)}</pre>
      <button type="button" onclick={() => location.reload()}>Reload window</button>
    </div>
  {/snippet}
</svelte:boundary>

<style>
  .window-failed {
    max-width: 640px;
    margin: 15vh auto 0;
    padding: 16px 20px;
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    background-color: var(--bg-primary);
    color: var(--fg-primary);
  }

  h1 {
    margin: 0 0 8px;
    font-size: 1.1em;
    color: var(--intent-error);
  }

  pre {
    max-height: 120px;
    overflow: auto;
    white-space: pre-wrap;
    word-break: break-all;
    color: var(--fg-muted);
  }

  button {
    padding: 4px 14px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-primary);
    cursor: pointer;
  }
</style>
