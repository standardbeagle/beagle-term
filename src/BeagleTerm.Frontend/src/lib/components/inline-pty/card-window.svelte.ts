/** The console's card size: a window onto the terminal, never a resize of it. */
import { untrack } from 'svelte';
import { cardCeilingPx as cardCeiling } from '$lib/utils/console-cards';
import { computeShrinkHeight } from '$lib/utils/pty-setup';
import { cardWindow } from '$lib/utils/pty-shrink';
import type { PtyBlock, BlockProps } from './block.svelte';
import type { LiveFit } from './live-fit.svelte';

export function createCardWindow(block: PtyBlock, props: BlockProps, fit: LiveFit) {
  // ── Card window ─────────────────────────────────────────────────────────────
  // The console sizes its interactive cards (focused 60 %, others a 3-line glance). Shrinking the terminal's box
  // would resize the PTY on every focus change, so a card size is a WINDOW instead: the terminal's container is
  // pinned at the height it has (the ResizeObserver never fires, the program keeps its rows), the wrapper clips it,
  // and the container is slid up so the last drawn row and the cursor sit at the window's bottom. Leaving the card
  // size puts back exactly what was there. A transform moves the canvas and its hit-testing together, so clicks,
  // selection and links land where they are drawn.
  let cardWindowOn = false;
  let cardSaved: { wrapperH: string; wrapperMin: string; containerH: string } | null = null;
  let cardShown = $state<'focus' | 'glance' | null>(null);

  function cardCeilingPx(): number | null {
    if (!props.cardSize || !block.cellHeight || !block.pty) return null;
    const t = block.pty.terminal;
    return cardCeiling(props.cardSize.size, props.cardSize.focusPx, block.cellHeight, { rows: t.rows, alternate: t.buffer.active.type === 'alternate' });
  }

  function applyCardWindow() {
    if (block.destroyed || !block.wrapperRef || !block.containerRef || !block.pty) return;
    const ceiling = block.exited || props.isFullscreen ? null : cardCeilingPx();
    if (ceiling === null) { releaseCardWindow(); return; }
    if (!cardWindowOn) {
      const pinned = block.containerRef.getBoundingClientRect().height;
      // No box (a parked or hidden desktop): nothing to window yet; the next write or prop change tries again.
      if (pinned < 30) return;
      cardSaved = { wrapperH: block.wrapperRef.style.height, wrapperMin: block.wrapperRef.style.minHeight, containerH: block.containerRef.style.height };
      block.containerRef.style.height = `${Math.round(pinned)}px`;
      block.wrapperRef.style.minHeight = '0';
      cardWindowOn = true;
    }
    const buf = block.pty.terminal.buffer.active;
    const { usedLines } = computeShrinkHeight(buf, block.cellHeight, 0, block.maxCursorY);
    const win = cardWindow({ rows: block.pty.terminal.rows, usedLines, baseY: buf.baseY, cursorY: buf.cursorY }, block.cellHeight, ceiling);
    const chrome = fit.wrapperBorderH() + fit.aboveTerminalH();
    block.wrapperRef.style.height = `${Math.ceil(win.heightPx + chrome)}px`;
    block.containerRef.style.transform = win.offsetPx > 0 ? `translateY(-${win.offsetPx}px)` : '';
    cardShown = props.cardSize?.size ?? null;
  }

  function releaseCardWindow() {
    if (!cardWindowOn) return;
    cardWindowOn = false;
    cardShown = null;
    if (block.containerRef) {
      block.containerRef.style.transform = '';
      block.containerRef.style.height = cardSaved?.containerH ?? '';
    }
    if (block.wrapperRef) {
      block.wrapperRef.style.height = cardSaved?.wrapperH ?? '';
      block.wrapperRef.style.minHeight = cardSaved?.wrapperMin ?? '';
    }
    cardSaved = null;
    // A running block resumes following its output from where it is now.
    if (fit.liveFit) fit.scheduleGrowLiveFit();
  }

  $effect(() => {
    void props.cardSize?.size;
    void props.cardSize?.focusPx;
    void block.exited;
    void props.isFullscreen;
    untrack(applyCardWindow);
  });

  // Full screen is owned by the layout: let go of the inline fit.
  $effect(() => {
    if (props.isFullscreen) fit.endLiveFit();
  });

  return {
    get cardWindowOn() { return cardWindowOn; },
    get cardShown() { return cardShown; },
    applyCardWindow, releaseCardWindow
  };
}

export type CardWindow = ReturnType<typeof createCardWindow>;
