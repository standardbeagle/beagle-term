<script lang="ts">
  /**
   * Desktops that exist but are not open as tabs in this window: those on the hosts this window
   * is connected to, and the ones closed here (detached). Extracted from DesktopSidebar.svelte
   * unchanged — same DOM, classes and test ids — so the rail can grow its "Not open here" section
   * (spec §4.3) around one component instead of inside the sidebar.
   *
   * Always mounted: the host listings are refreshed whenever the set of connected hosts changes,
   * collapsed or not, and the Detached list's expansion survives a collapse, exactly as when this
   * lived in the sidebar. `collapsed` only decides whether anything renders.
   */
  import { untrack } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { hostDesktopsStore, connectedHostUris } from '$lib/stores/host-desktops.svelte';
  import { uriHost } from '$lib/utils/source';
  import { closedSummaryPhrases } from '$lib/utils/rail-nodes';
  import { reattachFailures } from '$lib/stores/reattach-failures.svelte';

  interface Props {
    collapsed: boolean;
  }

  let { collapsed }: Props = $props();

  // --- Desktops that other hosts own ----------------------------------------
  // A desktop lives on the daemon it runs on. These are the ones on hosts this window is connected
  // to; attaching opens one here without copying it. A host that cannot be asked stays listed,
  // greyed out — "could not ask" is never rendered as "has none".

  const hostUris = $derived(connectedHostUris(sessionManagerStore.sessionManagers.values()));
  const hostListings = $derived(hostUris.map((h) => hostDesktopsStore.listings[h]).filter(Boolean));

  // Re-list when the SET of connected hosts changes — keyed on a string, so a session-manager
  // change that leaves the set alone does not ask every host again. The refresh itself reads and
  // writes the store's own state, so it runs untracked: tracked, it re-triggers this effect forever.
  const hostKey = $derived(hostUris.join('|'));
  $effect(() => {
    void hostKey;
    untrack(() => void hostDesktopsStore.refreshConnected());
  });

  const openDesktopIds = $derived(new Set(desktopStore.desktops.map((d) => d.id)));

  function hostStatusText(status: string): string {
    if (status === 'unreachable') return 'unreachable';
    if (status === 'unsupported') return 'cannot own desktops yet';
    if (status === 'loading') return 'loading…';
    return '';
  }

  // --- Detached desktops (the reconnect list) ------------------------------

  const detached = $derived(desktopStore.detachedDesktops);
  let detachedExpanded = $state(true);

  /**
   * How long ago a desktop was detached, at the coarsest useful precision. The list is scanned,
   * not read: "2h ago" answers "is this the one I closed earlier" and a timestamp does not.
   */
  function describeAge(iso: string): string {
    const then = Date.parse(iso);
    if (Number.isNaN(then)) return 'unknown';
    const minutes = Math.max(0, Math.round((Date.now() - then) / 60000));
    if (minutes < 1) return 'just now';
    if (minutes < 60) return `${minutes}m ago`;
    const hours = Math.round(minutes / 60);
    if (hours < 24) return `${hours}h ago`;
    return `${Math.round(hours / 24)}d ago`;
  }

  /**
   * Shutting down ends work that is still running and cannot be undone, so it asks first — and
   * says how much is at stake, because "3 processes" is the difference between a stray shell and
   * an afternoon of work.
   *
   * When the stop cannot be verified — an unreachable host, or a record whose owning daemon is
   * gone — the backend keeps the desktop and every retry costs the full connect deadline. Offer
   * the deliberate escape: forget the rows anyway. Force is a second confirmation, never the
   * default, because it can leave work running on a host we can no longer reach.
   */
  async function confirmShutdown(id: string, name: string, processCount: number) {
    const running = processCount === 1 ? '1 process' : `${processCount} processes`;
    const detail = processCount > 0
      ? `\n\nThis ends ${running} still running on it. It cannot be undone.`
      : '\n\nThis cannot be undone.';
    if (!confirm(`Shut down "${name}"?${detail}`)) return;
    if (await desktopStore.shutdownDesktop(id)) return;
    if (confirm(
      `Could not stop everything on "${name}".\n\n`
      + 'Forget it anyway? Its recorded work will be removed. Anything still running on a host '
      + 'that cannot be reached keeps running, untracked. This cannot be undone.'
    )) {
      await desktopStore.shutdownDesktop(id, true);
    }
  }
</script>

  <!--
    Detached desktops. Closing a tab does not end its work — the sessions go on running in
    the daemon — so they have to be reachable, or that work is stranded where it can be
    neither seen nor stopped. Reattach brings one back with everything it had; shut down is
    the deliberate act that ends it.
  -->
  {#if !collapsed}
    <!--
      A host's own desktops, minus the ones already open here as tabs (attaching those again
      does nothing new). A host that cannot own desktops has nothing to offer and is not shown.
    -->
    {#each hostListings.filter((l) => l.status !== 'unsupported') as listing (listing.host)}
      {@const unopened = listing.desktops.filter((d) => !openDesktopIds.has(d.id))}
      <div class="host-section" data-testid="host-desktops" data-host={listing.host}>
        <div class="host-header" class:host-down={listing.status === 'unreachable' || listing.status === 'unsupported'}>
          <span>{uriHost(listing.host)}</span>
          {#if hostStatusText(listing.status)}
            <span class="host-count" data-testid="host-status">{hostStatusText(listing.status)}</span>
          {/if}
          <button
            type="button"
            class="host-action"
            title={`New desktop on ${uriHost(listing.host)}`}
            aria-label={`New desktop on ${uriHost(listing.host)}`}
            disabled={listing.status !== 'ok'}
            onclick={() => hostDesktopsStore.createOn(listing.host)}
          >＋</button>
        </div>
        <ul class="host-list" class:host-down={listing.status === 'unreachable' || listing.status === 'unsupported'}>
          {#each unopened as d (d.id)}
            <li class="host-item" data-desktop-id={d.id}>
              <button
                type="button"
                class="host-name"
                title={`Attach ${d.name}`}
                disabled={listing.status !== 'ok' || listing.attaching !== null}
                onclick={() => hostDesktopsStore.attach(listing.host, d.id)}
              >
                <span class="host-title">{d.name}</span>
                <span class="host-meta">
                  {listing.attaching === d.id ? 'attaching…' : `${d.processCount} ${d.processCount === 1 ? 'process' : 'processes'}`}{d.detachedAt ? ' · detached' : ''}
                </span>
              </button>
            </li>
          {/each}
        </ul>
      </div>
    {/each}
  {/if}

  {#if detached.length > 0 && !collapsed}
    <div class="detached-section">
      <button
        type="button"
        class="detached-header"
        aria-expanded={detachedExpanded}
        onclick={() => (detachedExpanded = !detachedExpanded)}
      >
        <span class="detached-caret">{detachedExpanded ? '▾' : '▸'}</span>
        <span>Detached</span>
        <span class="detached-count">{detached.length}</span>
      </button>

      {#if detachedExpanded}
        <ul class="detached-list">
          {#each detached as d (d.id)}
            {@const failure = d.reattaching ? undefined : reattachFailures.get(d.id)}
            <li class="detached-item" class:failed={!!failure}>
              <button
                type="button"
                class="detached-name"
                title={d.reattaching ? `Reattaching ${d.name}…` : `Reattach ${d.name}`}
                disabled={d.reattaching}
                onclick={() => desktopStore.reattachDesktop(d.id)}
              >
                <span class="detached-title">{d.name}</span>
                <span class="detached-meta">
                  {#if d.reattaching}
                    reattaching…
                  {:else if failure}
                    <span class="detached-failed" title={failure}>Couldn't attach · {failure}</span>
                  {:else}
                    {@const was = closedSummaryPhrases(d.closeSummary)}
                    <!-- What was running when it closed (§4.3), else how much it holds. -->
                    closed {describeAge(d.detachedAt)} · {was.length > 0 ? was.join(' · ') : `${d.processCount} ${d.processCount === 1 ? 'process' : 'processes'}`}
                  {/if}
                </span>
              </button>
              <button
                type="button"
                class="detached-action"
                title={d.reattaching ? `Reattaching ${d.name}…` : failure ? `Try again to reattach ${d.name}` : `Reattach ${d.name}`}
                aria-label={failure ? `Try again to reattach ${d.name}` : `Reattach ${d.name}`}
                disabled={d.reattaching}
                onclick={() => desktopStore.reattachDesktop(d.id)}
              >⟳</button>
              <button
                type="button"
                class="detached-action shutdown"
                title={`Shut down ${d.name} — ends everything still running on it`}
                aria-label={`Shut down ${d.name}`}
                onclick={() => confirmShutdown(d.id, d.name, d.processCount)}
              >⏻</button>
            </li>
          {/each}
        </ul>
      {/if}
    </div>
  {/if}

<style>
  /* --- Detached desktops (the reconnect list) ---------------------------- */

  .host-down {
    opacity: 0.5;
  }

  .detached-section {
    margin-top: 10px;
    border-top: 1px solid var(--border-color, #333);
    padding-top: 6px;
  }

  .detached-header {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    background: none;
    border: none;
    padding: 4px 8px;
    cursor: pointer;
    color: var(--text-muted, #999);
    font-size: 0.72rem;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .detached-header:hover {
    color: var(--text-primary, #eee);
  }

  .detached-caret {
    font-size: 0.6rem;
  }

  .detached-count {
    margin-left: auto;
    opacity: 0.8;
  }

  .detached-list {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .detached-item {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 2px 4px 2px 8px;
    border-radius: 4px;
  }

  .detached-item:hover {
    background: var(--bg-hover, #2a2a2a);
  }

  /* A detached desktop is deliberately quieter than a tab: it is still there, but it is not
     where you are. */
  .detached-name {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    flex: 1;
    min-width: 0;
    background: none;
    border: none;
    padding: 3px 2px;
    cursor: pointer;
    text-align: left;
    color: var(--text-secondary, #bbb);
  }

  .detached-title {
    font-size: 0.82rem;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .detached-meta {
    font-size: 0.68rem;
    color: var(--text-muted, #888);
  }

  /* Reattach failed (§4.4): the row stays, says why in the error text colour, and offers it again. */
  .detached-failed {
    display: block;
    color: var(--tx-error);
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .detached-action {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    padding: 2px 5px;
    border-radius: 4px;
    font-size: 0.8rem;
    line-height: 1;
    flex-shrink: 0;
  }

  .detached-action:hover {
    background: var(--bg-active, #383838);
    color: var(--intent-success, #6cc96c);
  }

  .host-section {
    margin-top: 10px;
    border-top: 1px solid var(--border-color, #333);
    padding-top: 6px;
  }

  .host-header {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    background: none;
    border: none;
    padding: 4px 8px;
    cursor: pointer;
    color: var(--text-muted, #999);
    font-size: 0.72rem;
    text-transform: uppercase;
    letter-spacing: 0.04em;
  }

  .host-header:hover {
    color: var(--text-primary, #eee);
  }

  .host-count {
    margin-left: auto;
    opacity: 0.8;
  }

  .host-list {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .host-item {
    display: flex;
    align-items: center;
    gap: 2px;
    padding: 2px 4px 2px 8px;
    border-radius: 4px;
  }

  .host-item:hover {
    background: var(--bg-hover, #2a2a2a);
  }

  /* A detached desktop is deliberately quieter than a tab: it is still there, but it is not
     where you are. */
  .host-name {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    flex: 1;
    min-width: 0;
    background: none;
    border: none;
    padding: 3px 2px;
    cursor: pointer;
    text-align: left;
    color: var(--text-secondary, #bbb);
  }

  .host-title {
    font-size: 0.82rem;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .host-meta {
    font-size: 0.68rem;
    color: var(--text-muted, #888);
  }

  .host-action {
    background: none;
    border: none;
    color: var(--text-muted, #999);
    cursor: pointer;
    padding: 2px 5px;
    border-radius: 4px;
    font-size: 0.8rem;
    line-height: 1;
    flex-shrink: 0;
  }

  .host-action:hover {
    background: var(--bg-active, #383838);
    color: var(--intent-success, #6cc96c);
  }

  .detached-action.shutdown:hover {
    color: var(--intent-error, #e06c6c);
  }
</style>
