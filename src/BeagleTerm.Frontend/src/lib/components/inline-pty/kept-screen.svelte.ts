/** The screen a finished block keeps: taken at its end, drawn again on a remount, and shown as text. */
import { untrack } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { screenRuns, textPieces, type TextPiece } from '$lib/terminal/screen-text';
import type { XtermModule } from '$lib/terminal/xterm-loader';
import { themeStore } from '$lib/theme/theme.svelte';
import type { ExecutionRenderState } from '$lib/types';
import { createPtyInstance, measureCellDimensions, computeShrinkHeight } from '$lib/utils/pty-setup';
import type { Links } from './links';
import type { PtyBlock, BlockProps } from './block.svelte';

/** What the other parts of the block do for this one. */
export interface KeptScreenDeps {
  linkContext: Links['linkContext'];
}

export function createKeptScreen(block: PtyBlock, props: BlockProps, deps: KeptScreenDeps) {
  /*
   * A finished block is shown as text, not as its canvas: the browser cannot select into a canvas, so
   * a drag across blocks could not take part of one's output (screen-text.ts). Its program is gone, so
   * the screen never changes again and the text is derived from the buffer once it is final — at
   * shrinkToContent, which a live exit and a replayed record both end with. Nothing is kept on the
   * DOM: a remount replays the record and derives it again. A picture a program drew exists only on
   * the canvas, so a block holding one keeps it; fullscreen shows the canvas too.
   */
  /** Bumped when the exited block's screen is final (shrinkToContent); 0 until then. */
  let finalScreen = $state(0);
  /** The terminal's row height, so the text's rows sit where the canvas drew them. */
  let textLineHeight = $state(0);
  const pieces: TextPiece[] | null = $derived.by(() => {
    if (!block.exited || finalScreen === 0 || !block.pty || block.pty.hasImages()) return null;
    return textPieces(screenRuns(block.pty.terminal.buffer.active, themeStore.getXtermTheme()));
  });
  const textShown = $derived(block.exited && !props.isFullscreen && pieces !== null);
  const textTheme = $derived(themeStore.getXtermTheme());

  /** The store already holds this terminal's final screen (shrinkToContent, or a replay of it). */
  let screenSaved = false;

  /**
   * Shrink the terminal wrapper to fit the actual content height after the
   * PTY process exits. This prevents exited terminals from keeping their
   * full 300px height when they only have a few lines of output.
   *
   * The computed height is stored in the desktopStore (ExecutionRenderState),
   * NOT in DOM dataset attributes. This is critical because Svelte destroys
   * and recreates components when the user switches desktops — DOM state is
   * lost, but store state survives.
   */
  function shrinkToContent() {
    if (!block.pty || !block.wrapperRef) return;
    if (!block.cellHeight) {
      const dims = measureCellDimensions(block.pty.terminal);
      block.cellHeight = dims.height;
    }
    const buf = block.pty.terminal.buffer.active;
    let { usedLines } = computeShrinkHeight(buf, block.cellHeight, 0, block.maxCursorY);
    // The alternate screen has no scrollback: made shorter than its cursor's row, it drops rows from the top for good.
    if (buf.type === 'alternate') usedLines = Math.max(usedLines, buf.cursorY + 1);
    // Behind the text the terminal is not seen, so it keeps its own rows: given all of them it drew the whole output
    // a second time, unseen. drawEveryRow gives them when it is what is looked at.
    const behindText = block.exited && !props.isFullscreen && !block.pty.hasImages();
    if (usedLines < block.pty.terminal.rows) {
      // Fewer rows hold fewer lines, and xterm would drop the oldest: the rows given up become scrollback.
      block.pty.terminal.options.scrollback = (block.pty.terminal.options.scrollback ?? 1000) + block.pty.terminal.rows - usedLines;
    }
    if (!behindText || usedLines < block.pty.terminal.rows) block.pty.terminal.resize(block.pty.terminal.cols, usedLines);
    block.pty.terminal.scrollToTop();
    const dims = (block.pty.terminal as any)?._core?._renderService?.dimensions;
    // The row's exact height: css.cell.height is the canvas' rounded one shared out, which adds up over many rows.
    const rowHeight: number = dims?.device?.cell?.height / window.devicePixelRatio || block.cellHeight;
    const canvasH: number = behindText ? usedLines * rowHeight : dims?.css?.canvas?.height || usedLines * block.cellHeight;
    const style = getComputedStyle(block.wrapperRef);
    const borderH = parseFloat(style.borderTopWidth) + parseFloat(style.borderBottomWidth);
    const h = `${Math.ceil(canvasH + borderH)}px`;
    block.wrapperRef.style.height = h;
    block.wrapperRef.style.minHeight = 'auto';
    // Persist to store so height AND contents survive component destroy/recreate
    // Only the rows with output: where the cursor sat higher, fitting added blank rows below, and each remount would
    // keep more of them until they pushed the output out.
    const screen = captureScreen(buf.type === 'alternate' ? undefined : Math.min(usedLines, buf.length));
    desktopStore.updateExecutionRenderState(props.executionId, screen ? { shrunkHeight: h, screen } : { shrunkHeight: h });
    if (screen) screenSaved = true;
    if (block.exited) {
      textLineHeight = rowHeight;
      finalScreen++;
    }
  }

  /** A finished block opened to the full screen shows its terminal, with every row there is to scroll through. */
  function drawEveryRow() {
    if (!block.pty || block.destroyed) return;
    const { usedLines } = computeShrinkHeight(block.pty.terminal.buffer.active, block.cellHeight, 0, block.maxCursorY);
    if (usedLines > block.pty.terminal.rows) block.pty.terminal.resize(block.pty.terminal.cols, usedLines);
    block.pty.terminal.scrollToTop();
  }
  $effect(() => {
    if (block.exited && props.isFullscreen && finalScreen > 0) untrack(drawEveryRow);
  });

  /** The terminal's screen as replayable bytes (see ExecutionRenderState.screen): its first `lines` rows, or all of it. */
  function captureScreen(lines?: number): ExecutionRenderState['screen'] | undefined {
    if (!block.pty) return undefined;
    try {
      const marks = block.pty.promptMarks();
      const range = lines ? { start: 0, end: lines - 1 } : undefined;
      return {
        data: block.pty.serializeAddon.serialize({ range }),
        cols: block.pty.terminal.cols,
        ...(block.pty.terminal.buffer.active.type === 'alternate' ? { rows: block.pty.terminal.rows } : {}),
        ...(marks.length ? { marks } : {})
      };
    } catch (err) {
      console.warn('[pty] could not serialize the terminal screen', err);
      return undefined;
    }
  }

  /**
   * Draws a completed block's saved screen into a fresh, read-only terminal, then fits the block
   * to it exactly as the exit did. No process, no subscriptions: the block is a record now.
   */
  function replayScreen(xterm: XtermModule, screen: NonNullable<ExecutionRenderState['screen']>) {
    if (!block.containerRef) return;
    // A record never streams again: no WebGL context for it (gpu-renderer.ts). Its links still open
    // the way a live terminal's do — without them the addon's own handler called window.open, which
    // in the desktop window is a bare WebView or nothing, so a URL in a finished block was dead.
    block.pty = createPtyInstance(xterm, block.containerRef, undefined, deps.linkContext(), false);
    block.pty.terminal.options.disableStdin = true;
    drawScreen(screen, shrinkToContent);
  }

  /** Writes a kept screen into the terminal; `drawn` once it is parsed. */
  function drawScreen(screen: NonNullable<ExecutionRenderState['screen']>, drawn?: () => void) {
    if (!block.pty) return;
    // The width it was drawn at, so nothing re-wraps; shrinkToContent sets the rows.
    if (screen.cols > 1) block.pty.terminal.resize(screen.cols, Math.max(block.pty.terminal.rows, screen.rows ?? 0));
    // What was kept is all the terminal held: its scrollback and the rows below it. This terminal can have fewer rows
    // than that one had, and would drop the oldest lines to fit, for good: the screen is kept again after the replay.
    block.pty.terminal.options.scrollback = (block.pty.terminal.options.scrollback ?? 1000) + 1000;
    block.pendingWrites++;
    block.pty.terminal.write(screen.data, () => {
      block.pendingWrites--;
      if (block.destroyed || !block.pty) return;
      if (screen.marks?.length) block.pty.restorePromptMarks(screen.marks);
      drawn?.();
    });
  }

  return {
    get pieces() { return pieces; },
    get textShown() { return textShown; },
    get textTheme() { return textTheme; },
    get textLineHeight() { return textLineHeight; },
    get screenSaved() { return screenSaved; },
    set screenSaved(value: boolean) { screenSaved = value; },
    shrinkToContent, captureScreen, replayScreen, drawScreen
  };
}

export type KeptScreen = ReturnType<typeof createKeptScreen>;
