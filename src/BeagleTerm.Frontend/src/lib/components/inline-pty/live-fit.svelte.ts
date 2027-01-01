/** The height of a running block: it follows the output, and the program keeps its rows. */
import { computeShrinkHeight } from '$lib/utils/pty-setup';
import { computeLiveFitHeight } from '$lib/utils/pty-shrink';
import type { CardWindow } from './card-window.svelte';
import type { PtyBlock, BlockProps } from './block.svelte';

/** What the other parts of the block do for this one. */
export interface LiveFitDeps {
  readonly card: Pick<CardWindow, 'cardWindowOn' | 'applyCardWindow'>;
}

export function createLiveFit(block: PtyBlock, props: BlockProps, deps: LiveFitDeps) {
  // ── Live fit ────────────────────────────────────────────────────────────────
  // A running block used to hold the full inline height until it exited and then snapped to its
  // content (`git pull`: a tall empty box, then a jump). While live, only the VISIBLE wrapper
  // follows the output: the container keeps its full pixel height, so the ResizeObserver never
  // fires and the PTY keeps the full row count — the program is not sent a resize for cosmetics.
  // Growth only; a full-screen (alternate-buffer) program gets the whole area at once.
  let liveFit = false;
  let liveFullHeight = 0;
  /** `.inline-pty`'s height below. */
  const STANDARD_PTY_HEIGHT = 500;

  function wrapperBorderH(): number {
    if (!block.wrapperRef) return 0;
    const style = getComputedStyle(block.wrapperRef);
    return (parseFloat(style.borderTopWidth) || 0) + (parseFloat(style.borderBottomWidth) || 0);
  }

  function beginLiveFit(containerHeight: number) {
    if (liveFit || block.exited || props.isFullscreen || !block.wrapperRef || !block.containerRef || !block.cellHeight) return;
    liveFit = true;
    block.wrapperRef.style.minHeight = '0';
    const chrome = wrapperBorderH() + aboveTerminalH();
    // In a pane shorter than the standard height the box is held to the pane by `.fits-view`, not by a height of
    // its own: a pane made taller gives the program its rows back.
    const held = parseFloat(getComputedStyle(block.wrapperRef).maxHeight) < STANDARD_PTY_HEIGHT;
    liveFullHeight = held ? Math.max(containerHeight, STANDARD_PTY_HEIGHT - chrome) : containerHeight;
    block.containerRef.style.height = `${liveFullHeight}px`;
    block.wrapperRef.style.height = `${computeLiveFitHeight(1, block.cellHeight, chrome, liveFullHeight + chrome)}px`;
  }

  /**
   * What sits in the block above the terminal — the interruption marker ("session lost", with
   * Restart and Dismiss). The live fit sized the block from terminal rows alone, so a marker
   * pushed the rows down and the block's own overflow cut off the bottom: the "Could not attach"
   * line under it showed half a row until the block was dragged larger.
   */
  function aboveTerminalH(): number {
    return block.containerRef?.offsetTop ?? 0;
  }

  // The marker comes and goes on its own (an interruption reported or dismissed) with no output to
  // trigger a grow, so a change to the block's children re-fits it.
  $effect(() => {
    const el = block.wrapperRef;
    if (!el || typeof MutationObserver === 'undefined') return;
    const observer = new MutationObserver(() => scheduleGrowLiveFit());
    observer.observe(el, { childList: true });
    return () => observer.disconnect();
  });

  // A flood calls back once per parsed chunk — hundreds a second — and growLiveFit scans the buffer
  // from the bottom and touches layout. Its answer only matters once per painted frame.
  let liveFitFrameId: number | null = null;
  function scheduleGrowLiveFit() {
    if ((!liveFit && !deps.card.cardWindowOn && !props.cardSize) || liveFitFrameId !== null || block.destroyed) return;
    liveFitFrameId = requestAnimationFrame(() => {
      liveFitFrameId = null;
      if (!block.destroyed) growLiveFit();
    });
  }

  function growLiveFit() {
    if (deps.card.cardWindowOn || (props.cardSize && !block.exited)) { deps.card.applyCardWindow(); return; }
    if (!liveFit || !block.pty || !block.wrapperRef || !block.cellHeight) return;
    const buf = block.pty.terminal.buffer.active;
    const { usedLines } = computeShrinkHeight(buf, block.cellHeight, 0, block.maxCursorY);
    const chrome = wrapperBorderH() + aboveTerminalH();
    const next = computeLiveFitHeight(usedLines, block.cellHeight, chrome, liveFullHeight + chrome, buf.type === 'alternate');
    if (next > (parseFloat(block.wrapperRef.style.height) || 0)) block.wrapperRef.style.height = `${next}px`;
  }

  /** @param keepHeight leave the wrapper at the height it shows now (a manual drag starts from it). */
  function endLiveFit(keepHeight = false) {
    if (!liveFit) return;
    liveFit = false;
    const shown = block.wrapperRef?.getBoundingClientRect().height ?? 0;
    if (block.containerRef) block.containerRef.style.height = '';
    if (block.wrapperRef) {
      block.wrapperRef.style.minHeight = '';
      block.wrapperRef.style.height = keepHeight && shown > 0 ? `${Math.round(shown)}px` : '';
    }
  }

  function dispose() {
    if (liveFitFrameId !== null) cancelAnimationFrame(liveFitFrameId);
    liveFitFrameId = null;
  }

  return {
    get liveFit() { return liveFit; },
    beginLiveFit, scheduleGrowLiveFit, growLiveFit, endLiveFit, wrapperBorderH, aboveTerminalH, dispose
  };
}

export type LiveFit = ReturnType<typeof createLiveFit>;
