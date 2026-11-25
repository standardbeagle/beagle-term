<script lang="ts">
  import type { GridState } from '$lib/utils/grid-state.svelte';

  interface Props {
    grid: GridState;
    totalPages: number;
  }

  let { grid, totalPages }: Props = $props();
</script>

{#if totalPages > 1}
  <div class="pagination">
    <button type="button" class="page-btn" aria-label="First page" disabled={grid.page === 0} onclick={() => grid.page = 0}>
      &laquo;
    </button>
    <button type="button" class="page-btn" aria-label="Previous page" disabled={grid.page === 0} onclick={() => grid.page--}>
      &lsaquo;
    </button>
    <span class="page-info">Page {grid.page + 1} of {totalPages}</span>
    <button type="button" class="page-btn" aria-label="Next page" disabled={grid.page >= totalPages - 1} onclick={() => grid.page++}>
      &rsaquo;
    </button>
    <button type="button" class="page-btn" aria-label="Last page" disabled={grid.page >= totalPages - 1} onclick={() => grid.page = totalPages - 1}>
      &raquo;
    </button>
  </div>
{/if}

<style>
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
