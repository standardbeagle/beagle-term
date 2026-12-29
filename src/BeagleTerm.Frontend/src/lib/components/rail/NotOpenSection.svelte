<script lang="ts">
  /**
   * "Not open here" (spec v11 §4.3): desktops that exist but are not open as tabs in this window,
   * in two kinds of sub-group — **On <host>**, a connected host's own desktops not open here, and
   * **Closed here**, the ones closed in this window (detached; the `.detached-*` classes are kept).
   * Hosts themselves are not listed here any more: the footer strip's popover lists every host,
   * with its counts and "New desktop on <host>" (§4.2).
   *
   * Always mounted: the host listings are refreshed whenever the set of connected hosts changes,
   * collapsed or not, and Closed here's expansion survives a collapse. `collapsed` only decides
   * whether anything renders. Between refreshes a listing follows its daemon (`host-desktops`).
   *
   * Every row shuts its desktop down where it stands: one a host owns used to offer only Attach, so
   * ending it meant opening it first. A desktop a host lists is shown there and not again in Closed
   * here, even when it was closed in this window. A group with two or more closed or empty desktops
   * clears them out with one question.
   */
  import When from '$lib/components/When.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { hostDesktopsStore, lastSeenText, type HostListing } from '$lib/stores/host-desktops.svelte';
  import { hostLabelOf, hostReconnect, performHostAct } from '$lib/utils/connection-summary';
  import { closedSummaryPhrases } from '$lib/utils/rail-nodes';
  import { reattachFailures } from '$lib/stores/reattach-failures.svelte';
  import { pinnedHosts } from '$lib/stores/pinned-hosts.svelte';
  import { connectionStore } from '$lib/stores/connection.svelte';
  import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';

  interface Props {
    collapsed: boolean;
  }

  let { collapsed }: Props = $props();

  // --- Desktops that other hosts own ----------------------------------------
  // A desktop lives on the daemon it runs on. These are the ones on hosts this window is connected
  // to; attaching opens one here without copying it. A host that cannot be asked stays listed,
  // greyed out — "could not ask" is never rendered as "has none".

  const hosts = $derived(hostDesktopsStore.liveHosts());

  // Re-list when the SET of connected hosts changes — keyed on a string, so a session-manager
  // change that leaves the set alone does not ask every host again. The relist runs once this effect has
  // returned, never inside it: it writes the listings, which the set is read from, and flushes. Svelte counts
  // an effect as up to date only when it returns, so a flush within it starts it again, until the stack is full.
  const hostSetKey = $derived(hosts.map((h) => `${h.key}=${h.uri}`).join('|'));
  $effect(() => {
    void hostSetKey;
    queueMicrotask(() => void hostDesktopsStore.refreshConnected());
  });

  const openDesktopIds = $derived(new Set(desktopStore.desktops.map((d) => d.id)));

  // The rail is reading configured hosts: let the sources that fetch theirs run.
  $effect(() => pinnedHosts.start());

  // Configured to always show (pinned-hosts): listed in configured order whether or not anything is
  // open or connected there. Nothing here connects one; Connect and New desktop are the user's.
  const pinned = $derived(pinnedHosts.list());

  type Group = { key: string; label: string; listing: HostListing; unopened: HostListing['desktops']; pinnedOrder: number | null };

  /**
   * One sub-group per listed host, with its desktops not open here. A host that cannot own
   * desktops has nothing to offer, and one that answered with nothing new is not shown, configured or
   * not: a connected host with nothing to offer here takes no space. While a host is first being asked
   * its header alone says so ("On devbox · checking…", §4.4). Configured hosts come first, in their
   * configured order; the rest by name.
   */
  const hostGroups = $derived.by((): Group[] => {
    const order = new Map(pinned.map((p) => [p.key, p.order]));
    const groups: Group[] = Object.values(hostDesktopsStore.listings)
      .filter((l) => l.status !== 'unsupported' || order.has(l.key))
      .map((l) => ({
        key: l.key,
        label: hostLabelOf(l.key, order.has(l.key) ? pinned.find((p) => p.key === l.key)?.label ?? l.label : l.label),
        listing: l,
        unopened: l.desktops.filter((d) => !openDesktopIds.has(d.id)),
        pinnedOrder: order.get(l.key) ?? null
      }))
      .filter((g) => g.listing.status === 'loading' || g.unopened.length > 0);
    return groups.sort((a, b) =>
      a.pinnedOrder !== null && b.pinnedOrder !== null ? a.pinnedOrder - b.pinnedOrder
        : a.pinnedOrder !== null ? -1 : b.pinnedOrder !== null ? 1
          : a.label.localeCompare(b.label));
  });

  /**
   * Configured hosts nothing here is connected to, one line each under one heading, below everything that
   * holds the user's own desktops. Each used to be a group of its own, above them.
   */
  const away = $derived.by(() => {
    const shown = new Set([...hosts.map((h) => h.key), ...hostGroups.map((g) => g.key)]);
    return pinned.filter((p) => !shown.has(p.key)).map((p) => {
      const cs = connectionStore.getConnectionState(p.key);
      const state = cs?.state;
      const busy = !cs?.away && (state === 'connecting' || state === 'reconnecting');
      return { key: p.key, label: hostLabelOf(p.key, p.label), busy, note: cs?.away ? 'away' : busy ? `${state}…` : state === 'failed' ? 'unreachable' : null };
    });
  });
  let awayExpanded = $state(false);

  function connectHost(key: string, label: string) {
    performHostAct('connect', key, { label });
  }

  function groupNote(l: HostListing): string | null {
    // A host that is no longer connected keeps its last good listing (§4.2): say how old it is.
    if (l.stale && l.asOf !== null) return lastSeenText(l.asOf);
    if (l.status === 'loading') return 'checking…';
    if (l.status === 'unreachable') return 'unreachable';
    return null;
  }

  // A stale group's Reconnect is the host's own act, shared with the strip, the notes and the
  // banner: one in flight per host, and its outcome ("nothing to reconnect", a refusal) read back.
  const hostActs = hostReconnect();

  function reconnectHost(key: string) {
    performHostAct('reconnect', key);
  }

  function newDesktopOn(key: string) {
    performHostAct('new-desktop', key, { newDesktop: (uri) => hostDesktopsStore.createOn(uri) });
  }

  // --- Detached desktops (the reconnect list) ------------------------------

  // A host's own group already lists the ones it owns, while it can be asked.
  const listedByHost = $derived(new Set(
    hostGroups.filter((g) => g.listing && canEnd(g.listing)).flatMap((g) => g.unopened.map((d) => d.id))));
  const detached = $derived(desktopStore.detachedDesktops.filter((d) => !listedByHost.has(d.id)));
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

  // --- Shutting down ---------------------------------------------------------

  /** Only the host's own daemon can end its desktop, so one that cannot be asked offers nothing. */
  function canEnd(l: HostListing): boolean {
    return !l.stale && l.status === 'ok';
  }

  /** What a group's "Shut down closed desktops…" is about: closed or empty, never one open with work on it. */
  const closable = (g: Group) => g.unopened.filter((d) => d.detachedAt || d.empty);
</script>

  {#snippet shutdownNote(id: string)}
    {@const phase = desktopShutdowns.phaseOf(id)}
    {#if phase?.phase === 'checking'}checking…
    {:else if phase?.phase === 'stopping'}shutting down…
    {:else if phase?.phase === 'kept'}<span class="shutdown-kept" role="status" data-testid="shutdown-kept">Not shut down. {phase.message}</span>
    {/if}
  {/snippet}

  <!-- One act for the lot; a single one has its own ⏻. `label` is the host's, null for Closed here. -->
  {#snippet clearOut(desktops: readonly { id: string; name: string }[], label: string | null)}
    {#if desktops.length >= 2}
      <div class="host-why">
        <button
          type="button"
          class="host-reconnect"
          data-act="clear-out"
          aria-label={`Shut down closed desktops: ${desktops.length}${label ? ` on ${label}` : ''}`}
          title="Lists them and what each would end, then asks once"
          disabled={desktops.some((d) => desktopShutdowns.isBusy(d.id))}
          onclick={() => void desktopShutdowns.several(desktops)}
        >Shut down closed desktops…</button>
      </div>
    {/if}
  {/snippet}

  <!--
    Detached desktops. Closing a tab does not end its work — the sessions go on running in
    the daemon — so they have to be reachable, or that work is stranded where it can be
    neither seen nor stopped. Reattach brings one back with everything it had; shut down is
    the deliberate act that ends it.
  -->
  {#if !collapsed}
    <!--
      On <host>: a host's own desktops, minus the ones already open here as tabs (attaching those
      again does nothing new).
    -->
    {#each hostGroups as g (g.key)}
      {@const listing = g.listing}
      {@const note = groupNote(listing)}
      {@const down = listing.status === 'unreachable' || listing.stale}
      {@const view = listing.stale ? hostActs.view(listing.key) : undefined}
      <div class="host-section" data-testid="not-open-host" data-connection-key={listing.key} data-stale={listing.stale || undefined} data-pinned={g.pinnedOrder !== null || undefined}>
        <div class="host-header">
          <span class="host-header-name" class:host-down={down}>On {g.label}</span>
          {#if note}<span class="host-count" class:host-down={down} data-testid="not-open-host-note">· {#if listing.stale}<When at={listing.asOf}>{note}</When>{:else}{note}{/if}</span>{/if}
          {#if listing.stale && view?.phase !== 'nothing-to-reconnect'}
            <button
              type="button"
              class="host-reconnect"
              data-act="reconnect"
              aria-label={`${view?.phase === 'reconnecting' ? 'Reconnecting' : 'Reconnect'} ${g.label}`}
              disabled={view?.phase === 'reconnecting'}
              onclick={() => reconnectHost(listing.key)}
            >{view?.phase === 'reconnecting' ? 'Reconnecting…' : 'Reconnect'}</button>
          {/if}
        </div>
        {#if canEnd(listing)}{@render clearOut(closable(g), g.label)}{/if}
        {#if view?.phase === 'nothing-to-reconnect'}
          <div class="host-why">
            <span>Nothing to reconnect: no session is open on {g.label}.</span>
            <button type="button" class="host-reconnect" data-act="new-desktop" onclick={() => newDesktopOn(listing.key)}>New desktop on {g.label}</button>
          </div>
        {:else if view?.phase === 'refused'}
          <div class="host-why" role="status">{view.message}</div>
        {/if}
        <ul class="host-list" class:host-down={down}>
          {#each g.unopened as d (d.id)}
            {@const failed = listing.attaching === null && listing.attachError?.id === d.id ? listing.attachError.message : null}
            {@const ending = desktopShutdowns.isBusy(d.id)}
            {@const phase = desktopShutdowns.phaseOf(d.id)}
            <li class="host-item" class:failed={!!failed || phase?.phase === 'kept'} data-desktop-id={d.id}>
              <button
                type="button"
                class="host-name"
                title={listing.stale ? `${g.label} is not connected` : `Attach ${d.name}`}
                disabled={listing.stale || listing.status !== 'ok' || listing.attaching !== null || ending}
                onclick={() => hostDesktopsStore.attach(listing.key, d.id)}
              >
                <span class="host-title">{d.name}</span>
                <span class="host-meta">
                  {#if listing.attaching === d.id}
                    attaching…
                  {:else if phase}
                    {@render shutdownNote(d.id)}
                  {:else if failed}
                    <span class="detached-failed" title={failed}>Couldn't attach · {failed}</span>
                  {:else}
                    {d.processCount} {d.processCount === 1 ? 'process' : 'processes'}{d.detachedAt ? ' · detached' : ''}
                  {/if}
                </span>
              </button>
              {#if failed}
                <button
                  type="button"
                  class="host-action"
                  aria-label={`Try again to attach ${d.name}`}
                  title={`Try again to attach ${d.name}`}
                  disabled={listing.status !== 'ok' || listing.attaching !== null}
                  onclick={() => hostDesktopsStore.attach(listing.key, d.id)}
                >⟳</button>
              {/if}
              <button
                type="button"
                class="host-action shutdown"
                title={canEnd(listing) ? `Shut down ${d.name} — ends everything still running on it` : `${g.label} is not connected`}
                aria-label={`Shut down ${d.name}`}
                disabled={!canEnd(listing) || listing.attaching === d.id || ending}
                onclick={() => void desktopShutdowns.one(d)}
              >⏻</button>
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
        <span>Closed here</span>
        <span class="detached-count">{detached.length}</span>
      </button>

      {#if detachedExpanded}
        {@render clearOut(detached, null)}
        <ul class="detached-list">
          {#each detached as d (d.id)}
            {@const failure = d.reattaching ? undefined : reattachFailures.get(d.id)}
            {@const ending = desktopShutdowns.isBusy(d.id)}
            {@const phase = desktopShutdowns.phaseOf(d.id)}
            <li class="detached-item" class:failed={!!failure || phase?.phase === 'kept'}>
              <button
                type="button"
                class="detached-name"
                title={d.reattaching ? `Reattaching ${d.name}…` : `Reattach ${d.name}`}
                disabled={d.reattaching || ending}
                onclick={() => desktopStore.reattachDesktop(d.id)}
              >
                <span class="detached-title">{d.name}</span>
                <span class="detached-meta">
                  {#if d.reattaching}
                    reattaching…
                  {:else if phase}
                    {@render shutdownNote(d.id)}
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
                disabled={d.reattaching || ending}
                onclick={() => desktopStore.reattachDesktop(d.id)}
              >⟳</button>
              <button
                type="button"
                class="detached-action shutdown"
                title={`Shut down ${d.name} — ends everything still running on it`}
                aria-label={`Shut down ${d.name}`}
                disabled={d.reattaching || ending}
                onclick={() => void desktopShutdowns.one(d)}
              >⏻</button>
            </li>
          {/each}
        </ul>
      {/if}
    </div>
  {/if}

  {#if away.length > 0 && !collapsed}
    <div class="detached-section" data-testid="hosts-away">
      <button
        type="button"
        class="away-header"
        aria-expanded={awayExpanded}
        onclick={() => (awayExpanded = !awayExpanded)}
      >
        <span class="detached-caret">{awayExpanded ? '▾' : '▸'}</span>
        <span>Hosts not connected</span>
        <span class="detached-count">{away.length}</span>
      </button>
      {#if awayExpanded}
        <ul class="host-list">
          {#each away as h (h.key)}
            <li class="away-host" data-testid="host-away" data-connection-key={h.key}>
              <span class="away-name" title={h.label}>{h.label}</span>
              {#if h.note}<span class="host-count">· {h.note}</span>{/if}
              <button
                type="button"
                class="host-reconnect"
                data-act="connect"
                aria-label={`Connect ${h.label}`}
                disabled={h.busy}
                onclick={() => connectHost(h.key, h.label)}
              >Connect</button>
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

  .detached-header,
  .away-header {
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

  .away-host {
    display: flex;
    align-items: center;
    padding: 2px 8px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .away-name {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    color: var(--text-primary);
  }

  .detached-header:hover,
  .away-header:hover {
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
    color: var(--text-primary);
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
    background: var(--surface-selected, #383838);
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

  .host-header {
    cursor: default;
    text-transform: none;
    letter-spacing: 0;
    font-size: var(--fs-meta);
    gap: 0;
  }

  .host-header-name {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .host-count {
    flex: none;
    margin-left: 5px;
  }

  .host-reconnect {
    flex: none;
    margin-left: auto;
    height: 20px;
    padding: 0 7px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
    white-space: nowrap;
  }

  .host-reconnect:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .host-reconnect:disabled {
    opacity: 0.6;
    cursor: default;
  }

  .host-reconnect:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .host-why {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    padding: 0 8px 4px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
  }

  .host-why .host-reconnect {
    margin-left: 0;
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
    color: var(--text-primary);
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
    background: var(--surface-selected, #383838);
    color: var(--intent-success, #6cc96c);
  }

  .detached-action.shutdown:hover:not(:disabled),
  .host-action.shutdown:hover:not(:disabled) {
    color: var(--intent-error, #e06c6c);
  }

  .detached-action:disabled,
  .host-action:disabled {
    opacity: 0.4;
    cursor: default;
  }

  /* Why it is still here: the whole sentence, since the host it names is the point of it. */
  .shutdown-kept {
    display: block;
    color: var(--tx-error);
    overflow-wrap: anywhere;
  }
</style>
