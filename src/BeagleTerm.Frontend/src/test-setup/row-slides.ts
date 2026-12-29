import { vi } from 'vitest';

/**
 * Which rows of a list slide, and how. happy-dom lays nothing out and animates nothing, so the rows matching `selector`
 * are stacked here by `height`, read at each measurement, and what they are asked to animate is kept under their `id`.
 * `restore` puts the elements' own methods back.
 */
export function watchSlides(selector: string, id: (row: HTMLElement) => string, height: (row: HTMLElement) => number) {
  const slid: Record<string, string> = {};
  const realAnimate = Element.prototype.animate;
  const boxes = vi.spyOn(Element.prototype, 'getBoundingClientRect').mockImplementation(function (this: Element) {
    let top = 0;
    for (const row of document.querySelectorAll<HTMLElement>(selector)) {
      if (row === this) return new DOMRect(0, top, 100, height(row));
      top += height(row);
    }
    return new DOMRect(0, 0, 100, 0);
  });
  Element.prototype.animate = function (this: HTMLElement, frames: unknown) {
    const drawn = JSON.stringify(frames);
    if (this.matches(selector) && drawn.includes('transform')) slid[id(this)] = drawn;
    return { cancel() {}, onfinish: null, currentTime: 0, playState: 'finished' } as unknown as Animation;
  } as typeof realAnimate;
  return {
    slid,
    /** Forgets what slid so far. */
    clear() {
      for (const key of Object.keys(slid)) delete slid[key];
    },
    restore() {
      Element.prototype.animate = realAnimate;
      boxes.mockRestore();
    }
  };
}
