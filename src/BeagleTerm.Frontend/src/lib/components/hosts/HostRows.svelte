<script lang="ts">
  /**
   * One physical machine as rows: a row per host that runs on it (this computer and its WSL distros, a
   * remote box and its distro), kept together and joined in the gutter by a connector carrying the
   * machine's name and combined cap. A machine with one host is a plain row with no connector. Each row
   * keeps its own name, state, measured CPU and memory and, when known, what it booked and its share, so
   * a row that is unreachable or over its share stands out on its own; when a row is over its share the
   * connector says the machine is out of balance.
   *
   * Under a row, its containers (they share that host's capacity) as a collapsible group joined to the
   * row: the header totals their use against the row's capacity; each container shows its use and its
   * limit, or "no limit", flagged. The group opens by itself when uncapped containers take a real share
   * (host-rows.ts CONTAINER_FLAG_*). `compact` is the dock's form: the same rows, less detail.
   */
  import type { Snippet } from 'svelte';
  import {
    ageLabel, capText, coresLabel, limitText, measureText, memLabel, type HostGroupView, type HostRowView
  } from './host-rows';

  interface Props {
    group: HostGroupView;
    now: number;
    compact?: boolean;
    /** Anything a caller adds under a row (queues, a reserve form). */
    extra?: Snippet<[HostRowView]>;
  }

  let { group, now, compact = false, extra }: Props = $props();

  /** Rows whose container group the user opened or closed; otherwise a group is open when flagged. */
  let toggled = $state<Record<string, boolean>>({});

  function isOpen(r: HostRowView): boolean {
    return toggled[r.id] ?? r.containers?.flagged ?? false;
  }

  function toggle(r: HostRowView) {
    toggled = { ...toggled, [r.id]: !isOpen(r) };
  }

  const paired = $derived(group.rows.length > 1);
  const overRows = $derived(group.rows.filter((r) => (r.over?.length ?? 0) > 0).map((r) => r.name));
  const connectorText = $derived([group.name, capText(group)].filter(Boolean).join(' · '));

  function shareText(r: HostRowView): string {
    if (!r.share) return '';
    const pct = `${Math.round(r.share.fraction * 100)}%`;
    const abs = [r.share.cores !== undefined ? `${coresLabel(r.share.cores)} cores` : '', r.share.memMb !== undefined ? memLabel(r.share.memMb) : '']
      .filter(Boolean).join(' · ');
    return abs ? `share ${pct} (${abs})` : `share ${pct}`;
  }

  function containersText(r: HostRowView): string {
    const c = r.containers!;
    const n = `${c.items.length} container${c.items.length === 1 ? '' : 's'}`;
    const use = [`${coresLabel(c.totalCores)} cores`, memLabel(c.totalMemMb)].join(' · ');
    const of = r.capCores !== undefined ? ` of ${coresLabel(r.capCores)}` : '';
    const uncapped = c.items.filter((i) => i.uncapped).length;
    return `${n} · ${use}${of}${uncapped ? ` · ${uncapped} with no limit` : ''}`;
  }
</script>

<div class="host-group" class:paired class:compact class:imbalanced={group.imbalanced} data-testid="host-group" data-host-group={group.name}
  data-imbalanced={group.imbalanced || undefined}>
  {#if paired}
    <div class="connector" data-testid="host-connector" title="These share one machine and its capacity">
      <span class="connector-label">{connectorText}</span>
      {#if group.imbalanced}
        <span class="imbalance" data-testid="host-imbalance">out of balance: {overRows.join(', ')} over {overRows.length === 1 ? 'its' : 'their'} share</span>
      {/if}
    </div>
  {/if}
  <ul class="rows" aria-label={paired ? `Hosts sharing ${group.name}` : `Host ${group.name}`}>
    {#each group.rows as r (r.id)}
      {@const over = (r.over?.length ?? 0) > 0}
      <li class="row" class:over class:down={r.state !== 'ok'} data-testid="host-row" data-row={r.id} data-state={r.state}
        data-measured={r.measured.state} data-over={over || undefined}>
        <div class="line">
          <span class="name">{r.name}</span>
          {#if r.tag}<span class="badge">{r.tag}</span>{/if}
          {#if r.state !== 'ok'}<span class="state" data-testid="host-row-state">{r.state}</span>{/if}
          <span class="measured" class:unknown={r.measured.state === 'unknown'} class:stale={r.measured.state === 'stale'}
            data-testid="host-row-measured" title={r.measured.reason ?? r.measured.source ?? ''}>{measureText(r.measured, now)}</span>
          {#if !compact && r.booked}<span class="muted" data-testid="host-row-booked">booked {coresLabel(r.booked.cores)} cores · {memLabel(r.booked.memMb)}</span>{/if}
          {#if r.share}<span class="muted" data-testid="host-row-share">{shareText(r)}</span>{/if}
          {#if over}<span class="over-badge" data-testid="host-row-over">over its share ({r.over!.join(', ')})</span>{/if}
          {#if !compact && r.measured.background}
            <span class="muted" data-testid="host-row-background" title="Load nobody booked: services, your own work">background (unbooked) {coresLabel(r.measured.background.cores)} cores · {memLabel(r.measured.background.memMb)}</span>
          {/if}
        </div>
        {#if r.error}<p class="error" data-testid="host-row-error">{r.error}</p>{/if}
        {#if !compact && r.measured.state === 'unknown' && r.measured.reason && !r.error}<p class="why">{r.measured.reason}</p>{/if}
        {#if !compact && r.peerError}<p class="error" data-testid="host-row-peer-error">cannot read its sibling's bookings: {r.peerError}</p>{/if}
        {#if !compact && r.measured.secondhand && r.measured.detail}<p class="why" data-testid="host-row-secondhand">read secondhand: {r.measured.detail}</p>{/if}
        {#if !compact && r.peerNote}<p class="why" data-testid="host-row-peer-note">sees its sibling secondhand: {r.peerNote}</p>{/if}
        {#if r.containers}
          {@const open = isOpen(r)}
          <div class="containers" class:flagged={r.containers.flagged} data-testid="host-containers" data-flagged={r.containers.flagged || undefined}>
            <button type="button" class="containers-head" aria-expanded={open} onclick={() => toggle(r)}
              title="Containers share {r.name}'s capacity; one with no limit competes with everything else (as of {ageLabel(r.containers.at, now)} ago)">
              <span aria-hidden="true">{open ? '▾' : '▸'}</span> {containersText(r)}
            </button>
            {#if open}
              <ul class="container-rows" aria-label="Containers on {r.name}">
                {#each r.containers.items as c (c.id)}
                  <li class="container" class:uncapped={c.uncapped} data-testid="host-container" data-uncapped={c.uncapped || undefined}>
                    <span class="name">{c.name}</span>
                    <span class="muted">{c.cpuCores !== undefined ? `${coresLabel(c.cpuCores)} cores` : 'cpu unknown'} · {c.memMb !== undefined ? memLabel(c.memMb) : 'memory unknown'}</span>
                    <span class="limit" class:none={c.uncapped}>{limitText(c)}</span>
                  </li>
                {/each}
              </ul>
            {/if}
          </div>
        {/if}
        {@render extra?.(r)}
      </li>
    {/each}
  </ul>
</div>

<style>
  .host-group {
    display: flex;
    flex-direction: column;
    gap: 2px;
    font-size: var(--fs-meta);
    min-width: 0;
  }

  .connector {
    display: flex;
    flex-wrap: wrap;
    gap: 2px 8px;
    align-items: baseline;
    color: var(--text-muted);
    font-weight: 600;
  }

  /* The bracket: the rows of one machine hang off a line in the gutter. */
  .paired .rows {
    border-left: 2px solid var(--border-strong);
    margin-left: 4px;
    padding-left: 8px;
  }

  .imbalanced .rows {
    border-left-color: var(--intent-warning);
    border-left-style: dashed;
  }

  .imbalance,
  .over-badge {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .rows,
  .container-rows {
    list-style: none;
    margin: 0;
    padding: 0;
  }

  .row {
    padding: 2px 0;
    min-width: 0;
  }

  .row + .row {
    border-top: 1px dotted var(--border);
  }

  .line {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 2px 8px;
  }

  .name {
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .badge {
    border: 1px solid var(--border);
    border-radius: 3px;
    padding: 0 4px;
    color: var(--text-muted);
  }

  .state {
    color: var(--tx-error);
  }

  .measured {
    font-variant-numeric: tabular-nums;
  }

  .measured.unknown,
  .measured.stale {
    color: var(--text-subtle);
    font-style: italic;
  }

  .muted,
  .why {
    color: var(--text-subtle);
  }

  .why,
  .error {
    margin: 0;
  }

  .error {
    color: var(--tx-error);
  }

  .containers {
    margin: 2px 0 0 6px;
    padding-left: 8px;
    border-left: 1px solid var(--border);
  }

  .containers.flagged {
    border-left: 2px solid var(--intent-warning);
  }

  .containers-head {
    background: none;
    border: none;
    padding: 0;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
    text-align: left;
  }

  .containers.flagged .containers-head {
    color: var(--intent-warning);
  }

  .containers-head:focus-visible {
    outline: 2px solid var(--focus-ring);
  }

  .container {
    display: flex;
    flex-wrap: wrap;
    gap: 2px 8px;
  }

  .limit.none {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .compact {
    font-size: 11px;
  }

  .compact .row {
    padding: 0;
  }
</style>
