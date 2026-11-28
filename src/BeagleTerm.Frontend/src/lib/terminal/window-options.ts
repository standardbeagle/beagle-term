/**
 * The XTWINOPS (`CSI Ps t`) a program may use in a BeagleTerm terminal: size REPORTS only.
 *
 * Sixel and other image tools (img2sixel, chafa, yazi's previews, timg, notcurses) ask for the
 * text area in pixels (`CSI 14 t` → `CSI 4 ; h ; w t`) and the cell size (`CSI 16 t` →
 * `CSI 6 ; h ; w t`) to scale a picture to the cells it will cover; with no answer they guess, and a
 * picture comes out the wrong size or not at all. `CSI 18 t` (`CSI 8 ; rows ; cols t`) is the grid
 * the program already has from TIOCGWINSZ, answered in-band.
 *
 * Why only these:
 *  - A report reveals the terminal's own geometry and nothing else — no content, no title, nothing
 *    the user typed. The program already knows rows and columns; the pixel sizes add the font's
 *    metrics, which is the information the image tools need.
 *  - Every option that ACTS (move, resize, raise, lower, iconify, maximize, fullscreen, refresh,
 *    `setWinLines`) would let any program — or a file being `cat`-ed, or a remote host — move or
 *    resize the user's desktop window. Off.
 *  - Title reports (`getWinTitle`, `getIconTitle`) are the classic echo-back injection: a program
 *    sets the title to a command and asks for it back, and the "reply" lands on the shell's input
 *    line. Off. The title stack (`pushTitle`/`popTitle`) is left at xterm's default, off.
 *  - `getScreenSizePixels` / `getScreenSizeChars` (15, 19) are reports too, but xterm.js 6 does
 *    not implement them (it drops the sequence), so enabling them would only claim support it does
 *    not have — and the monitor's size is a fingerprint the image tools do not need.
 *
 * Pure data, so the test can pin it without importing the emulator.
 */
export const REPORT_ONLY_WINDOW_OPTIONS = Object.freeze({
  getWinSizePixels: true,
  getCellSizePixels: true,
  getWinSizeChars: true
} as const);
