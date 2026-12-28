<script lang="ts">
  /**
   * A terminal's screen on a phone (DESIGN.md "Mobile UI › Terminal view"): the daemon's rows drawn as DOM, two ways
   * (`screen-layout.ts`). WRAPPED, the default: the lines the terminal soft-wrapped joined back and wrapped again at
   * the phone's width, at a readable size. GRID: the desktop's exact cols×rows fitted to the width, which a
   * full-screen program needs and which the alternate screen always gets. Pinch, or A−/A+, to change the text size
   * (remembered on this device, `term-zoom.ts`; the wrap/grid choice too, `term-wrap.ts`), and pan by scrolling.
   * Nothing here can change the terminal: there is no emulator, no PTY, and no size of the phone's that reaches the
   * daemon.
   *
   * Links are the desktop terminal's: web addresses and OSC 8 hyperlinks open in the phone's browser, and a file
   * path (with its `:line`) is handed to `onpath`.
   *
   * Styles go through the CSSOM (`el.style.cssText`), never a `style="…"` attribute: the web host's CSP
   * (`default-src 'self'`) refuses inline style attributes from markup.
   */
  import { runStyle, type PreviewDefaults } from '$lib/utils/preview-style';
  import { attachTouchScroll, type WheelDirection, type Point } from '$lib/utils/touch-scroll';
  import { cellAt, dragAction, notchBytes } from '../drag-scroll';
  import type { ScreenState } from '../screen-model';
  import { layoutScreen, pathLabel, segmentsByRow, type ScreenLink, type Segment } from '../screen-layout';
  import { loadWrap, saveWrap, wrapsNow, WRAP_DEFAULT_FONT_PX } from '../term-wrap';
  import {
    canGrow,
    canShrink,
    clampFont,
    createPinch,
    effectiveFontPx,
    fitFontPx,
    loadFont,
    saveFont,
    stepFont,
    MAX_FONT_PX,
    MIN_FONT_PX,
    type TermFontSize
  } from '../term-zoom';

  type PathLink = Extract<ScreenLink, { kind: 'path' }>;

  interface Props {
    screen: ScreenState;
    /** A file path on screen was tapped. */
    onpath?: (link: PathLink) => void;
    /** A link was pressed and held (its menu), or the Links button was pressed (`links`: the screen's, newest first). */
    onlinks?: (links: ScreenLink[], link?: ScreenLink) => void;
    /**
     * A drag's notch, as the bytes the program asked for (`drag-scroll.ts`): wheel reports, or arrows on the
     * alternate screen. Absent where the phone may not type — then a drag only pans.
     */
    onscroll?: (bytes: string) => void;
  }

  let { screen, onpath, onlinks, onscroll }: Props = $props();

  let width = $state(360);
  /** The size this device chose (null: fit the width, or the wrap view's default), remembered across views and reloads. */
  let chosen = $state<TermFontSize>(loadFont());
  /** Whether this device wraps lines (the default) or shows the exact grid. */
  let wrapChosen = $state(loadWrap());
  const wrap = $derived(wrapsNow(wrapChosen, screen.alt));

  // The wrap view has no "fit": its lines are as wide as the phone at any size, so its zoom is a plain size.
  const fitPx = $derived(wrap ? 0 : fitFontPx(width, screen.cols));
  const fontPx = $derived(wrap ? (chosen ?? WRAP_DEFAULT_FONT_PX) : effectiveFontPx(chosen, fitPx));

  const lines = $derived(layoutScreen(screen, { cursor: wrap, trimBottom: wrap }));
  const byRow = $derived(wrap ? [] : segmentsByRow(lines, screen.rows));

  function toggleWrap(): void {
    wrapChosen = !wrapChosen;
    saveWrap(wrapChosen);
  }

  function smaller(): void {
    choose(wrap ? clampFont(Math.ceil(fontPx - 0.01) - 1) : stepFont(chosen, fitPx, -1));
  }
  function larger(): void {
    choose(wrap ? clampFont(Math.floor(fontPx + 0.01) + 1) : stepFont(chosen, fitPx, 1));
  }
  const mayShrink = $derived(wrap ? fontPx > MIN_FONT_PX + 0.01 : canShrink(chosen));
  const mayGrow = $derived(wrap ? fontPx < MAX_FONT_PX - 0.01 : canGrow(chosen, fitPx));

  function segCss(seg: Segment): string {
    return seg.run ? runStyle(seg.run, defaults) : '';
  }

  /** Every link on screen, the newest (lowest) first, each once: the Links button's list. */
  const screenLinks = $derived.by(() => {
    const seen = new Set<string>();
    const out: ScreenLink[] = [];
    for (let i = lines.length - 1; i >= 0; i--) {
      for (const seg of lines[i].segments) {
        if (!seg.link) continue;
        const key = seg.link.kind === 'url' ? `u:${seg.link.url}` : `p:${pathLabel(seg.link)}`;
        if (seen.has(key)) continue;
        seen.add(key);
        out.push(seg.link);
      }
    }
    return out;
  });

  /** A press and hold on a link (a phone's context menu) shows its menu rather than the browser's. */
  function holdLink(e: Event, link: ScreenLink): void {
    if (!onlinks) return;
    e.preventDefault();
    onlinks(screenLinks, link);
  }

  function tapPath(e: MouseEvent, link: PathLink): void {
    e.preventDefault();
    onpath?.(link);
  }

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

  const gridCss = $derived(wrap ? `font-size:${fontPx.toFixed(2)}px` : `font-size:${fontPx.toFixed(2)}px;width:${screen.cols}ch`);
  const cursorCss = $derived(
    `left:${screen.cursor.col}ch;top:calc(${screen.cursor.row} * 1.2em);`
  );

  // ---- drag to scroll the program ------------------------------------------------------------------
  const drag = $derived(onscroll ? dragAction(screen.input, screen.alt) : 'none');

  /**
   * A one-finger vertical drag scrolls the PROGRAM when it draws its own scrolling (`touch-scroll.ts`): a
   * full-screen Claude Code, a pager. A view zoomed past the screen's height pans first and notches at its edge;
   * a sideways drag, a tap, a hold and a pinch are left alone.
   */
  function dragScroll(node: HTMLElement) {
    const canPan = (direction: WheelDirection) =>
      direction === 'up' ? node.scrollTop > 0 : node.scrollTop + node.clientHeight < node.scrollHeight - 1;
    return {
      destroy: attachTouchScroll(node, {
        claim: (direction) => drag !== 'none' && !canPan(direction),
        notch: (direction, at) => {
          const bytes = notchBytes(direction, cellUnder(node, at), screen.input, screen.alt);
          if (bytes) onscroll?.(bytes);
        }
      })
    };
  }

  /** The 1-based cell under a finger: from the grid's box, or (wrapped lines) the row of the line it is on. */
  function cellUnder(node: HTMLElement, at: Point): { col: number; row: number } {
    const grid = node.querySelector('.grid') as HTMLElement | null;
    if (!wrap && grid) return cellAt(at, grid.getBoundingClientRect(), screen.cols, screen.rows);
    const hit = document.elementFromPoint(at.x, at.y)?.closest('[data-row]') as HTMLElement | null;
    const row = Number(hit?.dataset.row);
    return { col: 1, row: Number.isFinite(row) ? Math.min(screen.rows, row + 1) : Math.ceil(screen.rows / 2) };
  }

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

{#snippet piece(seg: Segment)}{#if seg.link?.kind === 'url'}<a class="link" href={seg.link.url} target="_blank" rel="noopener noreferrer"
  use:css={segCss(seg)} data-testid="watch-link" data-href={seg.link.url} oncontextmenu={(e) => holdLink(e, seg.link!)}>{seg.text}</a>{:else if seg.link?.kind === 'path'}{@const link = seg.link}<a
  class="link path" href="#path" role="button" use:css={segCss(seg)} onclick={(e) => tapPath(e, link)} oncontextmenu={(e) => holdLink(e, link)} data-testid="watch-path"
  data-path={link.path} data-line={link.line}>{seg.text}</a>{:else}<span use:css={segCss(seg)} class:cursor-cell={seg.cursor}>{seg.text}</span>{/if}{/snippet}

<div class="watch" bind:clientWidth={width} data-testid="watch-screen" data-cols={screen.cols} data-rows={screen.rows}
  data-font-px={fontPx.toFixed(1)} data-fit={(!wrap && chosen === null) || undefined} data-wrap={wrap}
  data-drag={drag}>
  <div class="tools" role="toolbar" aria-label="Text size">
    <span class="geom">{screen.cols}×{screen.rows}{#if screen.alt}{' '}· full screen{/if}</span>
    <div class="sizes">
      {#if onlinks}
        <button type="button" class="zoom links" onclick={() => onlinks?.(screenLinks)} data-testid="watch-links"
          aria-label="Links on this screen" title="Links on this screen">Links</button>
      {/if}
      <button type="button" class="zoom wrap-toggle" aria-pressed={wrapChosen} disabled={screen.alt} onclick={toggleWrap}
        aria-label={wrapChosen ? 'Wrapping lines; show the exact grid' : 'Showing the exact grid; wrap lines'}
        title={screen.alt ? 'A full-screen program is always shown as its grid' : undefined}
        data-testid="watch-wrap-toggle">{wrapChosen ? 'Wrap' : 'Grid'}</button>
      <button type="button" class="zoom" disabled={!mayShrink} onclick={smaller}
        aria-label="Smaller text" data-testid="watch-zoom-out">A−</button>
      {#if !wrap}
        <button type="button" class="zoom fit" disabled={chosen === null} onclick={() => choose(null)}
          aria-label="Fit to width" data-testid="watch-zoom-fit">Fit</button>
      {/if}
      <button type="button" class="zoom" disabled={!mayGrow} onclick={larger}
        aria-label="Larger text" data-testid="watch-zoom-in">A+</button>
    </div>
  </div>
  <div class="pan" class:wrapping={wrap} use:pinch use:dragScroll>
    {#if wrap}
      <div class="grid wrapped" use:css={gridCss} role="document" aria-label="Terminal screen">
        {#each lines as line (line.first)}
          <div class="line" class:rule={line.rule} data-row={line.first} data-last-row={line.last}>{#each line.segments as seg, j (j)}{@render piece(seg)}{/each}</div>
        {/each}
      </div>
    {:else}
      <div class="grid" use:css={gridCss} role="document" aria-label="Terminal screen">
        {#each byRow as segs, i (i)}
          <div class="row" data-row={i}>{#each segs as seg, j (j)}{@render piece(seg)}{/each}</div>
        {/each}
        {#if screen.cursor.visible && !screen.exited}
          <span class="cursor" use:css={cursorCss} aria-hidden="true"></span>
        {/if}
      </div>
    {/if}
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

  .pan.wrapping {
    /* Lines wrap at the phone's width: nothing to pan sideways. */
    overflow-x: hidden;
    touch-action: pan-y;
  }

  .grid.wrapped {
    width: 100%;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    word-break: break-word;
  }

  .line {
    min-height: 1.2em;
  }

  /* A rule or a box edge is clipped at the width rather than wrapped into two. */
  .line.rule {
    white-space: pre;
    overflow: hidden;
  }

  .cursor-cell {
    outline: 1px solid var(--term-fg, #d4d4d4);
    background: color-mix(in srgb, var(--term-fg, #d4d4d4) 55%, transparent);
  }

  .link {
    color: inherit;
    text-decoration: underline;
    text-decoration-color: color-mix(in srgb, currentColor 60%, transparent);
    text-underline-offset: 2px;
    -webkit-tap-highlight-color: rgba(255, 255, 255, 0.2);
  }

  .wrap-toggle[aria-pressed='true'] {
    background: var(--surface-selected);
  }

  .cursor {
    position: absolute;
    width: 1ch;
    height: 1.2em;
    background: var(--term-fg, #d4d4d4);
    opacity: 0.55;
  }
</style>
