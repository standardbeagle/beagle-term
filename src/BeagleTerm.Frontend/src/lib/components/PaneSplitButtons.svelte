<script lang="ts">
  /**
   * A pane header's layout buttons, in herdr desktop's order (its `sheet-pane` header, v0.1.21):
   * Split right, Split down, then Zoom / Unzoom while the pane is one of a layout's. Same glyphs:
   * the pane outline halved by a line, and the four-corner arrows.
   *
   * Split halves THIS pane and opens a new terminal in the new half on the pane's host and in its
   * directory (pane-actions `splitNew` → desktop-panes `addPane`, tmux split-window's path). The arrow
   * beside them opens a menu of what to start in the new half: a terminal, Claude or Codex. Zoom is
   * the layout's zoom (desktop-panes `zoom`, tmux resize-pane -Z).
   *
   * The buttons are revealed by the header they sit in (`.pane-reveal` on hover or keyboard focus,
   * always on a touch screen): they stay in the tab order, so a keyboard user reaches them without a
   * pointer. While the menu is open they stay drawn, though it has the focus (global.css).
   */
  import { portal } from '$lib/actions/portal';
  import { paneActions } from '$lib/stores/pane-actions-live';
  import type { SplitProgram } from '$lib/stores/pane-actions';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';

  interface Props {
    desktopId: string;
    processId: string;
    /** The layout's zoom, when the pane is one of a layout's panes; absent: no Zoom button. */
    zoom?: { zoomed: boolean; toggle(): void };
    /** Runs before a split (a panel leaves its modal first). */
    beforeSplit?: () => void;
    /** Test id prefix: `pane` gives `pane-split-right`, `pane-split-down`, `pane-start-menu`, `pane-zoom`. */
    testIdPrefix?: string;
  }

  let { desktopId, processId, zoom, beforeSplit, testIdPrefix = 'pane' }: Props = $props();

  function split(side: 'right' | 'down') {
    beforeSplit?.();
    paneActions.splitNew(desktopId, processId, side);
  }

  const PROGRAMS: { label: string; id: string; program?: SplitProgram }[] = [
    { label: 'Terminal', id: 'terminal' },
    { label: 'Claude', id: 'claude', program: 'claude' },
    { label: 'Codex', id: 'codex', program: 'codex' }
  ];
  const items: ContextMenuItem[] = (['right', 'down'] as const).flatMap((side, group) =>
    PROGRAMS.map(({ label, id, program }, i) => ({
      label: `${label} ${side === 'right' ? 'to the right' : 'below'}`,
      testId: `pane-start-${id}-${side}`,
      separatorBefore: group > 0 && i === 0,
      action: () => {
        beforeSplit?.();
        paneActions.splitNew(desktopId, processId, side, program);
      }
    })));

  let startButton: HTMLButtonElement | undefined = $state();
  let menu = $state<{ x: number; y: number } | null>(null);

  function openMenu() {
    if (!startButton) return;
    const r = startButton.getBoundingClientRect();
    menu = { x: r.left, y: r.bottom + 2 };
  }

  function closeMenu() {
    // Back to the arrow before the menu goes, so the focus never falls to the page in between.
    startButton?.focus({ preventScroll: true });
    menu = null;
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
  <button type="button" class="pane-btn start" data-testid="{testIdPrefix}-start-menu" bind:this={startButton}
    title="Choose what to start in a new pane" aria-label="Start in a new pane" aria-haspopup="menu" aria-expanded={menu !== null}
    onpointerdown={(e) => e.stopPropagation()} onclick={() => (menu ? closeMenu() : openMenu())}>
    <svg viewBox="0 0 8 16" width="7" height="14" aria-hidden="true" focusable="false"
      fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round">
      <path d="M1.5 6.75 4 9.25l2.5-2.5" />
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

{#if menu}
  <!-- On the body: a pane's box must not clip the menu or capture its position. -->
  <div use:portal data-testid="pane-start-items">
    <ContextMenu {items} x={menu.x} y={menu.y} label="Start in a new pane" onClose={closeMenu} />
  </div>
{/if}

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
  .pane-btn[aria-pressed='true'],
  .pane-btn[aria-expanded='true'] {
    background: var(--bg-hover, rgba(127, 127, 127, 0.15));
    color: var(--fg-primary, var(--text-primary, inherit));
  }

  .pane-btn.start { padding-inline: 1px; }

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
