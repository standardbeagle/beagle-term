/**
 * Draws a repaint at the size it was made for.
 *
 * A repaint holds the session server's whole screen, and ends by placing the cursor on a row of that screen. The terminal here can
 * have another size by the time it comes: a pane that opens is still moving when its terminal attaches. With more rows, lines
 * that are scrolled off in the session server are on the screen here, so the cursor landed that many rows too high and the
 * next output was written over the lines below it, for good.
 *
 * The repaint says its size right after its reset (`OSC 7748 ; COLS ; ROWS`, PtyOutputPump.RepaintSize). The terminal takes that
 * size there, and its own again once the repaint is parsed: the change a terminal goes through whenever its pane changes, which
 * moves the lines and the cursor together. Both happen within the parse of that one write, so nothing is drawn in between, and
 * a size the pane gets while the repaint waits to be parsed is the one that is kept.
 *
 * Only a repaint may do so: a program that prints the sequence changes nothing.
 */
const REPAINT_SIZE = 7748;

/** As for a pane's own size (inline-pty/sizing.svelte.ts, handleResize). */
const MOST_CELLS = 1000;

/** The part of xterm's Terminal this needs. */
export interface RepaintTerminal {
  cols: number;
  rows: number;
  resize(cols: number, rows: number): void;
  write(data: Uint8Array | string, callback?: () => void): void;
  parser: { registerOscHandler(ident: number, handler: (data: string) => boolean): { dispose(): void } };
}

/** How to write a repaint to `terminal`; `parsed` is called once it is on the screen. */
export function writesRepaintsAtTheirSize(terminal: RepaintTerminal): (repaint: Uint8Array, parsed: () => void) => void {
  let repainting = false;
  let own: { cols: number; rows: number } | undefined;
  let drawn: { cols: number; rows: number } | undefined;
  terminal.parser.registerOscHandler(REPAINT_SIZE, (data) => {
    const size = /^(\d{1,4});(\d{1,4})$/.exec(data);
    if (!repainting || own || !size) return true;
    const [cols, rows] = [Number(size[1]), Number(size[2])];
    if (cols < 2 || rows < 1 || cols > MOST_CELLS || rows > MOST_CELLS) return true;
    if (cols === terminal.cols && rows === terminal.rows) return true;
    own = { cols: terminal.cols, rows: terminal.rows };
    drawn = { cols, rows };
    terminal.resize(cols, rows);
    return true;
  });
  return (repaint, parsed) => {
    // Through the write queue: what is still waiting there is not part of the repaint.
    terminal.write('', () => { repainting = true; });
    terminal.write(repaint, () => {
      repainting = false;
      // Another size by now: an image held the parser up, and the pane changed meanwhile.
      if (own && terminal.cols === drawn?.cols && terminal.rows === drawn.rows) terminal.resize(own.cols, own.rows);
      own = drawn = undefined;
      parsed();
    });
  };
}
