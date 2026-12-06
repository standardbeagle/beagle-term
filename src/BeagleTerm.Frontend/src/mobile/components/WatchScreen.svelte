<script lang="ts">
  /**
   * A terminal's screen on a phone (DESIGN.md "Mobile UI › Terminal view"): the daemon's rows drawn as DOM, at the
   * desktop's own cols×rows, scaled to fit the phone's width. Pinch (or the zoom button) to read closer, and pan by
   * scrolling. Nothing here can change the terminal: there is no emulator, no PTY, and no size of the phone's that
   * reaches the daemon.
   *
   * Styles go through the CSSOM (`el.style.cssText`), never a `style="…"` attribute: the web host's CSP
   * (`default-src 'self'`) refuses inline style attributes from markup.
   */
  import { runStyle, type PreviewDefaults } from '$lib/utils/preview-style';
  import { rowRuns, type ScreenState } from '../screen-model';

  interface Props {
    screen: ScreenState;
  }

  let { screen }: Props = $props();

  /** A monospace cell is about this wide for its font size. */
  const CELL_EM = 0.6;
  const MIN_PX = 4;
  const MAX_PX = 28;

  let width = $state(360);
  /** 1 = the whole width on screen; pinching multiplies it. */
  let zoom = $state(1);

  const fitPx = $derived(Math.max(MIN_PX, Math.min(MAX_PX, (width - 12) / (screen.cols * CELL_EM))));
  const fontPx = $derived(Math.max(MIN_PX, Math.min(MAX_PX * 2, fitPx * zoom)));

  const defaults: PreviewDefaults = { fg: 'var(--term-fg, #d4d4d4)', bg: 'var(--term-bg, #1e1e1e)' };

  /** Sets a node's inline style through the CSSOM (allowed by the CSP, unlike a style attribute). */
  function css(node: HTMLElement, text: string) {
    node.style.cssText = text;
    return {
      update(next: string) {
        node.style.cssText = next;
      }
    };
  }

  const gridCss = $derived(`font-size:${fontPx.toFixed(2)}px;width:${screen.cols}ch`);
  const cursorCss = $derived(
    `left:${screen.cursor.col}ch;top:calc(${screen.cursor.row} * 1.2em);`
  );

  // ---- pinch zoom ----------------------------------------------------------------------------------
  /** Two-finger pinch scales the screen; a non-passive listener, so the page itself does not zoom. */
  function pinch(node: HTMLElement) {
    let from: { distance: number; zoom: number } | null = null;
    const distance = (t: TouchList) => Math.hypot(t[0].clientX - t[1].clientX, t[0].clientY - t[1].clientY);
    const start = (e: TouchEvent) => {
      if (e.touches.length === 2) from = { distance: distance(e.touches), zoom };
    };
    const move = (e: TouchEvent) => {
      if (!from || e.touches.length !== 2) return;
      e.preventDefault();
      zoom = Math.max(1, Math.min(4, from.zoom * (distance(e.touches) / from.distance)));
    };
    const end = (e: TouchEvent) => {
      if (e.touches.length < 2) from = null;
    };
    node.addEventListener('touchstart', start, { passive: true });
    node.addEventListener('touchmove', move, { passive: false });
    node.addEventListener('touchend', end, { passive: true });
    return {
      destroy() {
        node.removeEventListener('touchstart', start);
        node.removeEventListener('touchmove', move);
        node.removeEventListener('touchend', end);
      }
    };
  }
</script>

<div class="watch" bind:clientWidth={width} data-testid="watch-screen" data-cols={screen.cols} data-rows={screen.rows}
  use:pinch>
  <div class="tools">
    <span class="geom">{screen.cols}×{screen.rows}{#if screen.alt} · full screen{/if}</span>
    <button type="button" class="zoom" onclick={() => (zoom = zoom > 1 ? 1 : 2)} aria-label={zoom > 1 ? 'Fit to width' : 'Zoom in'}
      data-testid="watch-zoom">{zoom > 1 ? 'Fit' : 'Zoom'}</button>
  </div>
  <div class="pan">
    <div class="grid" use:css={gridCss} role="img" aria-label="Terminal screen">
      {#each screen.lines as line, i (i)}
        {@const runs = rowRuns(screen, i)}
        <div class="row" data-row={i}>{#if runs}{#each runs as run, j (j)}<span use:css={runStyle(run, defaults)}>{run.t}</span>{/each}{:else}{line}{/if}</div>
      {/each}
      {#if screen.cursor.visible && !screen.exited}
        <span class="cursor" use:css={cursorCss} aria-hidden="true"></span>
      {/if}
    </div>
  </div>
</div>

<style>
  .watch {
    display: flex;
    flex-direction: column;
    min-height: 0;
    background: var(--term-bg, #1e1e1e);
    border-radius: 10px;
    overflow: hidden;
  }

  .tools {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 4px 8px;
    font-size: 12px;
    color: var(--text-muted);
    background: var(--surface-raised);
  }

  .zoom {
    min-height: 32px;
    padding: 0 12px;
    border-radius: 8px;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
  }

  .pan {
    overflow: auto;
    -webkit-overflow-scrolling: touch;
    overscroll-behavior: contain;
    padding: 6px;
    flex: 1;
    min-height: 0;
  }

  .grid {
    position: relative;
    font-family: var(--font-mono, ui-monospace, 'SF Mono', Menlo, Consolas, monospace);
    line-height: 1.2;
    color: var(--term-fg, #d4d4d4);
    white-space: pre;
  }

  .row {
    height: 1.2em;
    overflow: hidden;
  }

  .cursor {
    position: absolute;
    width: 1ch;
    height: 1.2em;
    background: var(--term-fg, #d4d4d4);
    opacity: 0.55;
  }
</style>
