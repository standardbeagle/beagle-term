<script lang="ts">
  import {
    detectViewType,
    columnsForView,
    viewLabel as getViewLabel,
    fileName,
    complexityColor,
    complexityBarWidth,
    kindIcon,
    getCellValue,
    sortIndicator as getSortIndicator,
    sortItems,
    flattenProjectStats,
  } from './code-grid';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const items = $derived((data.Items as Record<string, unknown>[]) ?? []);
  const itemCount = $derived((data.ItemCount as number) ?? items.length);
  const error = $derived((data.Error as string | null) ?? null);

  const viewType = $derived(detectViewType(data, items));
  const columns = $derived(columnsForView(viewType));
  const viewLabelText = $derived(getViewLabel(viewType));

  // Sort state
  let sortColumn = $state<string | null>(null);
  let sortDirection = $state<'asc' | 'desc'>('asc');

  // Pagination
  const pageSize = 50;
  let currentPage = $state(0);

  const sortedItems = $derived(sortItems(items, sortColumn, sortDirection));
  const totalPages = $derived(Math.max(1, Math.ceil(sortedItems.length / pageSize)));
  const pagedItems = $derived(sortedItems.slice(currentPage * pageSize, (currentPage + 1) * pageSize));

  function toggleSort(colKey: string) {
    if (sortColumn === colKey) {
      sortDirection = sortDirection === 'asc' ? 'desc' : 'asc';
    } else {
      sortColumn = colKey;
      sortDirection = 'asc';
    }
    currentPage = 0;
  }

  // Complexity report (single-file view)
  const complexityReport = $derived(viewType === 'complexity' ? data as Record<string, unknown> : null);
  const complexityFunctions = $derived(
    (complexityReport?.Functions as Record<string, unknown>[]) ?? []
  );

  // Project stats (flat key-value view)
  const projectStats = $derived(viewType === 'projectStats' ? flattenProjectStats(data) : []);
</script>

<div class="widget code-grid">
  <div class="stats-row">
    {#if error}
      <span class="stat-error">{error}</span>
    {:else if viewType === 'complexity'}
      <span class="stat-info">Complexity: {fileName(complexityReport?.FilePath)}</span>
    {:else if viewType === 'projectStats'}
      <span class="stat-info">Project Stats</span>
    {:else}
      <span class="stat-info">{itemCount} {viewLabelText}</span>
    {/if}
  </div>

  {#if error}
    <!-- error already shown above -->
  {:else if viewType === 'complexity' && complexityReport}
    <div class="complexity-summary">
      <div class="summary-card">
        <span class="summary-label">Total</span>
        <span class="summary-value">{complexityReport.TotalLines ?? 0}</span>
      </div>
      <div class="summary-card">
        <span class="summary-label">Code</span>
        <span class="summary-value">{complexityReport.CodeLines ?? 0}</span>
      </div>
      <div class="summary-card">
        <span class="summary-label">Comment</span>
        <span class="summary-value">{complexityReport.CommentLines ?? 0}</span>
      </div>
      <div class="summary-card">
        <span class="summary-label">Blank</span>
        <span class="summary-value">{complexityReport.BlankLines ?? 0}</span>
      </div>
      <div class="summary-card">
        <span class="summary-label">Functions</span>
        <span class="summary-value">{complexityReport.FunctionCount ?? 0}</span>
      </div>
      <div class="summary-card">
        <span class="summary-label">Max CC</span>
        <span class="summary-value" style="color: {complexityColor(complexityReport.MaxComplexity)};">{complexityReport.MaxComplexity ?? 0}</span>
      </div>
      <div class="summary-card">
        <span class="summary-label">Avg CC</span>
        <span class="summary-value">{typeof complexityReport.AvgComplexity === 'number' ? complexityReport.AvgComplexity.toFixed(1) : '0'}</span>
      </div>
    </div>

    {#if complexityFunctions.length > 0}
      <div class="grid-container">
        <table class="data-grid">
          <thead>
            <tr>
              <th>Name</th>
              <th class="numeric">CC</th>
              <th class="numeric">LOC</th>
              <th class="numeric">Nest</th>
              <th class="numeric">Line</th>
            </tr>
          </thead>
          <tbody>
            {#each complexityFunctions as fn, i}
              <tr class:alt-row={i % 2 === 1}>
                <td>{fn.Name ?? '-'}</td>
                <td class="numeric cc-cell">
                  <span class="cc-value" style="color: {complexityColor(fn.CyclomaticComplexity)};">{fn.CyclomaticComplexity ?? 0}</span>
                  <span class="cc-bar-track">
                    <span class="cc-bar-fill" style="width: {complexityBarWidth(fn.CyclomaticComplexity)}%; background-color: {complexityColor(fn.CyclomaticComplexity)};"></span>
                  </span>
                </td>
                <td class="numeric">{fn.LinesOfCode ?? 0}</td>
                <td class="numeric">{fn.NestingDepth ?? 0}</td>
                <td class="numeric">{fn.Line ?? '-'}</td>
              </tr>
            {/each}
          </tbody>
        </table>
      </div>
    {/if}
  {:else if viewType === 'projectStats'}
    <div class="project-stats-grid">
      {#each projectStats as [key, value]}
        <div class="summary-card">
          <span class="summary-label">{key}</span>
          <span class="summary-value">{value}</span>
        </div>
      {/each}
    </div>
  {:else if items.length > 0}
    <div class="grid-container">
      <table class="data-grid">
        <thead>
          <tr>
            {#each columns as col}
              <th
                class:numeric={col.numeric}
                onclick={() => toggleSort(col.key)}
              >
                {col.label}<span class="sort-indicator">{getSortIndicator(sortColumn, col.key, sortDirection)}</span>
              </th>
            {/each}
          </tr>
        </thead>
        <tbody>
          {#each pagedItems as item, i}
            <tr class:alt-row={i % 2 === 1}>
              {#each columns as col}
                {#if col.key === 'Kind'}
                  <td>
                    <span class="kind-badge" title={String(item.Kind ?? '')}>{kindIcon(item.Kind)}</span>
                  </td>
                {:else if col.key === 'CyclomaticComplexity'}
                  <td class="numeric cc-cell">
                    <span class="cc-value" style="color: {complexityColor(item.CyclomaticComplexity)};">{item.CyclomaticComplexity ?? 0}</span>
                    <span class="cc-bar-track">
                      <span class="cc-bar-fill" style="width: {complexityBarWidth(item.CyclomaticComplexity)}%; background-color: {complexityColor(item.CyclomaticComplexity)};"></span>
                    </span>
                  </td>
                {:else if col.key === 'MatchText'}
                  <td class="mono match-text">{item.MatchText ?? '-'}</td>
                {:else if col.key === 'FilePath'}
                  <td title={String(item.FilePath ?? '')}>{fileName(item.FilePath)}</td>
                {:else}
                  <td class:numeric={col.numeric}>{getCellValue(item, col.key)}</td>
                {/if}
              {/each}
            </tr>
          {/each}
        </tbody>
      </table>
    </div>

    <div class="footer-section">
      <span class="footer-info">{itemCount} {viewLabelText}</span>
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
  .code-grid {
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

  .complexity-summary,
  .project-stats-grid {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .summary-card {
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding: 4px 10px;
    background-color: var(--bg-tertiary);
    border-radius: 4px;
    min-width: 60px;
  }

  .summary-label {
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  .summary-value {
    font-weight: 600;
    color: var(--fg-primary);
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

  .data-grid td.mono {
    font-family: var(--font-mono);
  }

  .kind-badge {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 18px;
    height: 18px;
    font-size: 0.8em;
    font-weight: 700;
    border-radius: 3px;
    background-color: color-mix(in srgb, var(--accent) 15%, transparent);
    color: var(--accent);
  }

  .cc-cell {
    display: flex;
    align-items: center;
    gap: 6px;
    justify-content: flex-end;
  }

  .cc-value {
    flex-shrink: 0;
    min-width: 2em;
    text-align: right;
    font-weight: 600;
  }

  .cc-bar-track {
    width: 40px;
    height: 4px;
    background-color: color-mix(in srgb, var(--border-color) 60%, transparent);
    border-radius: 2px;
    overflow: hidden;
    flex-shrink: 0;
  }

  .cc-bar-fill {
    display: block;
    height: 100%;
    border-radius: 2px;
    transition: width 0.15s ease;
  }

  .match-text {
    font-size: 0.9em;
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
