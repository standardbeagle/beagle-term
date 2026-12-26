<script lang="ts">
  /**
   * A page a terminal's program pinned: one line at the terminal, whose press opens the page in the window's panel. The page itself is
   * never drawn above a terminal.
   */
  import type { Surface } from '$lib/stores/surfaces.svelte';
  import { noticeColumn, surfaceItemKey } from '$lib/stores/notice-column.svelte';
  import { openSurfaceInPanel } from '$lib/utils/post-open';

  let { surface }: { surface: Surface } = $props();
  const title = $derived(surface.title || surface.id);
</script>

<button type="button" class="page-chip" data-testid="page-chip" data-surface-id={surface.id} title={`${title}: open the page in the panel`}
  aria-expanded={noticeColumn.otherKey === surfaceItemKey(surface)}
  onpointerdown={(e) => e.stopPropagation()}
  onclick={(e) => { e.stopPropagation(); openSurfaceInPanel(surface, { from: e.currentTarget }); }}>
  <span aria-hidden="true">{'\u25A6'}</span><span class="text">{title}</span>
</button>

<style>
  .page-chip {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    max-width: 100%;
    min-height: var(--tap, 0);
    padding: 2px 8px;
    border: 1px solid var(--border-color);
    border-radius: 12px;
    background: var(--bg-primary);
    color: var(--fg-primary);
    font: inherit;
    font-size: calc(12 * var(--px));
    cursor: pointer;
  }
  .page-chip:hover {
    background: var(--bg-hover);
  }
  .page-chip:focus-visible {
    outline: 2px solid var(--accent);
    outline-offset: 1px;
  }
  .text {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
</style>
