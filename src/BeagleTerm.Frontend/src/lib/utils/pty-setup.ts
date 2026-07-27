import { Terminal } from '@xterm/xterm';
import { WebLinksAddon } from '@xterm/addon-web-links';
import { Unicode11Addon } from '@xterm/addon-unicode11';
import { UnicodeGraphemesAddon } from '@xterm/addon-unicode-graphemes';
import { SerializeAddon } from '@xterm/addon-serialize';
import { themeStore } from '$lib/theme/theme.svelte';

export const PTY_FONT_SIZE = 14;
export const PTY_LINE_HEIGHT = 1.0;
export const PTY_FONT_FAMILY = 'Cascadia Mono, Consolas, Menlo, Monaco, monospace';
// MUST match the `--scrollbar-width` CSS custom property in global.css. The xterm
// viewport forces `overflow-y: scroll` and styles its scrollbar to that width, so the
// column math must reserve exactly that many pixels or the last column drifts. Keep the
// two in sync — they are the single source of truth for usable terminal width.
export const PTY_SCROLLBAR_WIDTH = 10;

export interface PtyInstance {
  terminal: Terminal;
  serializeAddon: SerializeAddon;
  dispose: () => void;
}

type XtermElement = HTMLElement & { __beagleXterm?: Terminal };

export function exposeTerminalForTests(terminal: Terminal): () => void {
  const element = terminal.element as XtermElement | undefined;
  if (!element || !import.meta.env.DEV) return () => {};

  element.__beagleXterm = terminal;
  return () => {
    if (element.__beagleXterm === terminal) delete element.__beagleXterm;
  };
}

export function createPtyInstance(
  container: HTMLElement,
  keyEventHandler?: (event: KeyboardEvent) => boolean
): PtyInstance {
  const terminal = new Terminal({
    cursorBlink: true,
    cursorStyle: 'block',
    fontFamily: PTY_FONT_FAMILY,
    fontSize: PTY_FONT_SIZE,
    lineHeight: PTY_LINE_HEIGHT,
    convertEol: true,
    rescaleOverlappingGlyphs: true,
    theme: themeStore.getXtermTheme(),
    allowProposedApi: true
  });

  const unicode11Addon = new Unicode11Addon();
  terminal.loadAddon(unicode11Addon);
  terminal.unicode.activeVersion = '11';

  const unicodeGraphemesAddon = new UnicodeGraphemesAddon();
  terminal.loadAddon(unicodeGraphemesAddon);

  const webLinksAddon = new WebLinksAddon();
  terminal.loadAddon(webLinksAddon);

  const serializeAddon = new SerializeAddon();
  terminal.loadAddon(serializeAddon);

  if (keyEventHandler) {
    terminal.attachCustomKeyEventHandler(keyEventHandler);
  }

  terminal.open(container);
  const disposeTestExposure = exposeTerminalForTests(terminal);
  const unregisterTheme = themeStore.registerTerminal(terminal);

  return {
    terminal,
    serializeAddon,
    dispose: () => {
      unregisterTheme();
      disposeTestExposure();
      terminal.dispose();
    }
  };
}

export function measureCellDimensions(terminal: Terminal): { width: number; height: number } {
  const core = (terminal as any)?._core;
  const dims = core?._renderService?.dimensions;
  if (dims?.css?.cell?.width && dims?.css?.cell?.height) {
    return { width: dims.css.cell.width, height: dims.css.cell.height };
  }
  const canvas = document.createElement('canvas');
  const ctx = canvas.getContext('2d')!;
  ctx.font = `${PTY_FONT_SIZE}px ${PTY_FONT_FAMILY}`;
  const metrics = ctx.measureText('W');
  return { width: metrics.width, height: Math.ceil(PTY_FONT_SIZE * PTY_LINE_HEIGHT) };
}

/** Minimal buffer interface for shrink calculation (matches xterm IBuffer). */
export interface ShrinkBuffer {
  readonly length: number;
  getLine(y: number): { translateToString(trimRight?: boolean): string } | undefined;
}

/**
 * Compute how many rows an exited terminal should display and the wrapper height.
 * @param buf          xterm active buffer
 * @param cellHeight   CSS-pixel height of one cell row
 * @param borderH      total vertical border (top + bottom) in CSS pixels
 * @param maxCursorY   highest cursor Y seen during the session (fallback when buffer is cleared)
 * @returns            { usedLines, height } — usedLines is the row count, height includes borders
 */
export function computeShrinkHeight(
  buf: ShrinkBuffer,
  cellHeight: number,
  borderH: number,
  maxCursorY = 0,
): { usedLines: number; height: number } {
  // Scan backwards for last non-empty line
  let usedLines = 0;
  for (let i = buf.length - 1; i >= 0; i--) {
    const line = buf.getLine(i);
    if (line && line.translateToString(true).trim() !== '') {
      usedLines = i + 1;
      break;
    }
  }
  // Fallback: use tracked max cursor position if buffer was cleared by resize
  if (usedLines === 0 && maxCursorY > 0) {
    usedLines = maxCursorY + 1;
  }
  if (usedLines === 0) usedLines = 1;
  const height = Math.ceil(usedLines * cellHeight + borderH);
  return { usedLines, height };
}

export function calculateDimensions(
  terminal: Terminal,
  containerWidth: number,
  containerHeight: number,
  cachedCellWidth?: number,
  cachedCellHeight?: number
): { cols: number; rows: number; cellWidth: number; cellHeight: number } {
  let cellWidth = cachedCellWidth || 0;
  let cellHeight = cachedCellHeight || 0;
  if (!cellWidth || !cellHeight) {
    const dims = measureCellDimensions(terminal);
    cellWidth = dims.width;
    cellHeight = dims.height;
  }
  const availableWidth = containerWidth - PTY_SCROLLBAR_WIDTH;
  const cols = Math.max(Math.floor(availableWidth / cellWidth), 1);
  const rows = Math.max(Math.floor(containerHeight / cellHeight), 1);
  return { cols, rows, cellWidth, cellHeight };
}
