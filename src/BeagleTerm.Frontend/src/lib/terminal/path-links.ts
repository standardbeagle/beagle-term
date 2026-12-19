/**
 * File paths printed in a terminal, made clickable — the same detector agent chats use
 * (agent-path-links.ts), so a path Claude Code prints in a terminal links exactly as one in an
 * `/acp` reply does. The web-links addon only knows URLs, and a program rarely wraps a path in an
 * OSC 8 hyperlink, so without this a terminal's paths were plain text.
 *
 * A soft-wrapped row is read together with the rows it continues, so a path the terminal wrapped
 * is one link across them. A path a PROGRAM broke with a real newline is two rows to the terminal
 * and is not joined — nothing on screen says the halves belong together.
 *
 * Only `import type` from xterm: this file is unit-tested, and no test may load the emulator (AGENTS.md).
 */
import type { IBufferCell, IBufferLine, ILink, ILinkProvider, Terminal } from '@xterm/xterm';
import { findPaths, type PathMatch } from '$lib/utils/agent-path-links';

/** The part of xterm's buffer this reads, so a test can hand it plain rows. */
export interface BufferLike {
  getLine(y: number): Pick<IBufferLine, 'isWrapped' | 'length' | 'getCell'> | undefined;
}

/** A path found on screen, with the cells it covers (1-based, end inclusive, as xterm ranges are). */
export interface ScreenPath extends PathMatch {
  range: { start: { x: number; y: number }; end: { x: number; y: number } };
}

/** Rows to read across at most, either way: a path is never longer than a screenful of rows. */
const MAX_JOINED_ROWS = 32;

/**
 * Every path whose text touches buffer row `y` (0-based), read across the soft-wrapped rows it is
 * part of. Each character is mapped back to its cell, so a wide character before a path does not
 * shift the link off it.
 */
export function pathsOnRow(buffer: BufferLike, y: number): ScreenPath[] {
  let first = y;
  while (first > 0 && y - first < MAX_JOINED_ROWS && buffer.getLine(first)?.isWrapped) first--;
  let last = y;
  while (last - y < MAX_JOINED_ROWS && buffer.getLine(last + 1)?.isWrapped) last++;

  let text = '';
  const cellOf: { x: number; y: number }[] = [];
  for (let row = first; row <= last; row++) {
    const line = buffer.getLine(row);
    if (!line) break;
    let cell: IBufferCell | undefined;
    for (let x = 0; x < line.length; x++) {
      cell = line.getCell(x, cell);
      if (!cell) break;
      const width = cell.getWidth();
      if (width === 0) continue; // the right half of a wide character
      const chars = cell.getChars() || ' ';
      for (let i = 0; i < chars.length; i++) cellOf.push({ x, y: row });
      text += chars;
    }
  }
  if (!/[/\\.]/.test(text)) return [];

  const out: ScreenPath[] = [];
  for (const match of findPaths(text)) {
    const start = cellOf[match.start];
    const end = cellOf[match.end - 1];
    if (!start || !end || end.y < y || start.y > y) continue;
    out.push({
      ...match,
      range: { start: { x: start.x + 1, y: start.y + 1 }, end: { x: end.x + 1, y: end.y + 1 } }
    });
  }
  return out;
}

/**
 * Whether a link's `activate` came from a click that should open it. xterm activates a link on the mouseup of ANY
 * button, so a right click on a link opened it (the viewer, the browser) under the link menu the same click asked for
 * — and the opened viewer then took the focus the menu would have returned to the terminal. The right button is the
 * menu's; the left (and the middle, which browsers use to open links) still open.
 */
export function opensOnClick(event: Pick<MouseEvent, 'button'> | undefined): boolean {
  return event?.button !== 2;
}

/** Registers the provider; a click (with its modifiers) goes to `onActivate`. Returns the disposer. */
export function registerPathLinks(
  terminal: Terminal,
  onActivate: (path: PathMatch, event: MouseEvent) => void,
  onHover?: (path: PathMatch | null) => void
): () => void {
  const provider: ILinkProvider = {
    provideLinks(bufferLineNumber, callback) {
      const found = pathsOnRow(terminal.buffer.active, bufferLineNumber - 1);
      if (found.length === 0) { callback(undefined); return; }
      const links: ILink[] = found.map((p) => ({
        range: p.range,
        text: p.path,
        decorations: { underline: true, pointerCursor: true },
        activate: (event) => {
          if (!opensOnClick(event)) return;
          const { range: _range, ...match } = p;
          onActivate(match, event);
        },
        // The path under the pointer, for a right click on it (xterm reports hover, not context menus).
        ...(onHover
          ? {
              hover: () => { const { range: _range, ...match } = p; onHover(match); },
              leave: () => onHover(null)
            }
          : {})
      }));
      callback(links);
    }
  };
  const registration = terminal.registerLinkProvider(provider);
  return () => registration.dispose();
}
