<script lang="ts">
  import {
    isNumericType,
    formatCellValue,
    formatExecutionTime,
    extractColumns,
    extractRows,
    extractRowCount,
    sortItems,
    sortIndicator,
    pageItems,
    totalPages as computeTotalPages,
    toggleSort as computeToggleSort,
  } from '$lib/utils/db-result-grid';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  // Extract fields from data
  const columns = $derived(extractColumns(data));
  const rows = $derived(extractRows(data));
  const rowCount = $derived(extractRowCount(data));
  const executionTime = $derived(data.ExecutionTime as string | number | null ?? null);
  const query = $derived((data.Query as string | null) ?? null);
  const error = $derived((data.Error as string | null) ?? null);
  const isNonQuery = $derived((data.IsNonQuery as boolean) ?? false);
  const affectedRows = $derived((data.AffectedRows as number) ?? 0);

  // Query expand state
  let queryExpanded = $state(false);

  // Sort state
  let sortColumn = $state<string | null>(null);
  let sortDirection = $state<'asc' | 'desc'>('asc');

  // Pagination state
  const pageSize = 50;
  let currentPage = $state(0);

  const sortedRows = $derived(sortItems(rows, sortColumn, sortDirection));
  const totalPages = $derived(computeTotalPages(sortedRows.length, pageSize));
  const pagedRows = $derived(pageItems(sortedRows, currentPage, pageSize));

  function toggleSort(colName: string) {
    const result = computeToggleSort(colName, sortColumn, sortDirection);
    sortColumn = result.sortColumn;
    sortDirection = result.sortDirection;
    currentPage = 0;
  }
</script>

<div class="widget db-result-grid">
  {#if query}
    <div class="header-section">
      <div class="query-row">
        <button type="button" class="query-toggle" onclick={() => queryExpanded = !queryExpanded}>
          <span class="query-chevron">{queryExpanded ? '\u25BC' : '\u25B6'}</span>
          <code class="query-text" class:expanded={queryExpanded}>{query}</code>
        </button>
      </div>
    </div>
  {/if}

  <div class="stats-row">
    {#if error}
      <span class="stat-error">{error}</span>
    {:else if isNonQuery}
      <span class="stat-info">{affectedRows} rows affected</span>
    {:else}
      <span class="stat-info">{rowCount} rows</span>
    {/if}
    {#if executionTime !== null}
      <span class="stat-time">in {formatExecutionTime(executionTime)}</span>
    {/if}
  </div>

  {#if !error && !isNonQuery && columns.length > 0}
    <div class="grid-container">
      <table class="data-grid">
        <thead>
          <tr>
            {#each columns as col}
              <th
                class:numeric={isNumericType(col.DataType)}
                onclick={() => toggleSort(col.Name)}
              >
                {col.Name}<span class="sort-indicator">{sortIndicator(sortColumn, col.Name, sortDirection)}</span>
              </th>
            {/each}
          </tr>
        </thead>
        <tbody>
          {#each pagedRows as row, i}
            <tr class:alt-row={i % 2 === 1}>
              {#each columns as col}
                {@const value = row[col.Name]}
                <td
                  class:null-cell={value === null || value === undefined}
                  class:numeric={isNumericType(col.DataType)}
                >
                  {formatCellValue(value)}
                </td>
              {/each}
            </tr>
          {/each}
        </tbody>
      </table>
    </div>

    <div class="footer-section">
      <span class="footer-info">{rowCount} rows, {columns.length} columns</span>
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
  .db-result-grid {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background-color: var(--bg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    overflow: hidden;
  }

  .header-section {
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .query-row {
    display: flex;
    align-items: flex-start;
  }

  .query-toggle {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    width: 100%;
    padding: 0;
    background: transparent;
    border: none;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    font-size: 1em;
    cursor: pointer;
    text-align: left;
  }

  .query-toggle:hover {
    color: var(--fg-primary);
  }

  .query-chevron {
    font-size: 0.7em;
    color: var(--fg-muted);
    width: 1em;
    text-align: center;
    flex-shrink: 0;
    margin-top: 2px;
  }

  .query-text {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-secondary);
  }

  .query-text.expanded {
    white-space: pre-wrap;
    word-break: break-word;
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

  .stat-time {
    color: var(--fg-muted);
    font-size: 0.9em;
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

  .data-grid td.null-cell {
    color: var(--fg-muted);
    font-style: italic;
    opacity: 0.6;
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
