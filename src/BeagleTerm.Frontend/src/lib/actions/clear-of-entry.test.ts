// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { tick } from 'svelte';
import { clearOfEntry, keepClear } from './clear-of-entry';

/** happy-dom lays nothing out: each element's place is what the test says. */
function box(el: HTMLElement, left: number, top: number, width: number, height: number) {
  el.getBoundingClientRect = () => ({ left, top, width, height, right: left + width, bottom: top + height, x: left, y: top, toJSON: () => '' });
}

let observed: Set<Element>;
/** Reports a new size of `el`, if anything watches it. */
let resized: (el: Element) => void;
/** Reports how much of the entry is still where it was: what the browser does when it moves. */
let stillThere: (ratio: number) => void;
let watchedPlaces: Set<Element>;
let action: ReturnType<typeof clearOfEntry> | null = null;

beforeEach(() => {
  observed = new Set();
  watchedPlaces = new Set();
  vi.stubGlobal('ResizeObserver', class {
    constructor(callback: () => void) { resized = (el) => { if (observed.has(el)) callback(); }; }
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

  it('follows an entry that moved on before the browser first looked at its new place', () => {
    box(entry(), 0, 700, 1280, 60);
    action = clearOfEntry(stack());
    box(entry(), 0, 688, 1280, 60);
    // The observer's first report: the whole entry is on screen, 12px above where it was measured.
    stillThere(1);
    expect(bottom()).toBe('120px');
  });

  it('makes room for a menu that opens, and takes the place back when it closes', async () => {
    box(entry(), 0, 60, 1280, 40);
    action = clearOfEntry(stack(), false);
    const menu = document.createElement('div');
    menu.className = 'leader-menu';
    box(menu, 260, 400, 760, 328);
    // As in the window: the notifications are told first, and the menu is drawn or removed after that.
    action.update();
    document.body.append(menu);
    await tick();
    expect(bottom()).toBe('408px');
    action.update();
    menu.remove();
    await tick();
    expect(bottom()).toBe('36px');
  });

  it('makes room for a menu that grows while it is open', () => {
    box(entry(), 0, 60, 1280, 40);
    const menu = document.createElement('div');
    menu.className = 'leader-menu';
    box(menu, 260, 700, 760, 28);
    document.body.append(menu);
    action = clearOfEntry(stack(), true);
    expect(bottom()).toBe('108px');
    // Back from a group: the whole menu is drawn where the group's few keys were.
    box(menu, 260, 400, 760, 328);
    resized(menu);
    expect(bottom()).toBe('408px');
  });

  it("keeps clear of an agent's question, which opens under the chat's entry", () => {
    document.querySelector('main')!.innerHTML = '<div class="ai-chat"><div class="messages"></div><div class="input-area"></div></div>';
    const chat = document.querySelector<HTMLElement>('.ai-chat')!;
    const transcript = document.querySelector<HTMLElement>('.messages')!;
    box(chat, 640, 40, 640, 736);
    box(transcript, 640, 40, 640, 676);
    box(entry(), 640, 716, 640, 60);
    action = clearOfEntry(stack());
    expect(bottom()).toBe('92px');
    // The question is 200px high: under the entry there would be room for the notification, on top of its buttons.
    box(transcript, 640, 40, 640, 476);
    box(entry(), 640, 516, 640, 60);
    resized(transcript);
    expect(bottom()).toBe('292px');
  });

  it("keeps clear of a question's card, which changes the size of nothing around it", () => {
    box(entry(), 0, 716, 1280, 60);
    action = clearOfEntry(stack());
    expect(bottom()).toBe('92px');
    const card = document.createElement('form');
    box(card, 648, 500, 624, 268);
    document.querySelector('main')!.append(card);
    const question = keepClear(card);
    expect(bottom()).toBe('308px');
    // A longer question makes the card taller.
    box(card, 648, 460, 624, 308);
    resized(card);
    expect(bottom()).toBe('348px');
    question.destroy();
    expect(bottom()).toBe('92px');
    expect(observed.has(card) || watchedPlaces.has(card)).toBe(false);
  });

  it('counts the text a card scrolls inside itself, so the card takes the room it wants once there is some', () => {
    stack().innerHTML = '<div data-scroll-body></div>';
    const body = stack().firstElementChild!;
    // 200px high, with 300px of its text scrolled away.
    Object.defineProperty(stack(), 'offsetHeight', { value: 200, configurable: true });
    Object.defineProperty(body, 'clientHeight', { value: 100, configurable: true });
    Object.defineProperty(body, 'scrollHeight', { value: 400, configurable: true });
    // 254px are free under the entry and 402px above it: enough for the 200 it has, not for the 500 it wants.
    box(entry(), 0, 458, 1280, 44);
    action = clearOfEntry(stack());
    expect(bottom()).toBe('350px');
    expect(stack().style.getPropertyValue('--toast-max-height')).toBe('402px');
  });

  it('lets go of everything when the last notification goes', async () => {
    box(entry(), 0, 700, 1280, 60);
    const last = clearOfEntry(stack());
    last.update();
    last.destroy();
    await tick();
    expect(observed.size + watchedPlaces.size).toBe(0);
  });
});
