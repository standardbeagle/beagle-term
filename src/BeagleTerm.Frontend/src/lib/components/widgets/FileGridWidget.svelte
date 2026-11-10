<script lang="ts">
  import { detectViewType, columnsForView, viewLabel, getCellValue, sortItems, type FileEntryData } from '$lib/utils/file-grid';
  import { createGridState } from '$lib/utils/grid-state.svelte';
  import GridPager from './GridPager.svelte';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const items = $derived((data.Items as FileEntryData[]) ?? []);
  const itemCount = $derived((data.ItemCount as number) ?? items.length);
  const path = $derived((data.Path as string | null) ?? null);
  const error = $derived((data.Error as string | null) ?? null);

  const viewType = $derived(detectViewType(items));
  const columns = $derived(columnsForView(viewType));

  const grid = createGridState();
  const sortedItems = $derived(sortItems(items, grid.column, grid.direction));
  const totalPages = $derived(grid.totalPages(sortedItems.length));
  const pagedItems = $derived(grid.pageOf(sortedItems));
</script>

<div class="widget file-grid">
  {#if path}
    <div class="header-section">
      <code class="path-text">{path}</code>
    </div>
  {/if}

  <div class="stats-row">
    {#if error}
      <span class="stat-error">{error}</span>
    {:else}
      <span class="stat-info">{itemCount} {viewLabel(viewType)}</span>
    {/if}
  </div>

  {#if !error && columns.length > 0 && items.length > 0}
    <div class="grid-container">
      <table class="data-grid">
        <thead>
          <tr>
            {#each columns as col}
              <th
                class:numeric={col.numeric}
                onclick={() => grid.toggle(col.key)}
              >
                {col.label}<span class="sort-indicator">{grid.indicator(col.key)}</span>
              </th>
            {/each}
          </tr>
        </thead>
        <tbody>
          {#each pagedItems as item, i}
            <tr class:alt-row={i % 2 === 1}>
              {#each columns as col}
                {@const value = getCellValue(item, col.key)}
                <td
                  class:numeric={col.numeric}
                  class:mono={col.mono}
                  class:dir-entry={col.key === 'Name' && item.IsDirectory}
                  class:hidden-entry={col.key === 'Name' && item.IsHidden}
                  class:match-cell={col.key === 'MatchLine'}
                >
                  {#if col.key === 'Name' && item.IsDirectory}
                    <span class="dir-icon">/</span>{value}
                  {:else}
                    {value}
                  {/if}
                </td>
              {/each}
            </tr>
          {/each}
        </tbody>
      </table>
    </div>

    <div class="footer-section">
      <span class="footer-info">{itemCount} items</span>
      <GridPager {grid} {totalPages} />
    </div>
  {/if}
</div>

<style>
  .file-grid {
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

  .path-text {
    color: var(--fg-secondary);
    font-size: 0.9em;
    word-break: break-all;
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

  .data-grid td.dir-entry {
    font-weight: 600;
  }

  .data-grid td.hidden-entry {
    opacity: 0.5;
  }

  .data-grid td.match-cell {
    max-width: 500px;
    white-space: pre;
  }

  .dir-icon {
    color: var(--accent);
    margin-right: 2px;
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
