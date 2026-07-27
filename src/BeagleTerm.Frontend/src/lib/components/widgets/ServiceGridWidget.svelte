<script lang="ts">
  import {
    detectViewType,
    columnsForView,
    viewLabel,
    statusColor,
    startTypeBadgeColor,
    logLevelColor,
    cpuBarWidth,
    getServiceCellValue,
    getLogCellValue,
    sortIndicator as sortIndicatorFn,
    sortItems,
  } from '$lib/utils/service-grid';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  interface ServiceItem {
    Name: string;
    DisplayName: string | null;
    Status: string;
    StartType: string;
    Target: string;
    Pid: number | null;
    Uptime: string | null;
    MemoryBytes: number | null;
    CpuPercent: number | null;
    Ports: number[];
    Description: string | null;
    User: string | null;
    ExecStart: string | null;
    RestartCount: number | null;
    HealthStatus: string | null;
  }

  interface LogItem {
    Timestamp: string;
    Level: string;
    Message: string;
    Unit: string | null;
  }

  const items = $derived((data.Items as (ServiceItem | LogItem)[]) ?? []);
  const itemCount = $derived((data.ItemCount as number) ?? items.length);
  const error = $derived((data.Error as string | null) ?? null);

  const viewType = $derived(detectViewType(items as unknown as Record<string, unknown>[]));
  const columns = $derived(columnsForView(viewType));

  // Sort state
  let sortColumn = $state<string | null>(null);
  let sortDirection = $state<'asc' | 'desc'>('asc');

  // Pagination state
  const pageSize = 50;
  let currentPage = $state(0);

  const sortedItems = $derived(sortItems(
    items as unknown as Record<string, unknown>[],
    sortColumn,
    sortDirection,
  ));

  const totalPages = $derived(Math.max(1, Math.ceil(sortedItems.length / pageSize)));
  const pagedItems = $derived(sortedItems.slice(currentPage * pageSize, (currentPage + 1) * pageSize));

  function toggleSort(colKey: string) {
    if (viewType === 'service' && colKey === 'Status') return;
    if (sortColumn === colKey) {
      sortDirection = sortDirection === 'asc' ? 'desc' : 'asc';
    } else {
      sortColumn = colKey;
      sortDirection = 'asc';
    }
    currentPage = 0;
  }

  function sortIndicator(colKey: string): string {
    return sortIndicatorFn(sortColumn, colKey, sortDirection);
  }
</script>

<div class="widget service-grid">
  <div class="stats-row">
    {#if error}
      <span class="stat-error">{error}</span>
    {:else}
      <span class="stat-info">{itemCount} {viewLabel(viewType)}</span>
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
                class:status-col={viewType === 'service' && col.key === 'Status'}
                onclick={() => toggleSort(col.key)}
              >
                {col.label}<span class="sort-indicator">{sortIndicator(col.key)}</span>
              </th>
            {/each}
          </tr>
        </thead>
        <tbody>
          {#each pagedItems as item, i}
            <tr class:alt-row={i % 2 === 1}>
              {#if viewType === 'service'}
                {@const svc = item as unknown as ServiceItem}
                {#each columns as col}
                  {#if col.key === 'Status'}
                    <td class="status-col">
                      <span class="status-dot" style="background-color: {statusColor(svc.Status)};"></span>
                    </td>
                  {:else if col.key === 'StartType'}
                    <td>
                      <span class="badge" style="color: {startTypeBadgeColor(svc.StartType)};">
                        {svc.StartType ?? '-'}
                      </span>
                    </td>
                  {:else if col.key === 'CpuPercent'}
                    <td class="numeric cpu-cell">
                      <span class="cpu-value">{(svc.CpuPercent ?? 0).toFixed(1)}%</span>
                      <span class="cpu-bar-track">
                        <span class="cpu-bar-fill" style="width: {cpuBarWidth(svc.CpuPercent ?? 0)}%;"></span>
                      </span>
                    </td>
                  {:else}
                    <td
                      class:numeric={col.numeric}
                      class:mono={col.key === 'Pid' || col.key === 'MemoryBytes'}
                    >
                      {getServiceCellValue(svc as unknown as Record<string, unknown>, col.key)}
                    </td>
                  {/if}
                {/each}
              {:else}
                {@const log = item as unknown as LogItem}
                {#each columns as col}
                  {#if col.key === 'Level'}
                    <td>
                      <span class="log-level" style="color: {logLevelColor(log.Level)};">
                        {log.Level}
                      </span>
                    </td>
                  {:else if col.key === 'Message'}
                    <td class="message-cell">{log.Message}</td>
                  {:else}
                    <td class:mono={col.key === 'Timestamp' || col.key === 'Unit'}>
                      {getLogCellValue(log as unknown as Record<string, unknown>, col.key)}
                    </td>
                  {/if}
                {/each}
              {/if}
            </tr>
          {/each}
        </tbody>
      </table>
    </div>

    <div class="footer-section">
      <span class="footer-info">{itemCount} {viewLabel(viewType)}</span>
      {#if totalPages > 1}
        <div class="pagination">
          <button type="button" class="page-btn" disabled={currentPage === 0} onclick={() => currentPage = 0}>
            &laquo;
          </button>
          <button type="button" class="page-btn" disabled={currentPage === 0} onclick={() => currentPage--}>
            &lsaquo;
          </button>
          <span class="page-info">Page {currentPage + 1} of {totalPages}</span>
          <button type="button" class="page-btn" disabled={currentPage >= totalPages - 1} onclick={() => currentPage++}>
            &rsaquo;
          </button>
          <button type="button" class="page-btn" disabled={currentPage >= totalPages - 1} onclick={() => currentPage = totalPages - 1}>
            &raquo;
          </button>
        </div>
      {/if}
    </div>
  {/if}
</div>

<style>
  .service-grid {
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

  .data-grid td.mono {
    font-family: var(--font-mono);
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

  .badge {
    font-weight: 600;
    font-size: 0.9em;
  }

  .log-level {
    font-weight: 600;
  }

  .message-cell {
    max-width: 500px;
    white-space: pre;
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

  .pagination {
    display: flex;
    align-items: center;
    gap: 4px;
  }

  .page-btn {
    padding: 2px 6px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 0.9em;
    cursor: pointer;
  }

  .page-btn:hover:not(:disabled) {
    background-color: var(--bg-secondary);
    color: var(--fg-primary);
  }

  .page-btn:disabled {
    opacity: 0.3;
    cursor: default;
  }

  .page-info {
    color: var(--fg-muted);
    font-size: 0.85em;
    padding: 0 4px;
  }
</style>
