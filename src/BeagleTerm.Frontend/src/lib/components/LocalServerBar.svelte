<script lang="ts">
  /**
   * The window's header line while this computer's session server is not there. It comes back by itself within a second
   * or two, which is not worth a word; what is said is that it takes longer (so a silent terminal is explained), and
   * that it did not come back, with the one thing to press. A tab on this computer has no reconnect banner of its own:
   * that one is about a remote host.
   *
   * What stops it from starting, when the server says so, comes first: it is the one thing the user can clear.
   *
   * And one that is there and does not answer (`local-server.svelte.ts`): what still runs, what a restart ends, and
   * the button. It says both because the press costs something.
   */
  import { connectionStore, LOCAL_CONNECTION_KEY } from '$lib/stores/connection.svelte';
  import { localHolder } from '$lib/stores/local-holder.svelte';
  import { localServer } from '$lib/stores/local-server.svelte';
  import { tryRequest } from '$lib/stores/rpc';

  /** Shorter than this and the user has seen nothing. */
  const SAY_AFTER_MS = 4_000;
  /** A server that has been starting this long may be stuck: the user is offered another. Never done for them. */
  const OFFER_RESTART_MS = 60_000;

  const starting = $derived(localServer.startingMs ?? 0);
  const took = (ms: number) => {
    const s = Math.floor(ms / 1000);
    return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min ${s % 60} s`;
  };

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
  {#if localServer.problem}
    <div class="server-bar failed" role="alert" data-testid="local-server-bar">
      <span class="icon" aria-hidden="true">!</span>
      <span class="summary">
        {localServer.problem}
        {#if localServer.startingMs !== null}BeagleTerm goes on by itself once that is done.{/if}
        {#if localServer.keepsTerminals}Programs in your terminals keep running.{/if}
      </span>
      {#if localServer.startingMs === null}
        <button type="button" disabled={asking} aria-busy={asking} data-testid="local-server-start" onclick={() => void startAgain()}>
          {asking ? 'Starting…' : 'Try again'}
        </button>
      {/if}
    </div>
  {:else if starting >= SAY_AFTER_MS}
    <div class="server-bar" role="status" data-testid="local-server-bar">
      <span class="summary">
        BeagleTerm's background process is starting: <span class="took" aria-live="off" data-testid="local-server-starting">{took(starting)}</span> so far.
        {#if starting >= OFFER_RESTART_MS}
          If it is stuck, restart it. {localServer.keepsTerminals
            ? 'That ends only the process that is starting. Programs in your terminals keep running.'
            : 'That ends only the process that is starting, which holds no terminals yet.'}
        {:else if localServer.keepsTerminals}
          Programs in your terminals keep running.
        {/if}
        {#if localServer.error}<span class="error" data-testid="local-server-error">{localServer.error}</span>{/if}
      </span>
      {#if starting >= OFFER_RESTART_MS}
        <button type="button" disabled={localServer.restarting} aria-busy={localServer.restarting}
          data-testid="local-server-restart" onclick={() => void localServer.restart()}>
          {localServer.restarting ? 'Restarting…' : 'Restart it'}
        </button>
      {/if}
    </div>
  {:else if cs?.state === 'failed'}
    <div class="server-bar failed" role="alert" data-testid="local-server-bar">
      <span class="icon" aria-hidden="true">!</span>
      <span class="summary">{cs.error || "BeagleTerm's background process on this computer did not start."}</span>
      <button type="button" disabled={asking} aria-busy={asking} data-testid="local-server-start" onclick={() => void startAgain()}>
        {asking ? 'Starting…' : 'Start it again'}
      </button>
    </div>
  {:else if localServer.notAnswering && !coming}
    <div class="server-bar failed" role="alert" data-testid="local-server-bar">
      <span class="icon" aria-hidden="true">!</span>
      <span class="summary">
        BeagleTerm's background process isn't answering.
        {localServer.keepsTerminals
          ? 'Programs in your terminals are still running, and keep running if you restart it. PowerShell tabs lose their variables, and agent chats stop.'
          : 'Restarting it ends your terminals, PowerShell tabs and agent chats.'}
        {#if localServer.error}<span class="error" data-testid="local-server-error">{localServer.error}</span>{/if}
      </span>
      <button type="button" disabled={localServer.restarting} aria-busy={localServer.restarting}
        data-testid="local-server-restart" onclick={() => void localServer.restart()}>
        {localServer.restarting ? 'Restarting…' : 'Restart it'}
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

  .error {
    color: var(--intent-error);
  }

  .took {
    font-variant-numeric: tabular-nums;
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
