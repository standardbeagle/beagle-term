<script lang="ts">
  /**
   * A `table` surface's rows (docs/features/surfaces.md). A cell is text, whatever is in it.
   *
   * A table made at the user's prompt (docs/features/tbl.md), or one whose rows say what they sort by, sorts by its
   * headings. A table whose program waits for the user (`pick`) also has a tick column and "Use ticked rows"; whether it
   * still waits is the daemon's word, never this window's. One tick is in the tab order and the arrows move it, so the
   * button is one Tab away from any row.
   */
  import { sayLater } from '$lib/utils/say-later';
  import { PROMPT_CARRIER, surfaces, type Surface } from '$lib/stores/surfaces.svelte';
  import { tableTicks } from '$lib/stores/table-ticks.svelte';
  import { nextSort, readRows, sortRows, type TableRow, type TableSort } from './surface-table';

  interface Props {
    surface: Surface;
    readOnly?: boolean;
  }

  let { surface, readOnly = false }: Props = $props();

  type Column = { key: string; label: string; align?: 'left' | 'right' | 'center' };
  // A row is either a plain record of cells, or — what a published widget always sends — the typed form
  // {id?, status?, cells, sort?}. `readRows` reads both into one shape.
  const given = $derived(readRows(surface.data.rows));
  const columns = $derived<Column[]>(
    Array.isArray(surface.data.columns)
      ? (surface.data.columns as Array<Column | string>).map((c) => (typeof c === 'string' ? { key: c, label: c } : c))
      : given.length ? Object.keys(given[0].cells).map((k) => ({ key: k, label: k })) : []
  );

  const sortable = $derived(!readOnly && (surface.carrier === PROMPT_CARRIER || given.some((r) => r.sort)));
  let sort = $state<TableSort | null>(null);
  const rows = $derived(sortable ? sortRows(given, sort) : given);
  // Every table of a terminal's prompt has the same name, so another command's table arrives here as an update: what
  // the user sorted by was a column of the last one. The same columns again keep the order.
  const headings = $derived(JSON.stringify(columns.map((c) => [c.key, c.label])));
  $effect.pre(() => {
    void headings;
    sort = null;
  });
  const ariaSort = (c: Column) => (sort?.column !== c.key ? 'none' : sort.descending ? 'descending' : 'ascending');

  const pick = $derived(readOnly ? undefined : surface.pick);
  const waiting = $derived(pick?.state === 'waiting' && surface.state !== 'closed');
  const ticked = $derived<ReadonlySet<string>>(!pick ? new Set() : pick.state === 'returned' ? new Set(pick.rows) : tableTicks.of(pick.id));
  // A row a new post took away is not among them. (Their objects come back in the order the command gave them.)
  const chosen = $derived(rows.flatMap((r) => (r.id !== undefined && ticked.has(r.id) ? [r.id] : [])));
  const all = $derived(rows.length > 0 && chosen.length === rows.length);

  let busy = $state(false);
  let error = $state<string | null>(null);
  // What went wrong belongs to the wait it was said of.
  const pickId = $derived(pick?.id);
  $effect.pre(() => {
    void pickId;
    error = null;
  });
  let body = $state<HTMLElement | null>(null);
  /** The row whose tick is in the tab order. */
  let at = $state<string | null>(null);
  const stop = $derived(rows.some((r) => r.key === at) ? at : rows[0]?.key);

  function tick(row: TableRow, e: MouseEvent) {
    if (!pick || row.id === undefined) return;
    const on = (e.currentTarget as HTMLInputElement).checked;
    const from = e.shiftKey ? rows.findIndex((r) => r.key === at) : -1;
    const to = rows.indexOf(row);
    const range = from < 0 ? [row] : rows.slice(Math.min(from, to), Math.max(from, to) + 1);
    tableTicks.set(pick.id, range.flatMap((r) => (r.id !== undefined ? [r.id] : [])), on);
    at = row.key;
  }

  function onKey(e: KeyboardEvent, i: number) {
    const to = e.key === 'ArrowDown' ? i + 1 : e.key === 'ArrowUp' ? i - 1 : e.key === 'Home' ? 0 : e.key === 'End' ? rows.length - 1 : -1;
    if (e.ctrlKey || e.altKey || e.metaKey || to < 0 || to >= rows.length) return;
    e.preventDefault();
    at = rows[to].key;
    body?.querySelectorAll<HTMLInputElement>('input[type="checkbox"]')[to]?.focus();
  }

  function tickAll(on: boolean) {
    if (pick) tableTicks.set(pick.id, rows.flatMap((r) => (r.id !== undefined ? [r.id] : [])), on);
  }

  async function use() {
    if (!waiting || busy || chosen.length === 0) return;
    busy = true;
    const asked = pickId;
    const name = surface.title || surface.id;
    const said = await surfaces.usePick(surface, chosen);
    if (said && !body?.isConnected) void sayLater(name, said);
    else if (pickId === asked) error = said;
    busy = false;
  }

  function cell(v: unknown): string {
    if (v === null || v === undefined) return '';
    return typeof v === 'object' ? JSON.stringify(v) : String(v);
  }

  /** What a row's tick is called: its first cell with something in it. */
  const rowName = (r: TableRow, i: number) => columns.map((c) => cell(r.cells[c.key]).trim()).find((t) => t) ?? `row ${i + 1}`;

  const standing = $derived.by(() => {
    if (!pick) return '';
    if (pick.state === 'returned') return pick.rows.length === 1 ? '1 row returned to your prompt.' : `${pick.rows.length} rows returned to your prompt.`;
    if (!waiting) return 'The command is no longer waiting. No rows were returned.';
    return chosen.length === 0 ? 'Tick the rows you want to return.' : `${chosen.length} of ${rows.length} ticked`;
  });
</script>

<div class="table-wrap">
  <table>
    <thead>
      <tr>
        {#if pick}
          <th class="tick">
            <input type="checkbox" aria-label="Tick all rows" data-testid="tick-all" disabled={!waiting}
              checked={all} indeterminate={!all && chosen.length > 0} onchange={(e) => tickAll(e.currentTarget.checked)} />
          </th>
        {/if}
        {#each columns as c (c.key)}
          <th style:text-align={c.align} aria-sort={sortable ? ariaSort(c) : undefined}>
            {#if sortable}
              <button type="button" class="sort" title="Sort by {c.label}" onclick={() => (sort = nextSort(sort, c.key))}
                >{c.label}<span class="arrow" aria-hidden="true">{sort?.column !== c.key ? '' : sort.descending ? '▾' : '▴'}</span></button>
            {:else}{c.label}{/if}
          </th>
        {/each}
      </tr>
    </thead>
    <tbody bind:this={body}>
      <!-- Keyed by the row's own id when it has one: a republish moves and updates rows in place. -->
      {#each rows as row, i (row.key)}
        <tr data-status={row.status} data-row-id={row.id} class:ticked={!!pick && row.id !== undefined && ticked.has(row.id)}>
          {#if pick}
            <td class="tick">
              <input type="checkbox" aria-label="Tick {rowName(row, i)}" disabled={!waiting} tabindex={row.key === stop ? 0 : -1}
                checked={row.id !== undefined && ticked.has(row.id)} onclick={(e) => tick(row, e)} onkeydown={(e) => onKey(e, i)} />
            </td>
          {/if}
          {#each columns as c, ci (c.key)}
            <td style:text-align={c.align}>
              {#if ci === 0 && row.status}<span class="status-dot" role="img" title={row.status} aria-label={row.status}></span>{/if}
              {cell(row.cells[c.key])}
            </td>
          {/each}
        </tr>
      {/each}
    </tbody>
  </table>
</div>
{#if pick}
  <div class="use" data-testid="table-pick" data-state={waiting ? 'waiting' : pick.state}>
    <button type="button" class="primary" data-testid="use-ticked" disabled={!waiting || busy || chosen.length === 0} onclick={use}>Use ticked rows</button>
    <span class="standing" role="status">{standing}</span>
  </div>
  {#if error}<div class="error" role="alert">{error}</div>{/if}
{/if}

<style>
  .table-wrap {
    overflow: auto;
    min-height: 0;
  }
  table {
    border-collapse: collapse;
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
  }
  th,
  td {
    padding: 2px 8px;
    border-bottom: 1px solid var(--border-color);
    text-align: left;
    white-space: nowrap;
  }
  th {
    position: sticky;
    top: 0;
    z-index: 1;
    background: var(--bg-primary);
    color: var(--fg-muted);
    font-weight: 600;
  }
  .sort {
    padding: 0;
    border: none;
    background: none;
    color: inherit;
    font: inherit;
    cursor: pointer;
  }
  .sort:hover {
    color: var(--fg-primary);
  }
  .arrow {
    display: inline-block;
    width: 1.2ch;
    text-align: center;
  }
  .tick {
    width: 1px;
    padding-right: 2px;
  }
  .tick input {
    display: block;
    margin: 0;
    accent-color: var(--accent);
  }
  tr.ticked td {
    background: color-mix(in srgb, var(--accent) 14%, transparent);
  }
  /* A row's status (a published widget's rows): a dot in its first cell, and a tint for errors. */
  .status-dot {
    display: inline-block;
    width: 7px;
    height: 7px;
    margin-right: 6px;
    border-radius: 50%;
    vertical-align: middle;
    background: var(--fg-muted);
  }
  [data-status='ok'] .status-dot {
    background: var(--accent-green);
  }
  [data-status='info'] .status-dot {
    background: var(--accent-blue);
  }
  [data-status='warn'] .status-dot {
    background: var(--accent-yellow);
  }
  [data-status='error'] .status-dot {
    background: var(--accent-red);
  }
  tr[data-status='error'] td {
    color: var(--accent-red);
  }
  tr[data-status='muted'] td {
    color: var(--fg-muted);
  }
  .use {
    flex: none;
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 6px 8px;
    border-top: 1px solid var(--border-color);
  }
  .use button {
    flex: none;
    padding: 3px 10px;
    border: 1px solid var(--accent);
    border-radius: 3px;
    background: var(--accent);
    color: var(--bg-primary);
    font-size: calc(12 * var(--px));
    cursor: pointer;
  }
  .use button:disabled {
    border-color: var(--border-color);
    background: var(--bg-secondary);
    color: var(--fg-muted);
    cursor: default;
  }
  button:focus-visible,
  input:focus-visible {
    outline: 2px solid var(--accent);
    outline-offset: 1px;
  }
  .standing {
    min-width: 0;
    color: var(--fg-muted);
  }
  .error {
    padding: 0 8px 4px;
    color: var(--accent-red);
  }
</style>
