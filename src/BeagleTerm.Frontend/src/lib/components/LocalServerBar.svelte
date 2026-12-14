<script lang="ts">
  /**
   * The window's header line while this computer's session server is not there. It comes back by itself within a second
   * or two, which is not worth a word; what is said is that it takes longer (so a silent terminal is explained), and
   * that it did not come back, with the one thing to press. A tab on this computer has no reconnect banner of its own:
   * that one is about a remote host.
   */
  import { connectionStore, LOCAL_CONNECTION_KEY } from '$lib/stores/connection.svelte';
  import { localHolder } from '$lib/stores/local-holder.svelte';
  import { tryRequest } from '$lib/stores/rpc';

  /** Shorter than this and the user has seen nothing. */
  const SAY_AFTER_MS = 4_000;

  const cs = $derived(connectionStore.getConnectionState(LOCAL_CONNECTION_KEY));
  const coming = $derived(cs?.state === 'reconnecting' || cs?.state === 'connecting');
  let late = $state(false);
  let asking = $state(false);

  $effect(() => {
    if (!coming) {
      late = false;
      return;
    }
    const timer = setTimeout(() => (late = true), SAY_AFTER_MS);
    return () => clearTimeout(timer);
  });

  async function startAgain() {
    if (asking) return;
    asking = true;
    // The outcome arrives as connection state, which is what this bar shows.
    await tryRequest('connection:reconnect', { connectionKey: LOCAL_CONNECTION_KEY });
    asking = false;
  }
</script>

<!-- A server the window will not use has its own line, with its own way out. -->
{#if !localHolder.holder}
  {#if cs?.state === 'failed'}
    <div class="server-bar failed" role="alert" data-testid="local-server-bar">
      <span class="icon" aria-hidden="true">!</span>
      <span class="summary">{cs.error || "BeagleTerm's background process on this computer did not start."}</span>
      <button type="button" disabled={asking} aria-busy={asking} data-testid="local-server-start" onclick={() => void startAgain()}>
        {asking ? 'Starting…' : 'Start it again'}
      </button>
    </div>
  {:else if coming && late}
    <div class="server-bar" role="status" data-testid="local-server-bar">
      <span class="summary">Restarting BeagleTerm's background process. Your terminals reconnect when it is back.</span>
    </div>
  {/if}
{/if}

<style>
  .server-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 4px 10px;
    border-bottom: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font-size: var(--fs-meta, 0.85em);
  }

  .server-bar.failed {
    background: color-mix(in srgb, var(--intent-error) 12%, var(--surface-raised));
  }

  .icon {
    font-weight: 700;
    color: var(--intent-error);
  }

  .summary {
    flex: 1;
    min-width: 0;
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
