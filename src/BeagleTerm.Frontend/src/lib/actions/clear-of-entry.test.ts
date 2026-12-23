// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { clearOfEntry } from './clear-of-entry';

/** happy-dom lays nothing out: each element's place is what the test says. */
function box(el: HTMLElement, left: number, top: number, width: number, height: number) {
  el.getBoundingClientRect = () => ({ left, top, width, height, right: left + width, bottom: top + height, x: left, y: top, toJSON: () => '' });
}

let observed: Set<Element>;
let resized: () => void;
let action: ReturnType<typeof clearOfEntry> | null = null;

beforeEach(() => {
  observed = new Set();
  vi.stubGlobal('ResizeObserver', class {
    constructor(callback: () => void) { resized = callback; }
    observe(el: Element) { observed.add(el); }
    unobserve(el: Element) { observed.delete(el); }
    disconnect() { observed.clear(); }
  });
  vi.stubGlobal('innerHeight', 800);
  document.body.innerHTML = `
    <main><div class="desktop-content"><div class="terminal"><div class="pane-col"><div class="input-area"></div></div></div></div></main>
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
  it('follows an entry that a dragged divider only moves', () => {
    box(entry(), 0, 300, 1280, 60);
    action = clearOfEntry(stack());
    expect(bottom()).toBe('36px');
    // The terminal and the entry keep their size; only the pane between them changes, so that one is watched.
    expect(observed.has(document.querySelector('.pane-col')!)).toBe(true);
    box(entry(), 0, 700, 1280, 60);
    resized();
    expect(bottom()).toBe('108px');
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
    expect(observed.has(menu), 'a closed menu is still watched').toBe(false);
  });

  it('lets go of everything when the last notification goes', () => {
    box(entry(), 0, 700, 1280, 60);
    clearOfEntry(stack()).destroy();
    expect(observed.size).toBe(0);
  });
});
