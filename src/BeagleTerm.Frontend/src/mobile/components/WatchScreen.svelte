<script lang="ts">
  /**
   * A terminal's screen on a phone (DESIGN.md "Mobile UI › Terminal view"): the daemon's rows drawn as DOM, at the
   * desktop's own cols×rows, fitted to the phone's width. Pinch, or A−/A+, to change the text size (remembered on this
   * device, `term-zoom.ts`), and pan by scrolling. Nothing here can change the terminal: there is no emulator, no PTY, and no size of the phone's that
   * reaches the daemon.
   *
   * Styles go through the CSSOM (`el.style.cssText`), never a `style="…"` attribute: the web host's CSP
   * (`default-src 'self'`) refuses inline style attributes from markup.
   */
  import { runStyle, type PreviewDefaults } from '$lib/utils/preview-style';
  import { rowRuns, type ScreenState } from '../screen-model';
  import {
    canGrow,
    canShrink,
    createPinch,
    effectiveFontPx,
    fitFontPx,
    loadFont,
    saveFont,
    stepFont,
    type TermFontSize
  } from '../term-zoom';

  interface Props {
    screen: ScreenState;
  }

  let { screen }: Props = $props();

  let width = $state(360);
  /** The size this device chose (null: fit the width), remembered across views and reloads. */
  let chosen = $state<TermFontSize>(loadFont());

  const fitPx = $derived(fitFontPx(width, screen.cols));
  const fontPx = $derived(effectiveFontPx(chosen, fitPx));

  function choose(next: TermFontSize): void {
    chosen = next;
    saveFont(next);
  }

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
  /**
   * Two fingers change the font size (`createPinch`); one finger scrolls natively. `touch-action: pan-x pan-y` on
   * the pan area keeps the browser from zooming the page, which would scale the fixed view without reflowing it.
   */
  function pinch(node: HTMLElement) {
    const tracker = createPinch({
      current: () => fontPx,
      fit: () => fitPx,
      apply: (size) => (chosen = size),
      commit: choose
    });
    const start = (e: TouchEvent) => tracker.start(e.touches);
    const move = (e: TouchEvent) => {
      if (tracker.move(e.touches) && e.cancelable) e.preventDefault();
    };
    const end = (e: TouchEvent) => tracker.end(e.touches);
    node.addEventListener('touchstart', start, { passive: true });
    node.addEventListener('touchmove', move, { passive: false });
    node.addEventListener('touchend', end, { passive: true });
    node.addEventListener('touchcancel', end, { passive: true });
    return {
      destroy() {
        node.removeEventListener('touchstart', start);
        node.removeEventListener('touchmove', move);
        node.removeEventListener('touchend', end);
        node.removeEventListener('touchcancel', end);
      }
    };
  }
</script>

<div class="watch" bind:clientWidth={width} data-testid="watch-screen" data-cols={screen.cols} data-rows={screen.rows}
  data-font-px={fontPx.toFixed(1)} data-fit={chosen === null || undefined}>
  <div class="tools" role="toolbar" aria-label="Text size">
    <span class="geom">{screen.cols}×{screen.rows}{#if screen.alt} · full screen{/if}</span>
    <div class="sizes">
      <button type="button" class="zoom" disabled={!canShrink(chosen)} onclick={() => choose(stepFont(chosen, fitPx, -1))}
        aria-label="Smaller text" data-testid="watch-zoom-out">A−</button>
      <button type="button" class="zoom fit" disabled={chosen === null} onclick={() => choose(null)}
        aria-label="Fit to width" data-testid="watch-zoom-fit">Fit</button>
      <button type="button" class="zoom" disabled={!canGrow(chosen, fitPx)} onclick={() => choose(stepFont(chosen, fitPx, 1))}
        aria-label="Larger text" data-testid="watch-zoom-in">A+</button>
    </div>
  </div>
  <div class="pan" use:pinch>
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

  .sizes {
    display: flex;
    gap: 4px;
  }

  .zoom {
    min-height: 44px;
    min-width: 44px;
    padding: 0 10px;
    font-weight: 600;
    touch-action: manipulation;
    border-radius: 8px;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
  }

  .zoom:disabled {
    opacity: 0.4;
  }

  .pan {
    overflow: auto;
    /* One finger pans natively; two are the pinch above, never the browser's page zoom. */
    touch-action: pan-x pan-y;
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
