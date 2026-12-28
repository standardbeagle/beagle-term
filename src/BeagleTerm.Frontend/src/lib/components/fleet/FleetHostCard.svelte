<script lang="ts">
  /**
   * One physical host: its capacity and user reserve, a bar per resource with a segment per surface,
   * and each surface (a WSL distro, the Windows beside it, or a machine standing alone) with its
   * role, its state as the daemon last saw it, how long ago that was, and its queues.
   *
   * A surface that could not be read says why in the daemon's own words (`error`). Reserve opens a
   * small form for a hold on one of the surface's queues; the daemon decides whether it fits.
   */
  import type { FleetKind, FleetMachine, FleetReserveParams } from '$lib/types/fleet';
  import { FLEET_KINDS } from '$lib/types/fleet';
  import {
    ageText, awayText, coresText, hostBar, isSilent, memText, offlineText, surfaceColor, type BarResource, type HostGroup
  } from '$lib/utils/fleet-view';
  import FleetBudgetBar from './FleetBudgetBar.svelte';
  import FleetSurfaceConnection from './FleetSurfaceConnection.svelte';
  import HostRows from '../hosts/HostRows.svelte';
  import type { HostGroupView } from '../hosts/host-rows';

  interface Props {
    group: HostGroup;
    now: number;
    /** Live and waiting runs per machine, from the snapshot's allocations. */
    counts: (machine: string) => { running: number; waiting: number };
    onReserve?: (params: FleetReserveParams) => Promise<string | null>;
    /** The host the panel was opened at (a dock line): drawn as the one asked about. */
    focused?: boolean;
    /** The machine as a tree — its total, its work targets with shares and bookings (fleet-host-view.ts). */
    view?: HostGroupView;
    /** Opens the machine's details screen. */
    onDetails?: (group: HostGroupView) => void;
  }

  let { group, now, counts, onReserve, focused = false, view, onDetails }: Props = $props();

  const RESOURCES: BarResource[] = ['cores', 'memMb', 'slots'];
  const bars = $derived(RESOURCES.map((r) => hostBar(group, r)).filter((b) => b !== null));

  const STATE_TEXT: Record<string, string> = {
    ok: 'ok', stale: 'stale', unreachable: 'unreachable', asleep: 'asleep', 'no-tman': 'no tman'
  };

  function surfaceTag(m: FleetMachine): string {
    return [m.os, m.surface && m.surface !== 'native' ? m.surface : null].filter(Boolean).join(' · ');
  }

  // --- Reserve form (one open at a time on this card) ---
  let reserveFor = $state<string | null>(null);
  let rQueue = $state('');
  let rKind = $state<FleetKind>('other');
  let rCores = $state<string | number | null>('');
  let rMem = $state<string | number | null>('');
  let rSlots = $state<string | number | null>('');
  let rReason = $state('');
  let rBusy = $state(false);
  let rError = $state<string | null>(null);

  function openReserve(m: FleetMachine) {
    reserveFor = m.name;
    rQueue = m.queues?.[0]?.name ?? '';
    rKind = 'other';
    rCores = rMem = rSlots = rReason = '';
    rError = null;
  }

  /** A number input binds a number, or null/'' when empty. */
  function num(v: string | number | null | undefined): number | undefined {
    if (v === null || v === undefined || String(v).trim() === '') return undefined;
    const n = Number(v);
    return Number.isFinite(n) && n >= 0 ? n : undefined;
  }

  async function submitReserve(e: SubmitEvent) {
    e.preventDefault();
    if (!onReserve || !reserveFor || !rQueue || !rReason.trim()) return;
    rBusy = true;
    const memGb = num(rMem);
    const refused = await onReserve({
      machine: reserveFor,
      queue: rQueue,
      kind: rKind,
      cores: num(rCores),
      memMb: memGb === undefined ? undefined : Math.round(memGb * 1024),
      slots: num(rSlots),
      reason: rReason.trim()
    });
    rBusy = false;
    if (refused) rError = refused;
    else reserveFor = null;
  }
</script>

<article class="host-card" class:focused data-testid="fleet-host" data-host={group.name} data-focused={focused || undefined}
  aria-labelledby="fleet-host-{group.name}" tabindex="-1">
  <header class="host-head">
    <h3 id="fleet-host-{group.name}" class="host-name">{group.name}</h3>
    <span class="host-meta">
      {#if group.cores !== undefined}{coresText(group.cores)} cores{/if}
      {#if group.memMb !== undefined} · {memText(group.memMb)}{/if}
      {#if group.userReserve && (group.userReserve.cores || group.userReserve.memMb)}
        · <span title="Kept for your own work; no queue may book it">reserve
          {[group.userReserve.cores ? `${coresText(group.userReserve.cores)} cores` : '', group.userReserve.memMb ? memText(group.userReserve.memMb) : '']
            .filter(Boolean).join(' / ')}</span>
      {/if}
    </span>
  </header>

  {#if view}
    <HostRows group={view} {now} place="panel" {onDetails} />
  {/if}

  {#if bars.length > 0}
    <div class="bars">
      {#each bars as bar (bar.resource)}
        <FleetBudgetBar {bar} />
      {/each}
    </div>
  {/if}

  <ul class="surfaces" aria-label="Surfaces on {group.name}">
    {#each group.surfaces as m, i (m.name)}
      {@const c = counts(m.name)}
      <li class="surface" data-testid="fleet-surface" data-machine={m.name} data-state={m.state}>
        <div class="surface-line">
          {#if !group.standalone}
            <span class="swatch" style:--seg-color={surfaceColor(i)} aria-hidden="true"></span>
          {/if}
          <span class="surface-name">{m.name}</span>
          <span class="badge role">{m.role}</span>
          {#if surfaceTag(m)}<span class="badge">{surfaceTag(m)}</span>{/if}
          <span class="state state-{m.state}" class:silent={isSilent(m)} data-testid="fleet-surface-state">{offlineText(m, now) ?? STATE_TEXT[m.state] ?? m.state}</span>
          {#if m.polledAt && m.state === 'unreachable'}
            <!-- Asked, not read: beside "unreachable", a bare "5s ago" says it was there five seconds ago. -->
            <span class="polled" title="When the daemon last asked this machine, and got no answer">last tried {ageText(m.polledAt, now)} ago</span>
          {:else if m.polledAt}
            <span class="polled" title="When the daemon last read this machine">{ageText(m.polledAt, now)} ago</span>
          {/if}
          <FleetSurfaceConnection machine={m} />
        </div>
        {#if m.error}
          <p class="surface-error" class:calm={m.state === 'asleep' || isSilent(m)} data-testid="fleet-surface-error">{m.error}</p>
        {/if}
        {#if m.away}
          <ul class="queues" aria-label="Runs on {m.name} when it last answered" data-testid="fleet-surface-away">
            {#each m.away.runs as run (run.id)}
              <li class="queue">
                <span class="queue-name">{run.name ?? run.id}{run.repo ? ` · ${run.repo}` : ''}</span>
                <span class="queue-depth">{awayText(m.name, run, m.away.lastSeenAt, now)}</span>
              </li>
            {/each}
            {#if m.away.omitted}<li class="queue-depth">and {m.away.omitted} more</li>{/if}
          </ul>
        {/if}
        {#if m.noCoresWhy}
          <p class="queue-depth" data-testid="fleet-surface-no-cores">no cores to give now: {m.noCoresWhy}</p>
        {/if}
        {#if m.clockAheadSeconds}
          <p class="surface-clock" data-testid="fleet-surface-clock">its clock is {ageText(0, Math.abs(m.clockAheadSeconds) * 1000)} {m.clockAheadSeconds > 0 ? 'ahead' : 'behind'}; the times here are corrected</p>
        {/if}
        {#if (m.queues?.length ?? 0) > 0}
          <ul class="queues" aria-label="Queues on {m.name}">
            {#each m.queues ?? [] as q (q.name)}
              <li class="queue" data-testid="fleet-queue">
                <span class="queue-name">{q.name}</span>
                <span class="queue-depth">{q.admittedCount ?? 0} admitted · {q.waitingCount ?? 0} waiting</span>
                {#if q.exclusiveHeld}
                  <span class="badge exclusive" data-testid="fleet-exclusive" title="An exclusive run holds this queue">exclusive</span>
                {/if}
              </li>
            {/each}
          </ul>
        {:else if c.running + c.waiting > 0}
          <div class="queue-depth">{c.running} running · {c.waiting} waiting</div>
        {/if}
        {#each m.leases ?? [] as l (l.resource)}
          <div class="lease-line">lease {l.resource}: {l.held.length}/{l.capacity} held{l.queued.length ? `, ${l.queued.length} waiting` : ''}</div>
        {/each}
        {#if onReserve && (m.queues?.length ?? 0) > 0 && m.state === 'ok'}
          {#if reserveFor === m.name}
            <form class="reserve" onsubmit={submitReserve} aria-label="Reserve on {m.name}">
              <label>Queue
                <select value={rQueue} onchange={(e) => (rQueue = e.currentTarget.value)}>
                  {#each m.queues ?? [] as q (q.name)}<option value={q.name}>{q.name}</option>{/each}
                </select>
              </label>
              <label>Kind
                <select value={rKind} onchange={(e) => (rKind = e.currentTarget.value as FleetKind)}>
                  {#each FLEET_KINDS as k (k)}<option value={k}>{k}</option>{/each}
                </select>
              </label>
              <label>Cores <input type="number" min="0" step="0.5" bind:value={rCores} /></label>
              <label>Memory GB <input type="number" min="0" step="0.5" bind:value={rMem} /></label>
              <label>Slots <input type="number" min="0" step="1" bind:value={rSlots} /></label>
              <label class="wide">Reason <input type="text" required bind:value={rReason} /></label>
              {#if rError}<p class="surface-error" role="alert">{rError}</p>{/if}
              <div class="form-actions">
                <button type="submit" class="fleet-btn" disabled={rBusy || !rReason.trim()}>Reserve</button>
                <button type="button" class="fleet-btn" onclick={() => (reserveFor = null)}>Cancel</button>
              </div>
            </form>
          {:else}
            <button type="button" class="fleet-btn small" onclick={() => openReserve(m)}>Reserve…</button>
          {/if}
        {/if}
      </li>
    {/each}
  </ul>
</article>

<style>
  .host-card.focused {
    border-color: var(--accent);
    box-shadow: 0 0 0 1px var(--accent);
  }

  .host-card:focus {
    outline: none;
  }

  .host-card {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 10px 12px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: var(--surface-raised);
    min-width: 0;
  }

  .host-head {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 4px 10px;
  }

  .host-name {
    margin: 0;
    font-size: var(--fs-title);
    font-weight: 600;
  }

  .host-meta {
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  .bars {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  .surfaces,
  .queues {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .surfaces {
    display: flex;
    flex-direction: column;
    gap: 6px;
    border-top: 1px solid var(--border);
    padding-top: 6px;
  }

  .surface-line {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px 6px;
    font-size: var(--fs-meta);
  }

  .surface-name {
    font-weight: 600;
    color: var(--text-primary);
  }

  .swatch {
    width: 8px;
    height: 8px;
    border-radius: 2px;
    background: var(--seg-color);
  }

  .badge {
    font-size: var(--fs-label);
    padding: 0 5px;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    color: var(--text-muted);
  }

  .badge.exclusive {
    color: var(--tx-warn);
    border-color: var(--st-stalled);
  }

  .state {
    font-weight: 600;
  }

  .state-ok { color: var(--tx-done); }
  .state-stale { color: var(--tx-warn); }
  .state-unreachable { color: var(--tx-error); }
  .state-unreachable.silent,
  .state-no-tman,
  .state-asleep,
  .surface-error.calm { color: var(--text-muted); }

  .polled {
    color: var(--text-subtle);
    margin-left: auto;
  }

  .surface-error {
    margin: 2px 0 0;
    font-size: var(--fs-meta);
    color: var(--tx-error);
    overflow-wrap: anywhere;
  }

  .surface-clock {
    margin: 2px 0 0;
    font-size: var(--fs-meta);
    color: var(--tx-warn);
  }

  .queues {
    padding-left: 14px;
  }

  .queue {
    display: flex;
    flex-wrap: wrap;
    gap: 2px 8px;
    font-size: var(--fs-meta);
  }

  .queue-name {
    color: var(--text-primary);
  }

  .queue-depth,
  .lease-line {
    margin: 0;
    color: var(--text-subtle);
    font-size: var(--fs-meta);
  }

  .reserve {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(110px, 1fr));
    gap: 6px;
    margin-top: 6px;
    font-size: var(--fs-meta);
  }

  .reserve label {
    display: flex;
    flex-direction: column;
    gap: 2px;
    color: var(--text-muted);
  }

  .reserve .wide,
  .reserve .form-actions,
  .reserve .surface-error {
    grid-column: 1 / -1;
  }

  .reserve input,
  .reserve select {
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    padding: 2px 4px;
    font: inherit;
  }

  .form-actions {
    display: flex;
    gap: 6px;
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

  .fleet-btn.small {
    margin-top: 4px;
    align-self: flex-start;
  }

  .fleet-btn:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .fleet-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .fleet-btn:focus-visible,
  .reserve input:focus-visible,
  .reserve select:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
</style>
