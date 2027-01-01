<script lang="ts">
  /**
   * The Fleet panel: who is using which machine, what is waiting, and which agent owns what —
   * drawn from the local daemon's allocation snapshot (fleet-allocation.svelte.ts) and the lease
   * table (fleet-leases.svelte.ts). It decides nothing: budgets, reserves and what may be cancelled
   * are the daemon's, and a refused act shows the daemon's own reason.
   *
   * Layout: hosts as cards in a grid that fills the width; below them allocations and agents side
   * by side on a wide panel, stacked on a narrow one; then leases and runner worktrees. A modal
   * dialog over the window: Esc or the backdrop closes it, focus starts on the close button.
   */
  import { upTo } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
  import { fleetLeaseStore, fleetHolderLabel, fleetAge, leaseReleaseQuestion, type FleetLease } from '$lib/stores/fleet-leases.svelte';
  import type { FleetAgent, FleetAllocation, FleetReserveParams } from '$lib/types/fleet';
  import {
    agentTree, ageText, bytesText, pruneCommand, cancelQuestion, fleetSummary, groupHosts, machineRunCounts
  } from '$lib/utils/fleet-view';
  import FleetHostCard from './FleetHostCard.svelte';
  import HostRows from '../hosts/HostRows.svelte';
  import HostDetails from '../hosts/HostDetails.svelte';
  import ContainerStops from '../hosts/ContainerStops.svelte';
  import DiskCleanup from '../hosts/DiskCleanup.svelte';
  import MergedCleanup from './MergedCleanup.svelte';
  import { machineViews } from '../hosts/host-rows';
  import { hostResourcesStore } from '$lib/stores/host-resources.svelte';
  import { hostViews } from './fleet-host-view';
  import FleetAllocations from './FleetAllocations.svelte';
  import FleetAgentTree from './FleetAgentTree.svelte';
  import FleetAgentRows from './FleetAgentRows.svelte';
  import FleetStats from './FleetStats.svelte';
  import FleetQueueView from './FleetQueueView.svelte';
  import FleetQueueAlert from './FleetQueueAlert.svelte';
  import { queueNoticeOf } from './fleet-queue-view';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { notices as posts } from '$lib/stores/posts.svelte';
  import SurfaceStrip from '../surfaces/SurfaceStrip.svelte';
  import { FLEET_OVERUSE_OWNER } from '$lib/types/fleet';
  // Fleet runs are Projects info lines: registered here, where the app first loads fleet's UI.
  import './fleet-run-lines';

  interface Props {
    onClose: () => void;
    /** Brings an agent's terminal forward; false when this window does not show it. */
    onFocusAgent?: (agent: FleetAgent) => boolean;
    /** Asks the user; window.confirm by default (tests pass their own). */
    confirmAction?: (question: string) => boolean;
    /** A host to bring into view and focus (the dock line it was opened from); the whole fleet when null. */
    focusHost?: string | null;
    /** Opened at the queue view (a queue notice), and the project to bring into view there. */
    focusQueue?: boolean;
    focusProject?: string | null;
  }

  let {
    onClose, onFocusAgent, confirmAction = (q) => confirm(q), focusHost = fleetPanel.host,
    focusQueue = fleetPanel.queue, focusProject = fleetPanel.project
  }: Props = $props();
  let queueEl: HTMLElement | undefined = $state();
  /** The project the queue view brings into view: where the panel was opened, or a banner's "open the queue". */
  let queueProject = $state<string | null>(null);
  $effect.pre(() => { queueProject = focusProject ?? null; });
  /** The state review's queue notices that are live (false bottleneck, shortage), newest first. */
  const queueAlerts = $derived(posts.all.flatMap((p) => {
    const n = queueNoticeOf(p.key);
    return n ? [{ post: p, notice: n }] : [];
  }));
  function openQueueAt(_host: string, project: string | null) {
    queueProject = project;
    queueEl?.scrollIntoView?.({ block: 'start' });
  }
  let panelEl: HTMLDivElement | undefined = $state();

  let closeBtn: HTMLButtonElement | undefined = $state();
  /** The window's shared clock: one aligned tick for every age here, none while the page is hidden. */
  const now = $derived(humanClock.now);
  let busy = $state<Set<string>>(new Set());
  /** The daemon's last refusal, shown until the next act. */
  let notice = $state<string | null>(null);
  /** The runner whose prune command was just copied. */
  let copied = $state<string | null>(null);
  let destroyed = false;
  let copiedTimer: ReturnType<typeof setTimeout> | null = null;

  onMount(() => {
    const stopAlloc = fleetAllocationStore.start({ watching: true });
    const stopLeases = fleetLeaseStore.start();
    const stopHosts = hostResourcesStore.start();
    const stopClock = humanClock.acquire();
    // Opened at the queue (a queue notice): the queue view, scrolled into view.
    if (focusQueue) queueEl?.scrollIntoView?.({ block: 'start' });
    // Opened at a host: its card, scrolled into view, takes the focus; else the close button does.
    const card = !focusQueue && focusHost
      ? [...(panelEl?.querySelectorAll<HTMLElement>('[data-testid="fleet-host"]') ?? [])].find((el) => el.dataset.host === focusHost)
      : undefined;
    if (card) {
      card.scrollIntoView?.({ block: 'nearest' });
      card.focus();
    } else closeBtn?.focus();
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.stopPropagation();
        onClose();
      }
    };
    window.addEventListener('keydown', onKey, { capture: true });
    return () => {
      destroyed = true;
      stopAlloc();
      stopLeases();
      stopHosts();
      stopClock();
      if (copiedTimer !== null) clearTimeout(copiedTimer);
      window.removeEventListener('keydown', onKey, { capture: true });
    };
  });

  const snapshot = $derived(fleetAllocationStore.snapshot);
  const groups = $derived(snapshot ? groupHosts(snapshot) : []);
  /** Every machine as rows: the inventory's, with what BeagleTerm measured layered in, and the connected hosts it does not name. */
  const views = $derived(hostViews(snapshot, machineViews(hostResourcesStore.reply), now));
  const coreOnly = $derived(views.filter((v) => !groups.some((g) => g.name === v.id)));
  /** The machine whose details screen is open (its volumes, disks, supporting containers), or null for the list. */
  let detailsFor = $state<string | null>(null);
  const details = $derived(detailsFor === null ? undefined : views.find((v) => v.id === detailsFor));
  const openDetails = (g: { id: string }) => { detailsFor = g.id; };
  const roots = $derived(snapshot ? agentTree(snapshot) : []);
  const summary = $derived(fleetSummary(snapshot, now));
  const leases = $derived(fleetLeaseStore.leases);
  const runners = $derived((snapshot?.machines ?? []).filter((m) => (m.worktrees?.length ?? 0) > 0));

  function counts(machine: string) {
    return snapshot ? machineRunCounts(snapshot, machine) : { running: 0, waiting: 0 };
  }

  async function withBusy(id: string, act: () => Promise<string | null>) {
    busy = new Set([...busy, id]);
    notice = null;
    const refused = await act();
    if (destroyed) return;
    const next = new Set(busy);
    next.delete(id);
    busy = next;
    notice = refused;
  }

  function cancel(a: FleetAllocation) {
    if (!confirmAction(cancelQuestion(a))) return;
    void withBusy(a.id, () => fleetAllocationStore.cancel(a));
  }

  function unreserve(a: FleetAllocation) {
    void withBusy(a.id, () => fleetAllocationStore.unreserve(a.id));
  }

  async function reserve(params: FleetReserveParams): Promise<string | null> {
    notice = null;
    const outcome = await fleetAllocationStore.reserve(params);
    return outcome.error;
  }

  function releaseLease(l: FleetLease) {
    if (!confirmAction(leaseReleaseQuestion(l))) return;
    void withBusy(l.id, () => fleetLeaseStore.release(l.id));
  }

  async function copyPrune(machine: string) {
    try {
      await navigator.clipboard.writeText(pruneCommand(machine));
      if (destroyed) return;
      copied = machine;
      if (copiedTimer !== null) clearTimeout(copiedTimer);
      copiedTimer = setTimeout(() => { if (!destroyed) copied = null; }, 1500);
    } catch {
      // No clipboard: the command is on screen to select.
    }
  }
</script>

<div class="backdrop" role="presentation" onclick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
  <div class="fleet-panel" role="dialog" aria-modal="true" aria-labelledby="fleet-title" data-testid="fleet-panel" bind:this={panelEl}>
    <header class="panel-head">
      <h2 id="fleet-title">Fleet</h2>
      {#if summary}<span class="summary" data-testid="fleet-panel-summary">{summary}</span>{/if}
      {#if snapshot?.at}<span class="as-of">as of {ageText(snapshot.at, now)} ago</span>{/if}
      <button type="button" class="icon-btn" onclick={() => fleetAllocationStore.refresh()}
        disabled={fleetAllocationStore.loading} title="Ask the daemon again" aria-label="Refresh">⟳</button>
      <button data-panel-close type="button" class="icon-btn" bind:this={closeBtn} onclick={onClose}
        title="Close (Esc)" aria-label="Close fleet panel">✕</button>
    </header>

    {#if fleetAllocationStore.unanswered}
      <div class="notice" role="status" data-testid="fleet-not-current">
        Not current: the session server has not answered for {ageText(fleetAllocationStore.unanswered.since, Math.max(now, fleetAllocationStore.unanswered.since))}
        ({fleetAllocationStore.unanswered.error}). Below is what it said last.
      </div>
    {/if}

    {#if notice}
      <div class="notice" role="alert" data-testid="fleet-notice">
        {notice}
        <button type="button" class="icon-btn" onclick={() => (notice = null)} aria-label="Dismiss">✕</button>
      </div>
    {/if}

    <div class="panel-body">
      <!-- The state review's queue notices: a false bottleneck to start now, a shortage to make way for. -->
      {#each queueAlerts as { post, notice: alert } (post.hostKey + '/' + post.id)}
        <FleetQueueAlert notice={alert} text={post.title ?? post.summary ?? 'Fleet queue'} {snapshot} {confirmAction}
          onOpenQueue={openQueueAt} onNotice={(t) => { if (t) notice = t; }} />
      {/each}
      <!-- The daemon's over-use questions that no terminal of this window carries (a run nobody here started). -->
      <SurfaceStrip processId={FLEET_OVERUSE_OWNER} />
      <!-- Every agent on every host, blocked and possibly stuck first: what each waits on, in the daemon's words. -->
      <section aria-labelledby="fleet-agent-rows" class="agent-rows-section">
        <h3 id="fleet-agent-rows" class="section-label">Agents</h3>
        <FleetAgentRows {snapshot} onFocus={onFocusAgent} />
      </section>
      <!-- Queued work by project: wait, false bottleneck or shortage, predicted start and length, priority; the user's acts. -->
      <section aria-labelledby="fleet-queue-title" class="queue-section" bind:this={queueEl}>
        <h3 id="fleet-queue-title" class="section-label">Queue</h3>
        <FleetQueueView {snapshot} {now} {confirmAction} focusProject={queueProject} onNotice={(t) => (notice = t)} />
      </section>
      {#if !snapshot}
        <p class="empty" data-testid="fleet-empty">
          {fleetAllocationStore.error
            ? `The daemon could not report the fleet: ${fleetAllocationStore.error}`
            : 'Asking the daemon…'}
        </p>
      {:else}
        {#if snapshot.inventoryProblem}
          <p class="inventory-problem" role="status" data-testid="fleet-inventory-problem">
            The machine inventory could not be read ({snapshot.inventoryProblem}), so only this machine is shown.
          </p>
        {/if}
        <section aria-labelledby="fleet-machines">
          <h3 id="fleet-machines" class="section-label">Machines</h3>
          {#if details}
            <HostDetails group={details} {now} onBack={() => (detailsFor = null)} />
          {:else if groups.length === 0 && coreOnly.length === 0}
            <p class="empty">No machines in the inventory.</p>
          {:else}
            <div class="hosts">
              {#each coreOnly as view (view.id)}
                <article class="core-card" data-testid="fleet-core-host" data-host={view.name} aria-label="Host {view.name}">
                  <HostRows group={view} {now} place="panel" onDetails={openDetails} />
                </article>
              {/each}
              {#each groups as group (group.name)}
                <FleetHostCard {group} {now} {counts} onReserve={reserve} focused={group.name === focusHost}
                  view={views.find((v) => v.id === group.name)} onDetails={openDetails} />
              {/each}
            </div>
          {/if}
        </section>

        <div class="split">
          <section aria-labelledby="fleet-allocs" class="allocs-section">
            <h3 id="fleet-allocs" class="section-label">Allocations</h3>
            <FleetAllocations allocations={snapshot.allocations} omitted={snapshot.allocationsOmitted} {now} {busy} onCancel={cancel} onUnreserve={unreserve} />
          </section>
          <section aria-labelledby="fleet-agents-title" class="agents-section">
            <h3 id="fleet-agents-title" class="section-label">Bookings by agent</h3>
            <FleetAgentTree {roots} onFocus={onFocusAgent} />
          </section>
        </div>

        <FleetStats />
      {/if}

      <ContainerStops {now} onNotice={(t) => (notice = t)} />

      <DiskCleanup {now} onNotice={(t) => (notice = t)} />
      <MergedCleanup {now} onNotice={(t) => (notice = t)} />

      <section aria-labelledby="fleet-leases">
        <h3 id="fleet-leases" class="section-label">Leases</h3>
        {#if leases.length === 0}
          <p class="empty">No shared machine is leased.</p>
        {:else}
          <ul class="plain">
            {#each leases as l (l.id)}
              <li class="lease-row" data-testid="fleet-panel-lease" data-lease-id={l.id}>
                <span class="lease-what">{l.state === 'held' ? l.resource : `waiting #${l.position}: ${l.target}`}</span>
                {#if l.reason}<span class="muted">{l.reason}</span>{/if}
                <span class="muted">{fleetHolderLabel(l)} · {fleetAge(l, now)}</span>
                <button type="button" class="fleet-btn" disabled={busy.has(l.id)} onclick={() => releaseLease(l)}
                  aria-label="Release {l.resource ?? l.target} from {fleetHolderLabel(l)}">Release</button>
              </li>
            {/each}
          </ul>
        {/if}
      </section>

      {#if runners.length > 0}
        <section aria-labelledby="fleet-worktrees">
          <h3 id="fleet-worktrees" class="section-label">Runner worktrees</h3>
          {#each runners as m (m.name)}
            <p class="prune">
              Clear {m.name}'s idle ones with <code data-testid="fleet-prune-command">{pruneCommand(m.name)}</code>
              <button type="button" class="fleet-btn" onclick={() => copyPrune(m.name)}
                aria-label="Copy the prune command for {m.name}">{copied === m.name ? 'Copied' : 'Copy'}</button>
            </p>
            <table class="worktrees" data-testid="fleet-worktrees" data-machine={m.name}>
              <caption>{m.name}</caption>
              <thead>
                <tr><th scope="col">Repo</th><th scope="col">Name</th><th scope="col" class="numeric">Idle</th><th scope="col" class="numeric">Size</th><th scope="col">Live</th></tr>
              </thead>
              <tbody>
                {#each m.worktrees ?? [] as w (w.repo + '/' + w.name)}
                  <tr>
                    <td>{w.repo}</td>
                    <td class="mono">{w.name}</td>
                    <td class="numeric">{upTo(w.idleHours, 1)}h</td>
                    <td class="numeric">{bytesText(w.sizeBytes)}</td>
                    <td>{w.live ? 'live' : ''}</td>
                  </tr>
                {/each}
              </tbody>
            </table>
          {/each}
        </section>
      {/if}
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 900;
    background: var(--scrim-overlay);
    display: flex;
    align-items: stretch;
    justify-content: center;
    padding: 24px;
  }

  .fleet-panel {
    display: flex;
    flex-direction: column;
    width: min(1280px, 100%);
    max-height: 100%;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 8px;
    font-family: var(--font-ui);
    overflow: hidden;
  }

  .panel-head {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px 12px;
    padding: 10px 14px;
    border-bottom: 1px solid var(--border);
  }

  h2 {
    margin: 0;
    font-size: var(--font-size);
    font-weight: 700;
  }

  .summary {
    font-size: var(--fs-meta);
    color: var(--text-muted);
    flex: 1;
    min-width: 0;
  }

  .as-of {
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  .icon-btn {
    background: none;
    border: none;
    color: var(--text-muted);
    cursor: pointer;
    font-size: 14px;
    padding: 2px 6px;
    border-radius: 4px;
  }

  .icon-btn:hover:not(:disabled) {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  .icon-btn:focus-visible,
  .fleet-btn:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .notice {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 14px;
    background: var(--intent-error-bg);
    color: var(--tx-error);
    font-size: var(--fs-meta);
  }

  .notice .icon-btn {
    margin-left: auto;
  }

  .panel-body {
    container-type: inline-size;
    display: flex;
    flex-direction: column;
    gap: 16px;
    padding: 12px 14px 16px;
    overflow-y: auto;
    min-height: 0;
  }

  .section-label {
    margin: 0 0 6px;
    font-size: var(--fs-label);
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-muted);
  }

  .hosts {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(min(300px, 100%), 1fr));
    gap: 8px;
  }

  .core-card {
    padding: 10px 12px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: var(--surface-raised);
    min-width: 0;
  }

  .split {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    gap: 16px;
  }

  @container (min-width: 1000px) {
    .split {
      grid-template-columns: minmax(0, 2fr) minmax(260px, 1fr);
    }
  }

  .empty,
  .muted {
    margin: 0;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  .plain {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .lease-row {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 2px 10px;
    padding: 3px 0;
    font-size: var(--fs-meta);
  }

  .lease-what {
    font-weight: 600;
  }

  .fleet-btn {
    background: none;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    color: var(--text-primary);
    cursor: pointer;
    font: inherit;
    font-size: var(--fs-meta);
    padding: 1px 8px;
  }

  .fleet-btn:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .fleet-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .prune {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    margin: 0 0 6px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  code,
  .mono {
    font-family: var(--font-mono);
  }

  code {
    padding: 0 4px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: var(--text-primary);
  }

  .worktrees {
    width: 100%;
    border-collapse: collapse;
    font-size: var(--fs-meta);
    margin-bottom: 8px;
  }

  .worktrees caption {
    text-align: left;
    font-weight: 600;
    padding: 2px 0;
  }

  .worktrees th,
  .worktrees td {
    text-align: left;
    padding: 2px 6px;
    border-bottom: 1px solid var(--border);
    overflow-wrap: anywhere;
  }

  .worktrees th {
    color: var(--text-muted);
    font-weight: 600;
  }

  .worktrees .numeric {
    text-align: right;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }

  @media (max-width: 600px) {
    .backdrop {
      padding: 0;
    }

    .fleet-panel {
      border-radius: 0;
    }
  }
  .inventory-problem {
    margin: 0;
    padding: 6px 8px;
    font-size: 12px;
    color: var(--tx-error);
    border: 1px solid var(--border-color);
    border-radius: 4px;
  }
</style>
