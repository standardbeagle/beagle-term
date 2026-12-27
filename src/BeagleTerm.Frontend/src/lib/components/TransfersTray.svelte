<script lang="ts">
  import { onMount } from 'svelte';
  import { transferStore } from '$lib/stores/transfer.svelte';
  import TransferProgressWidget from '$lib/components/widgets/TransferProgressWidget.svelte';

  /**
   * Every transfer the page knows about, whatever started it — `/upload`, `/download`, `/sync`, a
   * drop on the terminal or on a listing, a row's Download. Each of those used to announce
   * "Uploading..." and then show nothing until the transfer ended, and only a row download had a
   * Cancel: a transfer that stopped moving (a stuck rsync, a host that stopped answering while the
   * backend's heartbeat kept the request alive) sat there with no way to end it. Here every
   * running transfer has its progress and a Cancel, and every ended one says how it ended until
   * it is dismissed (a completed one clears itself).
   */

  const COMPLETE_LINGER_MS = 6_000;

  // Ids the user dismissed, or completed ones that have lingered long enough. Hiding, not
  // `transferStore.dismiss`: the same entry is what an inline transfer widget or a listing row in
  // the scrollback reads, and deleting it would turn that into "outcome unknown". The store caps
  // its ended transfers (MAX_FINISHED_TRANSFERS); this set follows it, keeping only ids the store
  // still holds, so neither grows for the life of the page.
  let hidden = $state<Set<string>>(new Set());
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  let destroyed = false;

  const shown = $derived(
    [...transferStore.transfers.values()]
      .filter((t) => !hidden.has(t.transferId))
      .sort((a, b) => a.startedAt - b.startedAt)
  );
  const activeCount = $derived(shown.filter((t) => t.status === 'active').length);

  function dismiss(transferId: string) {
    // One that this page sends and could go on with is read here only, and keeps its upload on the host for Retry until it is gone.
    if (transferStore.get(transferId)?.retry?.type === 'page') return transferStore.dismiss(transferId);
    const next = new Set<string>();
    for (const id of hidden) if (transferStore.transfers.has(id)) next.add(id);
    hidden = next.add(transferId);
  }

  // A completed transfer has said what it needed to; it goes on its own.
  $effect(() => {
    for (const t of shown) {
      // A downloaded folder stays until dismissed: its "Open folder" is the point of looking. So does a file that grew: its
      // note is the only place that says which part of it was saved.
      if (t.status !== 'complete' || t.folder || t.asOf || timers.has(t.transferId)) continue;
      timers.set(t.transferId, setTimeout(() => {
        timers.delete(t.transferId);
        if (!destroyed) dismiss(t.transferId);
      }, COMPLETE_LINGER_MS));
    }
  });

  onMount(() => () => {
    destroyed = true;
    for (const timer of timers.values()) clearTimeout(timer);
    timers.clear();
  });
</script>

{#if shown.length > 0}
  <section class="transfers-tray" data-testid="transfers-tray" aria-label="Transfers">
    <header class="tray-header">
      {activeCount > 0 ? `Transfers — ${activeCount} running` : 'Transfers'}
    </header>
    {#each shown as t (t.transferId)}
      <div class="tray-item" data-testid="transfers-tray-item" data-status={t.status}>
        <div class="tray-widget">
          <TransferProgressWidget data={{ transferId: t.transferId, filename: t.filename }} />
        </div>
        {#if t.status !== 'active'}
          <button
            type="button"
            class="tray-dismiss"
            data-testid="transfers-tray-dismiss"
            title="Dismiss"
            aria-label="Dismiss {t.filename || 'transfer'}"
            onclick={() => dismiss(t.transferId)}
          >×</button>
        {/if}
      </div>
    {/each}
  </section>
{/if}

<style>
  .transfers-tray {
    position: fixed;
    right: 12px;
    bottom: 36px;
    z-index: 900;
    /* Sized to its rows: as wide as the widest name + summary + actions needs, up to a cap past
       which each row's NAME gives way (ellipsis, full text in its tooltip) — never the summary,
       the actions or the dismiss. The cap leaves a narrow window its margins. A fixed 380px box
       was too small for a folder download's row, and the button drew over the text. */
    box-sizing: border-box;
    width: max-content;
    min-width: min(240px, calc(100vw - 24px));
    max-width: min(560px, max(40vw, 320px), calc(100vw - 24px));
    /* Bottom: 36px clears the status bar; the height fits the rows, then scrolls. */
    max-height: min(40vh, calc(100vh - 96px));
    overflow-x: hidden;
    overflow-y: auto;
    overscroll-behavior: contain;
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 8px;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.25);
  }

  .tray-header {
    flex: 0 0 auto;
    color: var(--fg-secondary);
    font-size: 0.8em;
    font-weight: 600;
    white-space: nowrap;
  }

  .tray-item {
    display: flex;
    align-items: flex-start;
    gap: 4px;
    min-width: 0;
  }

  .tray-widget {
    flex: 1 1 auto;
    min-width: 0;
  }

  /* Its own column beside the row, never on top of a button in it. */
  .tray-dismiss {
    flex: 0 0 auto;
    background: none;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    font-size: 1em;
    line-height: 1;
    padding: 4px;
  }

  .tray-dismiss:hover {
    color: var(--fg-primary);
  }
</style>
