<script lang="ts">
  /**
   * A pane header's layout buttons, in herdr desktop's order (its `sheet-pane` header, v0.1.21):
   * Split right, Split down, then Zoom / Unzoom while the pane is one of a layout's. Same glyphs:
   * the pane outline halved by a line, and the four-corner arrows.
   *
   * Split halves THIS pane and opens a new terminal in the new half on the pane's host and in its
   * directory (pane-actions `splitNew` → desktop-panes `addPane`, tmux split-window's path). Zoom is
   * the layout's zoom (desktop-panes `zoom`, tmux resize-pane -Z).
   *
   * The buttons are revealed by the header they sit in (`.pane-reveal` on hover or keyboard focus,
   * always on a touch screen): they stay in the tab order, so a keyboard user reaches them without a
   * pointer.
   */
  import { paneActions } from '$lib/stores/pane-actions-live';

  interface Props {
    desktopId: string;
    processId: string;
    /** The layout's zoom, when the pane is one of a layout's panes; absent: no Zoom button. */
    zoom?: { zoomed: boolean; toggle(): void };
    /** Runs before a split (a panel leaves its modal first). */
    beforeSplit?: () => void;
    /** Test id prefix: `pane` gives `pane-split-right`, `pane-split-down`, `pane-zoom`. */
    testIdPrefix?: string;
  }

  let { desktopId, processId, zoom, beforeSplit, testIdPrefix = 'pane' }: Props = $props();

  function split(side: 'right' | 'down') {
    beforeSplit?.();
    paneActions.splitNew(desktopId, processId, side);
  }
</script>

<span class="pane-split-buttons pane-reveal" role="group" aria-label="Layout">
  <button type="button" class="pane-btn" data-testid="{testIdPrefix}-split-right"
    title="Split right: a new terminal beside this one" aria-label="Split right"
    onpointerdown={(e) => e.stopPropagation()} onclick={() => split('right')}>
    <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"
      fill="none" stroke="currentColor" stroke-width="1.3">
      <rect x="2" y="3" width="12" height="10" rx="1.5" /><path d="M8 3v10" />
    </svg>
  </button>
  <button type="button" class="pane-btn" data-testid="{testIdPrefix}-split-down"
    title="Split down: a new terminal below this one" aria-label="Split down"
    onpointerdown={(e) => e.stopPropagation()} onclick={() => split('down')}>
    <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"
      fill="none" stroke="currentColor" stroke-width="1.3">
      <rect x="2" y="3" width="12" height="10" rx="1.5" /><path d="M2 8h12" />
    </svg>
  </button>
  {#if zoom}
    <button type="button" class="pane-btn" data-testid="{testIdPrefix}-zoom" aria-pressed={zoom.zoomed}
      title={zoom.zoomed ? 'Show all panes' : 'Zoom: this pane alone, the others kept'}
      aria-label={zoom.zoomed ? 'Unzoom' : 'Zoom'}
      onpointerdown={(e) => e.stopPropagation()} onclick={() => zoom.toggle()}>
      <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"
        fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round">
        {#if zoom.zoomed}
          <path d="M13.5 6.5h-4v-4M2.5 9.5h4v4M9.5 6.5 14 2M6.5 9.5 2 14" />
        {:else}
          <path d="M9.5 2.5h4v4M6.5 13.5h-4v-4M13.5 2.5 9 7M2.5 13.5 7 9" />
        {/if}
      </svg>
    </button>
  {/if}
</span>

<style>
  .pane-split-buttons {
    display: inline-flex;
    align-items: center;
    gap: 1px;
    flex: 0 0 auto;
  }

  .pane-btn {
    display: inline-flex;
    align-items: center;
    padding: 3px;
    border: none;
    border-radius: 4px;
    background: none;
    color: var(--fg-muted, var(--text-muted, #888));
    cursor: pointer;
    line-height: 1;
  }

  .pane-btn:hover,
  .pane-btn:focus-visible,
  .pane-btn[aria-pressed='true'] {
    background: var(--bg-hover, rgba(127, 127, 127, 0.15));
    color: var(--fg-primary, var(--text-primary, inherit));
  }

  /* They hold their room while hidden. In a pane well under an idle strip's 200 px (pane-sizing.ts STRIP_PX; the header row
     is the container, global.css) that room is the orb's and the marks': half of it would hold nothing. The narrowest
     gives up Zoom too, which the keys still do. */
  @container (max-width: 150px) {
    .pane-btn:not([aria-pressed]) { display: none; }
  }
  @container (max-width: 120px) {
    .pane-split-buttons { display: none; }
  }
</style>
