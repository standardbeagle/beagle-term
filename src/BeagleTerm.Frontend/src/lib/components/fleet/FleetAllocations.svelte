<script lang="ts">
  /**
   * Every booking the daemon reported, filterable by kind, machine, agent and state, sortable by
   * any column. Waiting runs come first by default, in queue order. The actions on a row are the
   * ones the daemon offers for it (`allocationActions`); pressing one goes to the panel, which asks
   * the user before anything ends.
   *
   * A table on a wide panel; below ~640px each row becomes a stacked card (a container query), so
   * nothing scrolls sideways in a narrow window.
   */
  import type { FleetAllocation } from '$lib/types/fleet';
  import {
    ageText, allocationActions, allocationAgent, allocationChips, allocationInside, allocationOrigin, allocationOriginTitle, allocationTitle, coresText, distinct, overuseText, overuseTitle, stuckText, stuckTitle,
    filterAllocations, memText, sortAllocations, type AllocationSortKey
  } from '$lib/utils/fleet-view';

  interface Props {
    allocations: FleetAllocation[];
    now: number;
    onCancel: (a: FleetAllocation) => void;
    onUnreserve: (a: FleetAllocation) => void;
    /** Ids with an action in flight: their buttons wait. */
    busy?: ReadonlySet<string>;
    /** Bookings the daemon did not send (the list is bounded). */
    omitted?: number;
  }

  let { allocations, now, onCancel, onUnreserve, busy = new Set(), omitted = 0 }: Props = $props();

  let kind = $state('');
  let machine = $state('');
  let agent = $state('');
  let stateFilter = $state('');
  let text = $state('');
  let sortKey = $state<AllocationSortKey | null>(null);
  let sortDir = $state<'asc' | 'desc'>('asc');

  const kinds = $derived(distinct(allocations.map((a) => a.kind)));
  const machines = $derived(distinct(allocations.map((a) => a.machine)));
  const agents = $derived(distinct(allocations.map((a) => allocationAgent(a))));
  const states = $derived(distinct(allocations.map((a) => a.state)));

  const rows = $derived(
    sortAllocations(filterAllocations(allocations, { kind, machine, agent, state: stateFilter, text }), sortKey, sortDir, now)
  );
  /** How many rows are drawn before "show all": hundreds of queued runs would be thousands of cells. */
  const ROWS_SHOWN = 100;
  let showAll = $state(false);
  const drawn = $derived(showAll || rows.length <= ROWS_SHOWN ? rows : rows.slice(0, ROWS_SHOWN));
  const filtering = $derived(!!(kind || machine || agent || stateFilter || text.trim()));

  const COLUMNS: Array<{ key: AllocationSortKey; label: string; numeric?: boolean }> = [
    { key: 'title', label: 'Program' },
    { key: 'kind', label: 'Kind' },
    { key: 'machine', label: 'Machine' },
    { key: 'agent', label: 'Agent' },
    { key: 'state', label: 'State' },
    { key: 'cores', label: 'Cores', numeric: true },
    { key: 'memMb', label: 'Mem', numeric: true },
    { key: 'slots', label: 'Slots', numeric: true },
    { key: 'peak', label: 'Peak', numeric: true },
    { key: 'position', label: 'Wait #', numeric: true },
    { key: 'age', label: 'Age', numeric: true }
  ];

  function sortBy(key: AllocationSortKey) {
    if (sortKey === key) {
      if (sortDir === 'asc') sortDir = 'desc';
      else { sortKey = null; sortDir = 'asc'; }
    } else {
      sortKey = key;
      sortDir = 'asc';
    }
  }

  function ariaSort(key: AllocationSortKey): 'ascending' | 'descending' | 'none' {
    return sortKey !== key ? 'none' : sortDir === 'asc' ? 'ascending' : 'descending';
  }

  function clearFilters() {
    kind = machine = agent = stateFilter = text = '';
  }

  function peak(a: FleetAllocation): string {
    const current = a.currentCores !== undefined && a.state === 'running' ? `now ${coresText(a.currentCores)}c` : '';
    return [current, a.peakCores !== undefined ? `${coresText(a.peakCores)}c` : '', a.peakMemMb !== undefined ? memText(a.peakMemMb) : '']
      .filter(Boolean).join(' / ');
  }
</script>

<div class="allocs" data-testid="fleet-allocations">
  <div class="filters" role="group" aria-label="Filter allocations">
    <label>Kind
      <select value={kind} onchange={(e) => (kind = e.currentTarget.value)} data-testid="fleet-filter-kind">
        <option value="">all</option>
        {#each kinds as k (k)}<option value={k}>{k}</option>{/each}
      </select>
    </label>
    <label>Machine
      <select value={machine} onchange={(e) => (machine = e.currentTarget.value)} data-testid="fleet-filter-machine">
        <option value="">all</option>
        {#each machines as m (m)}<option value={m}>{m}</option>{/each}
      </select>
    </label>
    <label>Agent
      <select value={agent} onchange={(e) => (agent = e.currentTarget.value)} data-testid="fleet-filter-agent">
        <option value="">all</option>
        {#each agents as a (a)}<option value={a}>{a}</option>{/each}
      </select>
    </label>
    <label>State
      <select value={stateFilter} onchange={(e) => (stateFilter = e.currentTarget.value)} data-testid="fleet-filter-state">
        <option value="">all</option>
        {#each states as s (s)}<option value={s}>{s}</option>{/each}
      </select>
    </label>
    <label class="search">Find
      <input type="search" bind:value={text} placeholder="program, label…" data-testid="fleet-filter-text" />
    </label>
    {#if filtering}
      <button type="button" class="fleet-btn" onclick={clearFilters}>Clear</button>
    {/if}
  </div>

  <p class="count" aria-live="polite">{rows.length} of {allocations.length}{omitted > 0 ? `, and ${omitted} more not listed here` : ''}</p>

  {#if rows.length === 0}
    <p class="empty">{allocations.length === 0 ? 'Nothing is booked anywhere.' : 'No allocation matches.'}</p>
  {:else}
    <table>
      <thead>
        <tr>
          {#each COLUMNS as col (col.key)}
            <th scope="col" aria-sort={ariaSort(col.key)} class:numeric={col.numeric}>
              <button type="button" class="sort" onclick={() => sortBy(col.key)}>
                {col.label}<span class="arrow" aria-hidden="true">{sortKey === col.key ? (sortDir === 'asc' ? '▲' : '▼') : ''}</span>
              </button>
            </th>
          {/each}
          <th scope="col"><span class="sr-only">Actions</span></th>
        </tr>
      </thead>
      <tbody>
        {#each drawn as a (a.machine + '/' + a.id)}
          {@const actions = allocationActions(a)}
          {@const inside = allocationInside(a, allocations)}
          <tr data-testid="fleet-allocation-row" data-allocation-id={a.id} data-state={a.state}>
            <td data-label="Program" class="title">
              <span class="program">{allocationTitle(a)}</span>
              {#if inside}<span class="chip" data-testid="fleet-inside" title="A part of that run: it uses that run's booking and books nothing itself">{inside}</span>{/if}
              {#if a.exclusive}<span class="chip warn">exclusive</span>{/if}
              {#if a.hold}<span class="chip">hold</span>{/if}
              {#if a.service}<span class="chip">service</span>{/if}
              {#if a.overuse}
                <span class="chip warn" class:severe={a.overuse.severe} data-testid="fleet-overuse" data-stage={a.overuse.stage}
                  data-incident={a.overuse.incident} title={overuseTitle(a)}>over booking: {overuseText(a)}</span>
              {/if}
              {#if a.stuck}
                <span class="chip warn" data-testid="fleet-stuck" data-stage={a.stuck.stage} data-incident={a.stuck.incident}
                  title={stuckTitle(a, now)}>{stuckText(a, now)}</span>
              {/if}
              {#each allocationChips(a) as [k, v] (k)}
                <span class="chip" title="{k}={v}">{k}={v}</span>
              {/each}
              {#if allocationOrigin(a)}
                <span class="origin" class:unknown={a.origin?.method === 'unknown'} data-testid="fleet-origin"
                  data-method={a.origin?.method} title={allocationOriginTitle(a)}>{allocationOrigin(a)}</span>
              {/if}
            </td>
            <td data-label="Kind">{a.kind}</td>
            <td data-label="Machine">{a.machine}{a.queue ? ` / ${a.queue}` : ''}</td>
            <td data-label="Agent">{allocationAgent(a)}</td>
            <td data-label="State"><span class="state state-{a.state}">{a.state}</span></td>
            <td data-label="Cores" class="numeric">{coresText(a.cores)}</td>
            <td data-label="Mem" class="numeric">{memText(a.memMb)}</td>
            <td data-label="Slots" class="numeric">{a.slots ?? ''}</td>
            <td data-label="Peak" class="numeric">{peak(a)}</td>
            <td data-label="Wait #" class="numeric">{a.state === 'waiting' || a.state === 'queued' ? (a.position ?? '') : ''}</td>
            <td data-label="Age" class="numeric">{ageText(a.admittedAt ?? a.queuedAt, now)}</td>
            <td class="actions">
              {#if actions.includes('unreserve')}
                <button type="button" class="fleet-btn" disabled={busy.has(a.id)} onclick={() => onUnreserve(a)}
                  aria-label="Unreserve {allocationTitle(a)} on {a.machine}">Unreserve</button>
              {/if}
              {#if actions.includes('cancel')}
                <button type="button" class="fleet-btn danger" disabled={busy.has(a.id)} onclick={() => onCancel(a)}
                  data-testid="fleet-cancel"
                  aria-label="Cancel {allocationTitle(a)} on {a.machine}">Cancel</button>
              {/if}
            </td>
          </tr>
        {/each}
      </tbody>
    </table>
    {#if rows.length > ROWS_SHOWN}
      <button type="button" class="fleet-btn" data-testid="fleet-allocations-show-all" aria-expanded={showAll}
        onclick={() => (showAll = !showAll)}>{showAll ? 'Show fewer' : `Show all ${rows.length}`}</button>
    {/if}
  {/if}
</div>

<style>
  .allocs {
    container-type: inline-size;
    display: flex;
    flex-direction: column;
    gap: 6px;
    min-width: 0;
  }

  .filters {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-end;
    gap: 6px 10px;
    font-size: var(--fs-meta);
  }

  .filters label {
    display: flex;
    flex-direction: column;
    gap: 2px;
    color: var(--text-muted);
  }

  .filters .search {
    flex: 1;
    min-width: 120px;
  }

  select,
  input {
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    padding: 2px 4px;
    font: inherit;
  }

  .count,
  .empty {
    margin: 0;
    font-size: var(--fs-meta);
    color: var(--text-subtle);
  }

  table {
    width: 100%;
    border-collapse: collapse;
    font-size: var(--fs-meta);
  }

  th,
  td {
    text-align: left;
    padding: 4px 6px;
    border-bottom: 1px solid var(--border);
    vertical-align: top;
  }

  th {
    font-weight: 600;
    color: var(--text-muted);
    white-space: nowrap;
  }

  .numeric {
    text-align: right;
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }

  .sort {
    background: none;
    border: none;
    color: inherit;
    font: inherit;
    cursor: pointer;
    padding: 0;
  }

  .arrow {
    font-size: 0.8em;
    margin-left: 2px;
  }

  .title {
    min-width: 0;
  }

  .program {
    font-family: var(--font-mono);
    color: var(--text-primary);
    margin-right: 4px;
    overflow-wrap: anywhere;
  }

  .chip {
    display: inline-block;
    font-size: var(--fs-label);
    padding: 0 5px;
    margin: 1px 2px 1px 0;
    border: 1px solid var(--border-strong);
    border-radius: 8px;
    color: var(--text-muted);
    max-width: 22ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    vertical-align: middle;
  }

  .chip.warn {
    color: var(--tx-warn);
    border-color: var(--st-stalled);
  }

  .chip.warn.severe {
    color: var(--tx-error);
  }

  .origin {
    display: block;
    font-size: var(--fs-label);
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }

  .origin.unknown {
    color: var(--text-muted);
    font-style: italic;
  }

  .state {
    font-weight: 600;
  }

  .state-waiting,
  .state-queued { color: var(--tx-warn); }
  .state-running,
  .state-admitted,
  .state-held { color: var(--text-primary); }
  .state-exited { color: var(--text-subtle); font-weight: 400; }

  .actions {
    white-space: nowrap;
    text-align: right;
  }

  .fleet-btn {
    background: none;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    color: var(--text-primary);
    cursor: pointer;
    font: inherit;
    padding: 1px 8px;
  }

  .fleet-btn.danger {
    color: var(--tx-error);
  }

  .fleet-btn:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .fleet-btn:disabled {
    opacity: 0.5;
    cursor: default;
  }

  .fleet-btn:focus-visible,
  .sort:focus-visible,
  select:focus-visible,
  input:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
  }

  /* Narrow: each row is a card of label/value pairs. */
  @container (max-width: 640px) {
    thead {
      position: absolute;
      width: 1px;
      height: 1px;
      overflow: hidden;
      clip: rect(0 0 0 0);
    }

    table,
    tbody,
    tr,
    td {
      display: block;
      width: 100%;
    }

    tr {
      border: 1px solid var(--border);
      border-radius: 6px;
      margin-bottom: 6px;
      padding: 4px 0;
    }

    td {
      border-bottom: none;
      padding: 1px 8px;
      text-align: left;
      white-space: normal;
    }

    td[data-label]:not(.title)::before {
      content: attr(data-label) ': ';
      color: var(--text-subtle);
    }

    td:empty {
      display: none;
    }

    .actions {
      text-align: left;
      padding-top: 4px;
    }
  }
</style>
