/**
 * The window's terminal cell size in CSS pixels, as xterm.js measures it
 * (`_renderService.dimensions.css.cell`, see `measureCellDimensions` in pty-setup.ts).
 *
 * @xterm/addon-image sizes an inline image (sixel, iTerm2 OSC 1337 File) by dividing its pixel
 * size by exactly this number, and so does the daemon's own screen — which is what keeps text
 * written after an image on the same rows when a reattach repaints from the daemon. The value is
 * sent unrounded for that reason. It also becomes the PTY's pixel size on Unix (`TIOCGWINSZ`),
 * which is how programs like chafa or img2sixel size a picture.
 *
 * One value per window: the terminal font is global (typography store), so every terminal shares
 * it. A terminal notes it whenever it measures a real renderer size; the process store adds it to
 * every `process:spawn` / `process:attach` / `process:resize`. Until something is noted nothing
 * is added, and the daemon behaves as it did before (an image moves nothing there).
 *
 * The daemon owns the decision of what a valid size is; the bounds here only keep a
 * not-yet-laid-out renderer's zeros and NaNs off the wire.
 */

let cellWidth = 0;
let cellHeight = 0;

/** Same bounds the daemon accepts (TerminalImages.IsValidCellSize): finite, 1..512 px. */
function plausible(n: number): boolean {
  return Number.isFinite(n) && n >= 1 && n <= 512;
}

/** Records a measured cell size. Ignores zeros (unmeasured) and anything implausible. */
export function noteCellSize(width: number, height: number): void {
  if (!plausible(width) || !plausible(height)) return;
  cellWidth = width;
  cellHeight = height;
}

/** True once a size was noted: from then on every request carries it. */
export function cellSizeKnown(): boolean {
  return cellWidth > 0 && cellHeight > 0;
}

/** `{ cellWidth, cellHeight }` to spread into a request, or `{}` while nothing is known. */
export function cellPixelFields(): { cellWidth?: number; cellHeight?: number } {
  return cellSizeKnown() ? { cellWidth, cellHeight } : {};
}

/** For tests: forget the noted size. */
export function resetCellSizeForTests(): void {
  cellWidth = 0;
  cellHeight = 0;
}
