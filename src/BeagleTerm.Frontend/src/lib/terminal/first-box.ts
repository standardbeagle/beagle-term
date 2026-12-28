/** The smallest box a terminal is sized in: smaller is a strip or a pane still being laid out. */
export const MIN_BOX = { width: 100, height: 30 } as const;

export function hasTerminalBox(el: Element): boolean {
  const { width, height } = el.getBoundingClientRect();
  return width >= MIN_BOX.width && height >= MIN_BOX.height;
}

/**
 * Calls `boxed` once, as soon as `el` has a box a terminal can be sized in. A docked terminal, or one on a desktop
 * nobody looks at, may never get one, and asking on a timer cost 20 forced layouts a second for each of them.
 *
 * The browser reports after layout and before paint, so the terminal has its size in the first frame it is seen in.
 * Nothing is missed (docs/states/terminal-first-box.md): observing reports a box that is there already, the element is
 * followed when it moves to another place in the page, and a page that draws nothing gets the report with its next frame.
 * Returns a stop.
 */
export function onFirstBox(el: Element, boxed: () => void): () => void {
  const observer = new ResizeObserver(() => {
    if (!hasTerminalBox(el)) return;
    observer.disconnect();
    boxed();
  });
  observer.observe(el);
  return () => observer.disconnect();
}
