/** The size of the terminal: fitted to its box, and told to the program. */
import { untrack } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { cellSizeKnown, noteCellSize } from '$lib/terminal/cell-pixels';
import { typographyStore } from '$lib/theme/typography.svelte';
import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
import { calculateDimensions, measureCellDimensions } from '$lib/utils/pty-setup';
import type { PtyBlock, BlockProps } from './block.svelte';

/** What the other parts of the block do for this one. */
export interface SizingDeps {
  growLiveFit(): void;
  takeGpuForBox(): void;
}

export function createSizing(block: PtyBlock, props: BlockProps, deps: SizingDeps) {
  /** Tells the program the size this terminal has now. */
  function tellSize() {
    if (!block.processId || block.exited) return;
    cellSizeTold = cellSizeKnown();
    processStore.resizeProcess(block.processId, block.lastCols, block.lastRows, block.routeManager(block.processId));
  }

  /** The program was last told its size with the size of a cell in it, which it draws pictures by. Plain: nothing renders it. */
  let cellSizeTold = false;

  /**
   * Note the size of a cell if none is known and xterm has measured one. That takes no box, so a program started unseen
   * has it too. Never over a known one: xterm's DOM renderer rounds the width to the whole row, so the same font measures
   * a hair different after a fit, and a picture that then covers another cell is left out when the terminal is painted again.
   */
  function noteMeasuredCells() {
    if (!block.pty || cellSizeKnown()) return;
    const cell = measureCellDimensions(block.pty.terminal);
    if (cell.measured) noteCellSize(cell.width, cell.height);
  }

  let resizeTimeoutId: ReturnType<typeof setTimeout> | null = null;
  let effectRefitTimeoutId: ReturnType<typeof setTimeout> | null = null;

  // Desktop lifecycle: save terminal state before hide, restore on show.
  // The callbacks are read when FIRED, not when registered, so the effect below
  // runs once; its cleanup unsubscribes on destroy — this component remounts on
  // every foreground-process switch, and each dead registration kept its DOM
  // refs alive for the desktop's lifetime.
  const desktopLifecycle = getDesktopLifecycle();
  const onDesktopHide = () => {
    if (!block.pty || !block.wrapperRef || block.destroyed) return;
    if (block.exited) {
      const h = block.wrapperRef.style.height;
      if (h) desktopStore.updateExecutionRenderState(props.executionId, { shrunkHeight: h });
    }
  };
  /** Fit with the cell size measured afresh, and tell the program if its size changed. */
  function refitAndTell() {
    const result = refitMeasured();
    // With no program to tell yet, the size is not noted as told: the first report of the box, once there is one, tells it.
    if (!block.processId || !result || (result.cols === block.lastCols && result.rows === block.lastRows)) return;
    block.lastCols = result.cols;
    block.lastRows = result.rows;
    tellSize();
  }
  const onDesktopShow = () => {
    if (!block.pty || !block.containerRef || block.destroyed || block.exited) return;
    // This runs before the browser reports the box, so before the box observer.
    deps.takeGpuForBox();
    refitAndTell();
    block.pty?.terminal.refresh(0, block.pty.terminal.rows - 1);
  };
  $effect(() => {
    const offHide = desktopLifecycle?.onHide(onDesktopHide);
    const offShow = desktopLifecycle?.onShow(onDesktopShow);
    return () => {
      offHide?.();
      offShow?.();
    };
  });

  // Re-fit terminal when fullscreen changes or a sibling fullscreen toggle occurs.
  // Also fires on desktop switch (refreshToken increments when desktop becomes active).
  //
  // IMPORTANT: Render state that must survive desktop switches is stored in the
  // desktopStore via ExecutionRenderState, NOT in DOM attributes (dataset) or
  // component-local variables. Svelte destroys components when their desktop is
  // hidden and recreates them on switch-back -- any DOM-only state is lost.
  $effect(() => {
    props.isFullscreen;
    props.refreshToken;
    if (block.pty && block.processId && block.containerRef) {
      if (effectRefitTimeoutId !== null) clearTimeout(effectRefitTimeoutId);
      effectRefitTimeoutId = setTimeout(() => {
        if (block.destroyed) return;
        if (block.exited) {
          const renderState = desktopStore.getExecutionRenderState(props.executionId);
          if (renderState?.shrunkHeight && block.wrapperRef) {
            block.wrapperRef.style.height = renderState.shrunkHeight;
            block.wrapperRef.style.minHeight = 'auto';
          }
        } else {
          refitAndTell();
          block.pty?.terminal.refresh(0, block.pty.terminal.rows - 1);
        }
      }, 50);
    }
  });

  // A new terminal font changes the size of a cell and not the box, so no observer reports it: the terminal kept its
  // columns and drew past its right edge, or short of it, until its box changed.
  $effect(() => {
    void typographyStore.current;
    untrack(() => {
      if (block.pty && block.processId && block.lastCols && !block.exited && !block.destroyed) refitAndTell();
    });
  });

  function fitTerminal(): { cols: number; rows: number } | null {
    if (!block.pty || !block.containerRef) return null;
    const rect = block.containerRef.getBoundingClientRect();
    if (rect.width < 50 || rect.height < 30) return null;
    const dims = calculateDimensions(block.pty.terminal, rect.width, rect.height, block.cellWidth, block.cellHeight);
    block.cellWidth = dims.cellWidth;
    block.cellHeight = dims.cellHeight;
    // A measured renderer size is the window's cell size (terminal/cell-pixels.ts): the daemon sizes
    // inline images with it. Zero (an estimate) is ignored there.
    noteCellSize(block.cellWidth, block.cellHeight);
    cellsEstimated = !dims.measured;
    block.pty.terminal.resize(dims.cols, dims.rows);
    return { cols: dims.cols, rows: dims.rows };
  }

  /**
   * Fit again with the cell size measured afresh. A terminal with no box (parked behind another
   * process, on a hidden desktop) cannot be measured, and it keeps the cell size it had: zeroing it
   * and failing left `cellHeight` at 0, and a running block — which starts one row tall and grows
   * with its output (live fit) — could then never grow. An idle program (agy at its prompt) showed
   * as a thin focused outline with nothing in it until it printed again. A fit that works also
   * catches the block up to what it already holds, for the same idle program.
   */
  function refitMeasured(): { cols: number; rows: number } | null {
    const prevWidth = block.cellWidth;
    const prevHeight = block.cellHeight;
    block.cellWidth = 0;
    block.cellHeight = 0;
    const result = fitTerminal();
    if (!result) {
      block.cellWidth = prevWidth;
      block.cellHeight = prevHeight;
      return null;
    }
    deps.growLiveFit();
    return result;
  }

  /**
   * True when the last fit had to estimate the cell size (xterm had not measured its cells yet).
   * The estimate runs narrow on a HiDPI screen, so that fit has a few columns too many: a long line
   * wrapped past the pane's right edge (measured: 270 columns where 268 fit). Plain: nothing renders it.
   */
  let cellsEstimated = false;
  let estimateRefit: { dispose(): void } | null = null;

  /**
   * After a fit that estimated: fit again once xterm has drawn, when its real cell size is known,
   * and tell the PTY — so the program rewraps at the width that is actually on screen. Waits for a
   * process to tell: the size the spawn asked for is the one to correct.
   */
  function refitOnceMeasured() {
    if (!block.pty || estimateRefit) return;
    estimateRefit = block.pty.terminal.onRender(() => {
      estimateRefit?.dispose();
      estimateRefit = null;
      if (block.destroyed || !block.pty) return;
      if (!block.processId) { noteMeasuredCells(); refitOnceMeasured(); return; }
      const result = refitMeasured();
      if (cellsEstimated) refitOnceMeasured();
      if (!result) return;
      // The same grid is still news to a program that was never told how big a cell is.
      const sameGrid = result.cols === block.lastCols && result.rows === block.lastRows;
      if (sameGrid && (cellSizeTold || !cellSizeKnown())) return;
      block.lastCols = result.cols;
      block.lastRows = result.rows;
      tellSize();
    });
  }

  function handleResize() {
    if (!block.pty || !block.processId) return;
    const rect = block.containerRef?.getBoundingClientRect();
    if (!rect || rect.width < 100 || rect.height < 30) return;
    // Compute target dims WITHOUT resizing xterm yet. Resizing xterm immediately
    // (before the sanity guard, and 100ms ahead of the backend SIGWINCH) is what
    // corrupts a TUI on drag-resize: the emulator reflows to a size the PTY hasn't
    // been told about. Guard first, then apply xterm + backend TOGETHER once the
    // drag settles so the two never disagree.
    const dims = calculateDimensions(block.pty.terminal, rect.width, rect.height, block.cellWidth, block.cellHeight);
    block.cellWidth = dims.cellWidth;
    block.cellHeight = dims.cellHeight;
    // A measured renderer size is the window's cell size (terminal/cell-pixels.ts): the daemon sizes
    // inline images with it. Zero (an estimate) is ignored there.
    noteCellSize(block.cellWidth, block.cellHeight);
    // Reject clearly-bogus transient layout ticks; a wide monitor legitimately
    // exceeds the old 200-col ceiling, so only fence off nonsense values.
    if (dims.cols < 10 || dims.rows < 2 || dims.cols > 1000 || dims.rows > 1000) return;
    // Cleared before the comparison: a box that shrank and came back within the delay has nothing to
    // apply, and the pending size of its middle must not be.
    if (resizeTimeoutId !== null) { clearTimeout(resizeTimeoutId); resizeTimeoutId = null; }
    if (dims.cols === block.lastCols && dims.rows === block.lastRows) return;
    resizeTimeoutId = setTimeout(() => {
      resizeTimeoutId = null;
      if (!block.pty || !block.processId || block.destroyed) return;
      block.pty.terminal.resize(dims.cols, dims.rows);
      block.lastCols = dims.cols;
      block.lastRows = dims.rows;
      tellSize();
    }, 100);
  }

  function dispose() {
    estimateRefit?.dispose();
    estimateRefit = null;
    if (resizeTimeoutId !== null) clearTimeout(resizeTimeoutId);
    if (effectRefitTimeoutId !== null) clearTimeout(effectRefitTimeoutId);
  }

  return {
    get cellSizeTold() { return cellSizeTold; },
    set cellSizeTold(value: boolean) { cellSizeTold = value; },
    get cellsEstimated() { return cellsEstimated; },
    tellSize, noteMeasuredCells, fitTerminal, refitOnceMeasured, handleResize, dispose
  };
}

export type Sizing = ReturnType<typeof createSizing>;
