/**
 * The room a page is drawn in. A page is as high as its content and never scrolls inside its frame: what scrolls is the one box
 * around it (the panel, a pane, the whole window), and everything about where the reader is in the page is about that box.
 */

/** Context: told how wide a page would like to be (a wide table or picture), for a holder that sizes itself. */
export const PAGE_WANTS = Symbol('page-wants');

/** The box that scrolls what is in `el`; null when nothing does. */
export function scrollerOf(el: Element): HTMLElement | null {
  for (let p = el.parentElement; p; p = p.parentElement) {
    const o = getComputedStyle(p).overflowY;
    if (o === 'auto' || o === 'scroll') return p;
  }
  return null;
}

/** How far the top of `el` is below the top of what `scroller` holds. */
export function offsetIn(scroller: HTMLElement, el: Element): number {
  return el.getBoundingClientRect().top - scroller.getBoundingClientRect().top - scroller.clientTop + scroller.scrollTop;
}

/** The scroll position that brings a part of a page into view; the one there is when it is in view already. */
export function scrollToShow(now: number, room: number, top: number, height: number, start: boolean): number {
  if (start) return Math.max(0, top);
  if (top >= now && top + height <= now + room) return now;
  return Math.max(0, height >= room ? top : top - (room - height) / 2);
}

/** `vh` in a page's own styles means the window it is read in, not its frame, which is as high as the page itself. */
export function ownViewportUnits(html: string): string {
  const units = (css: string) => css.replace(/(^|[^\w.#-])(-?(?:\d+(?:\.\d*)?|\.\d+))[sld]?vh\b/gi, '$1calc(var(--page-vh, 1vh) * $2)');
  // A condition (`@media (min-height: 50vh)`) takes no variable.
  const sheet = (css: string) => css.split(/(@(?:media|container|supports)[^{@]*\{)/i).map((part, i) => (i % 2 ? part : units(part))).join('');
  // By hand, one way through: this runs in the window, on whatever a program sent.
  const opens = /<style\b/gi;
  const closes = /<\/style/gi;
  let out = '';
  let done = 0;
  for (let m = opens.exec(html); m; m = opens.exec(html)) {
    const from = html.indexOf('>', m.index) + 1;
    closes.lastIndex = from;
    const end = from ? closes.exec(html) : null;
    if (!end) break;
    out += html.slice(done, from) + sheet(html.slice(from, end.index));
    done = opens.lastIndex = end.index;
  }
  return (out + html.slice(done))
    .replace(/(<[a-z][^<>]*?\sstyle\s*=\s*)("[^"]*"|'[^']*')/gi, (_, before: string, value: string) => before + units(value));
}
