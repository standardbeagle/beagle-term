<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { createGridState } from '$lib/utils/grid-state.svelte';
  import GridPager from './GridPager.svelte';
  import {
    processColumns as columns,
    statusColor,
    getCellValue,
    cpuBarWidth,
    sortItems,
  } from '$lib/utils/process-grid';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  interface ProcessItem {
    Name: string;
    Id: number;
    CpuPercent: number;
    MemoryResident: number;
    ThreadCount: number;
    HandleCount: number;
    User: string | null;
    Uptime: string | null;
    Status: string;
    TreeDepth?: number;
    Threads?: ThreadItem[];
  }

  interface ThreadItem {
    Id: number;
    State: string;
    CpuTime: string;
    Priority: number;
    WaitReason: string | null;
  }

  const items = $derived((data.Items as ProcessItem[]) ?? []);
  const itemCount = $derived((data.ItemCount as number) ?? items.length);
  const error = $derived((data.Error as string | null) ?? null);

  // The status column is a coloured dot; it has no useful order.
  const grid = createGridState((key) => key === 'Status');

  // Expanded rows (thread sub-rows)
  let expandedRows = $state<Set<number>>(new Set());

  const sortedItems = $derived(sortItems(items, grid.column, grid.direction));
  const totalPages = $derived(grid.totalPages(sortedItems.length));
  const pagedItems = $derived(grid.pageOf(sortedItems));

  function toggleExpand(pid: number) {
    const next = new Set(expandedRows);
    if (next.has(pid)) {
      next.delete(pid);
    } else {
      next.add(pid);
    }
    expandedRows = next;
  }
</script>

<div class="widget process-grid">
  <div class="stats-row">
    {#if error}
      <span class="stat-error">{error}</span>
    {:else}
      <span class="stat-info">{itemCount} processes</span>
    {/if}
  </div>

  {#if !error && items.length > 0}
    <div class="grid-container">
      <table class="data-grid">
        <thead>
          <tr>
            {#each columns as col}
              <th
                class:numeric={col.numeric}
                class:status-col={col.key === 'Status'}
                onclick={() => grid.toggle(col.key)}
              >
                {col.label}<span class="sort-indicator">{grid.indicator(col.key)}</span>
              </th>
            {/each}
          </tr>
        </thead>
        <tbody>
          {#each pagedItems as item, i}
            {@const hasThreads = item.Threads && item.Threads.length > 0}
            {@const isExpanded = expandedRows.has(item.Id)}
            <tr
              class:alt-row={i % 2 === 1}
              class:expandable={hasThreads}
              onclick={() => hasThreads && toggleExpand(item.Id)}
            >
              {#each columns as col}
                {#if col.key === 'Status'}
                  <td class="status-col">
                    <span class="status-dot" style="background-color: {statusColor(item.Status)};"></span>
                  </td>
                {:else if col.key === 'Name'}
                  <td
                    style={item.TreeDepth ? `padding-left: ${10 + item.TreeDepth * 16}px` : undefined}
                  >
                    {#if hasThreads}
                      <span class="expand-chevron">{isExpanded ? '\u25BC' : '\u25B6'}</span>
                    {/if}
                    {item.Name}
                  </td>
                {:else if col.key === 'CpuPercent'}
                  {@const cpu = typeof item.CpuPercent === 'number' && Number.isFinite(item.CpuPercent) ? item.CpuPercent : null}
                  <td class="numeric cpu-cell">
                    <!-- A row with no CPU figure (a ps row, a process that exited mid-read) is "-":
                         calling toFixed on it threw and took the whole grid down. -->
                    <span class="cpu-value">{cpu === null ? '-' : `${count(cpu, 1)}%`}</span>
                    <span class="cpu-bar-track">
                      <span class="cpu-bar-fill" style="width: {cpuBarWidth(cpu ?? 0)}%;"></span>
                    </span>
                  </td>
                {:else}
                  <td
                    class:numeric={col.numeric}
                  >
                    {getCellValue(item as unknown as Record<string, unknown>, col.key)}
                  </td>
                {/if}
              {/each}
            </tr>
            {#if isExpanded && item.Threads}
              {#each item.Threads as thread}
                <tr class="thread-row">
                  <td></td>
                  <td class="thread-name">Thread {thread.Id}</td>
                  <td class="numeric">{thread.Id}</td>
                  <td class="numeric">{thread.CpuTime ?? '-'}</td>
                  <td></td>
                  <td class="numeric">{thread.Priority}</td>
                  <td></td>
                  <td>{thread.State}{thread.WaitReason ? ` (${thread.WaitReason})` : ''}</td>
                  <td></td>
                </tr>
              {/each}
            {/if}
          {/each}
        </tbody>
      </table>
    </div>

    <div class="footer-section">
      <span class="footer-info">{itemCount} processes</span>
      <GridPager {grid} {totalPages} />
    </div>
  {/if}
</div>

<style>
  .process-grid {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  .stats-row {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .stat-info {
    color: var(--fg-primary);
    font-weight: 600;
  }

  .stat-error {
    color: var(--intent-error);
    font-weight: 500;
  }

  .grid-container {
    overflow-x: auto;
    max-height: 400px;
    overflow-y: auto;
  }

  .data-grid {
    width: 100%;
    border-collapse: collapse;
    font-size: 0.9em;
  }

  .data-grid thead {
    position: sticky;
    top: 0;
    z-index: 1;
  }

  .data-grid th {
    padding: 4px 10px;
    text-align: left;
    background-color: var(--bg-tertiary);
    color: var(--fg-secondary);
    font-weight: 600;
    border-bottom: 1px solid var(--border-color);
    white-space: nowrap;
    cursor: pointer;
    user-select: none;
  }

  .data-grid th:hover {
    color: var(--fg-primary);
  }

  .data-grid th.numeric {
    text-align: right;
  }

  .data-grid th.status-col {
    width: 20px;
    cursor: default;
  }

  .sort-indicator {
    font-size: 0.7em;
    color: var(--accent);
  }

  .data-grid td {
    padding: 3px 10px;
    color: var(--fg-primary);
    border-bottom: 1px solid color-mix(in srgb, var(--border-color) 40%, transparent);
    white-space: nowrap;
    max-width: 300px;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .data-grid td.numeric {
    text-align: right;
  }

  .status-col {
    width: 20px;
    text-align: center;
  }

  .status-dot {
    display: inline-block;
    width: 6px;
    height: 6px;
    border-radius: 50%;
  }

  .expand-chevron {
    font-size: 0.65em;
    color: var(--fg-muted);
    margin-right: 4px;
  }

  .expandable {
    cursor: pointer;
  }

  .expandable:hover {
    background-color: color-mix(in srgb, var(--bg-tertiary) 50%, transparent);
  }

  .cpu-cell {
    display: flex;
    align-items: center;
    gap: 6px;
    justify-content: flex-end;
  }

  .cpu-value {
    flex-shrink: 0;
    min-width: 3.5em;
    text-align: right;
  }

  .cpu-bar-track {
    width: 40px;
    height: 4px;
    background-color: color-mix(in srgb, var(--border-color) 60%, transparent);
    border-radius: 2px;
    overflow: hidden;
    flex-shrink: 0;
  }

  .cpu-bar-fill {
    display: block;
    height: 100%;
    background-color: var(--accent);
    border-radius: 2px;
    transition: width 0.15s ease;
  }

  .thread-row {
    background-color: color-mix(in srgb, var(--bg-tertiary) 50%, transparent);
  }

  .thread-row td {
    font-size: 0.9em;
    color: var(--fg-secondary);
    border-bottom: 1px solid color-mix(in srgb, var(--border-color) 20%, transparent);
  }

  .thread-name {
    padding-left: 26px;
  }

  .alt-row {
    background-color: color-mix(in srgb, var(--bg-tertiary) 30%, transparent);
  }

  .footer-section {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 6px 12px;
    border-top: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .footer-info {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

</style>
