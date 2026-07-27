<script lang="ts">
  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  interface FileEntryData {
    Name: string;
    FullPath: string;
    Size: number;
    SizeHuman: string;
    Modified: string;
    Extension: string | null;
    IsDirectory: boolean;
    IsHidden: boolean;
    Permissions: string | null;
    MatchLine?: string;
    MatchLineNumber?: number;
    FileCount?: number;
    DirectoryCount?: number;
  }

  // Detect view type from data shape
  type ViewType = 'files' | 'search' | 'diskUsage';

  const items = $derived((data.Items as FileEntryData[]) ?? []);
  const itemCount = $derived((data.ItemCount as number) ?? items.length);
  const path = $derived((data.Path as string | null) ?? null);
  const error = $derived((data.Error as string | null) ?? null);

  const viewType = $derived.by((): ViewType => {
    if (items.length === 0) return 'files';
    const first = items[0];
    if (first.MatchLine !== undefined || first.MatchLineNumber !== undefined) return 'search';
    if (first.FileCount !== undefined || first.DirectoryCount !== undefined) return 'diskUsage';
    return 'files';
  });

  // Column definitions per view type
  interface ColumnDef {
    key: string;
    label: string;
    numeric: boolean;
    mono: boolean;
  }

  const columns = $derived.by((): ColumnDef[] => {
    switch (viewType) {
      case 'search':
        return [
          { key: 'Name', label: 'Name', numeric: false, mono: false },
          { key: 'SizeHuman', label: 'Size', numeric: true, mono: true },
          { key: 'Modified', label: 'Modified', numeric: false, mono: false },
          { key: 'Extension', label: 'Ext', numeric: false, mono: false },
          { key: 'MatchLineNumber', label: 'Line', numeric: true, mono: true },
          { key: 'MatchLine', label: 'Match', numeric: false, mono: true },
        ];
      case 'diskUsage':
        return [
          { key: 'Name', label: 'Name', numeric: false, mono: false },
          { key: 'SizeHuman', label: 'Size', numeric: true, mono: true },
          { key: 'FileCount', label: 'Files', numeric: true, mono: false },
          { key: 'DirectoryCount', label: 'Dirs', numeric: true, mono: false },
        ];
      default:
        return [
          { key: 'Name', label: 'Name', numeric: false, mono: false },
          { key: 'SizeHuman', label: 'Size', numeric: true, mono: true },
          { key: 'Modified', label: 'Modified', numeric: false, mono: false },
          { key: 'Extension', label: 'Ext', numeric: false, mono: false },
          { key: 'Permissions', label: 'Perms', numeric: false, mono: true },
        ];
    }
  });

  // Sort state
  let sortColumn = $state<string | null>(null);
  let sortDirection = $state<'asc' | 'desc'>('asc');

  // Pagination state
  const pageSize = 50;
  let currentPage = $state(0);

  const sortedItems = $derived.by(() => {
    if (!sortColumn) return items;
    const col = sortColumn;
    const dir = sortDirection === 'asc' ? 1 : -1;
    return [...items].sort((a, b) => {
      const va = (a as unknown as Record<string, unknown>)[col];
      const vb = (b as unknown as Record<string, unknown>)[col];
      if (va === null || va === undefined) return dir;
      if (vb === null || vb === undefined) return -dir;
      if (typeof va === 'number' && typeof vb === 'number') return (va - vb) * dir;
      return String(va).localeCompare(String(vb)) * dir;
    });
  });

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

  function sortIndicator(colKey: string): string {
    if (sortColumn !== colKey) return '';
    return sortDirection === 'asc' ? ' \u25B2' : ' \u25BC';
  }

  function formatModified(value: unknown): string {
    if (!value) return '';
    const d = new Date(String(value));
    if (isNaN(d.getTime())) return String(value);
    return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })
      + ' ' + d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
  }

  function getCellValue(item: FileEntryData, key: string): string {
    const value = (item as unknown as Record<string, unknown>)[key];
    if (value === null || value === undefined) return '';
    if (key === 'Modified') return formatModified(value);
    return String(value);
  }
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
      <span class="stat-info">{itemCount} {viewType === 'diskUsage' ? 'entries' : 'items'}</span>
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
