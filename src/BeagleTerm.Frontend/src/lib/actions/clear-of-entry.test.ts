// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { clearOfEntry } from './clear-of-entry';

/** happy-dom lays nothing out: each element's place is what the test says. */
function box(el: HTMLElement, left: number, top: number, width: number, height: number) {
  el.getBoundingClientRect = () => ({ left, top, width, height, right: left + width, bottom: top + height, x: left, y: top, toJSON: () => '' });
}

let observed: Set<Element>;
/** Reports how much of the entry is still where it was: what the browser does when it moves. */
let stillThere: (ratio: number) => void;
let watchedPlaces: Set<Element>;
let action: ReturnType<typeof clearOfEntry> | null = null;

beforeEach(() => {
  observed = new Set();
  watchedPlaces = new Set();
  vi.stubGlobal('ResizeObserver', class {
    observe(el: Element) { observed.add(el); }
    unobserve(el: Element) { observed.delete(el); }
    disconnect() { observed.clear(); }
  });
  vi.stubGlobal('IntersectionObserver', class {
    private el: Element | null = null;
    constructor(private callback: (entries: { intersectionRatio: number }[]) => void) {}
    observe(el: Element) {
      this.el = el;
      watchedPlaces.add(el);
      stillThere = (intersectionRatio) => this.callback([{ intersectionRatio }]);
      stillThere(1);
    }
    disconnect() { if (this.el) watchedPlaces.delete(this.el); }
  });
  vi.stubGlobal('innerHeight', 800);
  document.body.innerHTML = `
    <main><div class="input-area"></div></main>
    <div class="toast-container"></div>`;
  box(stack(), 900, 0, 380, 0);
  Object.defineProperty(stack(), 'scrollHeight', { value: 120, configurable: true });
});

afterEach(() => {
  action?.destroy();
  action = null;
  vi.unstubAllGlobals();
  document.body.innerHTML = '';
});

const stack = () => document.querySelector<HTMLElement>('.toast-container')!;
const entry = () => document.querySelector<HTMLElement>('.input-area')!;
const bottom = () => stack().style.getPropertyValue('--toast-bottom');

describe('clearOfEntry', () => {
  it('follows an entry that moves without changing its size', () => {
    // On the left half, out of the stack's column.
    box(entry(), 0, 700, 640, 60);
    action = clearOfEntry(stack());
    expect(bottom()).toBe('36px');
    // Swapped with the pane on the right: no size changed anywhere.
    box(entry(), 640, 700, 640, 60);
    stillThere(0);
    expect(bottom()).toBe('108px');
    // And it watches the new place from here on.
    box(entry(), 640, 500, 640, 60);
    stillThere(0.4);
    expect(bottom()).toBe('36px');
  });

  it('makes room for a menu that opens, and takes the place back when it closes', () => {
    box(entry(), 0, 60, 1280, 40);
    action = clearOfEntry(stack(), false);
    const menu = document.createElement('div');
    menu.className = 'leader-menu';
    box(menu, 260, 400, 760, 328);
    document.body.append(menu);
    action.update();
    expect(bottom()).toBe('408px');
    menu.remove();
    action.update();
    expect(bottom()).toBe('36px');
  });

  it('lets go of everything when the last notification goes', () => {
    box(entry(), 0, 700, 1280, 60);
    clearOfEntry(stack()).destroy();
    expect(observed.size + watchedPlaces.size).toBe(0);
  });
});
