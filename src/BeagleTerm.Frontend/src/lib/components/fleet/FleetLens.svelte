<script lang="ts">
  /**
   * The rail's Fleet lens: the fleet one line per host (FleetDockLines — the same component the Fleet
   * panel's entry has always been), then the shared-machine leases agents hold or wait for, with the
   * user's Release. The full panel (machines, bookings, agents) opens from a line or the title.
   *
   * It lives in the left rail, not the dock: the dock's columns are for terminals, and a gauge you
   * have to dock something to see is not one. One component, reachable from the rail tab and the
   * status bar's Fleet entry (which selects this tab) — never a second copy of the view.
   */
  import FleetDockLines from './FleetDockLines.svelte';
  import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
  import { stuckText, stuckTitle } from '$lib/utils/fleet-view';
  import { fleetLeaseStore, fleetHolderLabel, fleetAge, leaseReleaseQuestion, type FleetLease } from '$lib/stores/fleet-leases.svelte';

  $effect(() => fleetAllocationStore.start({ watching: true }));
  $effect(() => fleetLeaseStore.start());

  const leases = $derived(fleetLeaseStore.leases);
  // The rows come from the lease table's owner; whether one looks stuck is the aggregating daemon's to say.
  const stuck = $derived(new Map((fleetAllocationStore.snapshot?.allocations ?? []).filter((a) => a.stuck).map((a) => [a.id, a])));
  let now = $state(Date.now());
  $effect(() => {
    if (leases.length === 0) return;
    const t = setInterval(() => { now = Date.now(); }, 15_000);
    return () => clearInterval(t);
  });

  async function release(l: FleetLease) {
    if (!confirm(leaseReleaseQuestion(l))) return;
    const refused = await fleetLeaseStore.release(l.id);
    if (refused) alert(refused);
  }

  let rootEl = $state<HTMLElement | undefined>(undefined);

  /** The rail's "into the lens" key: the first thing that takes focus. */
  export function focusFirst(): boolean {
    const el = rootEl?.querySelector<HTMLElement>('button');
    el?.focus();
    return !!el;
  }
</script>

<div class="fleet-lens" data-testid="fleet-lens" bind:this={rootEl}>
  {#if fleetAllocationStore.available}
    <section aria-label="Fleet" data-testid="dock-fleet-summary">
      <FleetDockLines snapshot={fleetAllocationStore.snapshot} onOpen={(host) => fleetPanel.open(host)} />
    </section>
  {:else}
    <p class="empty" data-testid="fleet-lens-empty">
      No fleet here: this computer's session server does not answer <code>fleet.allocation</code>.
    </p>
  {/if}

  {#if leases.length > 0}
    <section class="leases" aria-label="Fleet leases" data-testid="dock-fleet">
      <div class="title" title="Shared machines agents are holding or waiting for (bctl fleet)">Leases</div>
      {#each leases as l (l.id)}
        <div class="row" data-testid="fleet-lease-row" data-lease-id={l.id}>
          <div class="text">
            <span class="name" title={l.reason ?? ''}>
              {l.state === 'held' ? l.resource : `waiting #${l.position}: ${l.target}`}{l.reason ? ` - ${l.reason}` : ''}
            </span>
            <span class="sub">{fleetHolderLabel(l)} · {fleetAge(l, now)}</span>
            {#if stuck.get(l.id)}
              {@const s = stuck.get(l.id)!}
              <span class="sub stuck" data-testid="fleet-lease-stuck" title={stuckTitle(s, now)}>{stuckText(s, now)}</span>
            {/if}
          </div>
          <button type="button" class="action" onclick={() => release(l)} title="Release it (asks first)">Release</button>
        </div>
      {/each}
    </section>
  {/if}
</div>

<style>
  .fleet-lens {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 6px 8px;
    overflow-y: auto;
    min-height: 0;
  }

  .empty {
    font-size: 12px;
    color: var(--fg-muted);
    margin: 4px 0;
  }

  .leases { border-top: 1px solid var(--border-color); padding-top: 6px; }

  .title {
    font-size: 10px;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--fg-muted);
    padding: 0 4px 4px;
  }

  .row {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 4px;
  }

  .text { flex: 1; min-width: 0; display: flex; flex-direction: column; }

  .name {
    font-size: 12px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .sub { font-size: 10px; color: var(--fg-muted); }
  .sub.stuck { color: var(--tx-warn); }

  .action {
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 10px;
    padding: 1px 6px;
  }
</style>
