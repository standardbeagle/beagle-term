<script lang="ts">
  /**
   * The two-way grid's controls, above its header: filter, group, and — when the grid is interactive — what the
   * selection is in the session (`$sel`) and "Pipe to…", which puts `$sel | ` in the command input.
   */
  import type { ColumnDef } from '$lib/types';
  import type { GridView } from './grid-view';

  interface Props {
    columns: readonly ColumnDef[];
    view: GridView;
    onViewChange: (next: GridView) => void;
    shown: number;
    total: number;
    /** Selection and pipe-to are offered (the grid is interactive). */
    selectable: boolean;
    selectedCount: number;
    /** What the daemon said the selection became, or why it did not. */
    selectionNote: string | null;
    onPipe: () => void;
    onClearSelection: () => void;
    /** Grouping was asked for more rows than the table groups. */
    groupTooLarge?: boolean;
  }

  let {
    columns, view, onViewChange, shown, total, selectable, selectedCount, selectionNote,
    onPipe, onClearSelection, groupTooLarge = false
  }: Props = $props();
</script>

<div class="grid-toolbar" role="toolbar" aria-label="Grid controls">
  <input
    type="search"
    class="grid-filter"
    placeholder="Filter (text, or Column:text)"
    aria-label="Filter rows"
    value={view.filter}
    oninput={(e) => onViewChange({ ...view, filter: (e.currentTarget as HTMLInputElement).value })}
    onkeydown={(e) => { if (e.key === 'Escape' && view.filter) { e.stopPropagation(); onViewChange({ ...view, filter: '' }); } }}
  />
  <label class="grid-group">
    <span>Group</span>
    <select
      aria-label="Group by column"
      value={view.groupBy ?? ''}
      onchange={(e) => {
        const v = (e.currentTarget as HTMLSelectElement).value;
        onViewChange({ ...view, groupBy: v === '' ? null : v });
      }}
    >
      <option value="">none</option>
      {#each columns as col (col.name)}
        <option value={col.name}>{col.label}</option>
      {/each}
    </select>
  </label>
  {#if shown !== total}
    <span class="grid-count" data-testid="grid-count">{shown} of {total}</span>
  {/if}
  {#if groupTooLarge}
    <span class="grid-note">Too many rows to group; filter first</span>
  {/if}
  {#if selectable && selectedCount > 0}
    <span class="grid-selection" data-testid="grid-selection">
      {selectionNote ?? `${selectedCount} selected`}
    </span>
    <button type="button" class="grid-btn" onclick={onPipe} title="Put $sel | in the command input">Pipe to…</button>
    <button type="button" class="grid-btn" onclick={onClearSelection} title="Clear the selection">Clear</button>
  {/if}
</div>

<style>
  /* The table clips what is wider than it: in a narrow pane the buttons go to a second line. */
  .grid-toolbar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--spacing-xs) var(--spacing-sm);
    padding: 2px var(--spacing-sm);
    font-size: 0.85em;
    color: var(--fg-secondary);
  }
  .grid-filter {
    width: 14em;
    max-width: 100%;
    padding: 1px 6px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
  }
  .grid-group {
    display: inline-flex;
    align-items: center;
    gap: 4px;
  }
  .grid-group select {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
  }
  .grid-count,
  .grid-selection,
  .grid-btn {
    white-space: nowrap;
  }
  .grid-selection {
    color: var(--accent-blue);
  }
  .grid-note {
    color: var(--intent-warning, var(--fg-secondary));
  }
  .grid-btn {
    padding: 0 6px;
    background: transparent;
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
    cursor: pointer;
  }
  .grid-btn:hover {
    background: var(--bg-hover);
  }
</style>
