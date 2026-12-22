<script lang="ts">
  /** "Re-optimize my keys": what would move, and nothing moves until the user says so. */
  import { onMount } from 'svelte';
  import { leaderStore } from '$lib/stores/leader.svelte';

  const moves = $derived(leaderStore.proposal?.moves ?? []);

  let dialog: HTMLElement | undefined = $state();

  onMount(() => {
    const before = document.activeElement as HTMLElement | null;
    dialog?.focus();
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      event.stopPropagation();
      leaderStore.closeReoptimize();
    };
    window.addEventListener('keydown', onKey, { capture: true });
    return () => {
      window.removeEventListener('keydown', onKey, { capture: true });
      if (before?.isConnected) before.focus();
    };
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="scrim" onclick={(e) => { if (e.target === e.currentTarget) leaderStore.closeReoptimize(); }}>
  <div class="card" role="dialog" aria-modal="true" aria-labelledby="leader-reoptimize-title" tabindex="-1"
    data-testid="leader-reoptimize" bind:this={dialog}>
    <header>
      <h2 id="leader-reoptimize-title">Re-optimize my keys</h2>
      <button type="button" class="close" data-panel-close aria-label="Close without changing keys" title="Close (Esc)"
        onclick={() => leaderStore.closeReoptimize()}>×</button>
    </header>
    {#if moves.length === 0}
      <p>Your keys already fit how you use them. Nothing would move.</p>
    {:else}
      <p>From what you use most, {moves.length} {moves.length === 1 ? 'key' : 'keys'} would change. Keys bound in keys.kdl stay.</p>
      <table>
        <thead><tr><th scope="col">Command</th><th scope="col">Now</th><th scope="col">New</th></tr></thead>
        <tbody>
          {#each moves as move (move.id)}
            <tr data-testid="leader-move">
              <td>{move.label}</td>
              <td>{#if move.from}<kbd>{move.from}</kbd>{:else}none{/if}</td>
              <td>{#if move.to}<kbd>{move.to}</kbd>{:else}none{/if}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {/if}
    <footer>
      <button type="button" onclick={() => leaderStore.closeReoptimize()}>Keep my keys</button>
      {#if moves.length > 0}
        <button type="button" class="apply" data-testid="leader-apply" onclick={() => leaderStore.applyReoptimize()}>Apply new keys</button>
      {/if}
    </footer>
  </div>
</div>

<style>
  .scrim {
    position: fixed;
    inset: 0;
    z-index: 1100;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 16px;
    background: var(--scrim-overlay);
    font-family: var(--font-ui);
  }

  .card {
    display: flex;
    flex-direction: column;
    width: min(480px, 100%);
    max-height: 100%;
    border: 1px solid var(--border);
    border-radius: 8px;
    background: var(--surface-raised);
    color: var(--text-primary);
    padding: 18px 22px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    overflow-y: auto;
    font-size: 13px;
  }

  .card:focus {
    outline: none;
  }

  header {
    display: flex;
    align-items: center;
    justify-content: space-between;
  }

  h2 {
    margin: 0;
    font-size: 16px;
  }

  table {
    width: 100%;
    border-collapse: collapse;
  }

  th,
  td {
    padding: 4px 6px;
    border-bottom: 1px solid var(--border);
    text-align: left;
  }

  th {
    color: var(--text-muted);
    font-weight: 500;
  }

  kbd {
    font-family: var(--font-mono);
    font-size: 12px;
    padding: 1px 5px;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
  }

  footer {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 14px;
  }

  button {
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    background: var(--surface-overlay);
    color: inherit;
    font: inherit;
    padding: 5px 14px;
    cursor: pointer;
  }

  .apply {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 600;
  }

  .close {
    border: none;
    background: none;
    font-size: 20px;
    line-height: 1;
    padding: 2px 6px;
  }
</style>
