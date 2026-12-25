// @vitest-environment happy-dom
/** The steps of the model `frame-focus` (tests/Statewalk/models/checked/frame-focus.kdl), driven on the code. */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FrameFocus, LOOK_EVERY_MS, ON_THE_WAY_MS, PRESS_WORD_MS } from './frame-focus';

let focus: FrameFocus;
let terminal: HTMLTextAreaElement;
let ends: (() => void)[];

function frame(hovered = false) {
  const el = document.body.appendChild(document.createElement('iframe'));
  el.matches = () => hovered;
  const tell = vi.fn();
  ends.push(focus.guard(el, tell));
  return { el, tell };
}
const key = (name: string, taken = false) => {
  const e = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true });
  if (taken) terminal.addEventListener('keydown', (k) => k.preventDefault(), { once: true });
  terminal.dispatchEvent(e);
};

/** An event of the pointer's on what holds the frames, as a shut frame's come. */
const point = (type: string, clientX: number, pointerType = 'mouse') => {
  const e = new MouseEvent(type, { clientX, clientY: 50, bubbles: true, cancelable: true });
  Object.defineProperties(e, { isTrusted: { value: true }, pointerType: { value: pointerType }, timeStamp: { value: performance.now() } });
  document.body.dispatchEvent(e);
};
/** A page at x 10 to 110 that took the focus and was shut. */
function shutPage() {
  const it = frame();
  it.el.getBoundingClientRect = () => ({ left: 10, right: 110, top: 10, bottom: 110 }) as DOMRect;
  it.el.focus();
  expect(it.el.inert).toBe(true);
  return it;
}

beforeEach(() => {
  vi.useFakeTimers();
  focus = new FrameFocus();
  ends = [];
  terminal = document.body.appendChild(document.createElement('textarea'));
  terminal.focus();
});
afterEach(() => {
  for (const end of ends) end();
  vi.useRealTimers();
  document.body.innerHTML = '';
});

describe('FrameFocus', () => {
  it('gives the focus back when the page took it, while the user types', () => {
    const { el, tell } = frame();
    key('a');
    el.focus();
    expect(document.activeElement).toBe(terminal);
    expect(tell).not.toHaveBeenCalledWith(true);
  });

  it.each(['Tab', 'F6'])('lets the user in by %s', (name) => {
    const { el, tell } = frame();
    key(name);
    el.focus();
    expect(document.activeElement).toBe(el);
    expect(tell).toHaveBeenLastCalledWith(true);
  });

  it('does not take a Tab the terminal used, an old one, or one that moved the focus elsewhere', () => {
    const { el } = frame();
    key('Tab', true);
    el.focus();
    expect(document.activeElement, 'used').toBe(terminal);
    key('Tab');
    vi.advanceTimersByTime(ON_THE_WAY_MS);
    el.focus();
    expect(document.activeElement, 'old').toBe(terminal);
    const next = document.body.appendChild(document.createElement('button'));
    key('Tab');
    next.focus();
    el.focus();
    expect(document.activeElement, 'spent').toBe(next);
  });

  it('lets a press in, whether the page tells of it before the focus or a little after', () => {
    const { el } = frame(true);
    focus.pressed(el);
    el.focus();
    expect(document.activeElement).toBe(el);
    terminal.focus();
    el.focus();
    vi.advanceTimersByTime(PRESS_WORD_MS / 2);
    focus.pressed(el);
    vi.advanceTimersByTime(PRESS_WORD_MS * 2);
    expect(document.activeElement).toBe(el);
  });

  it('gives it back when the pointer only rests on the page', () => {
    const { el } = frame(true);
    el.focus();
    vi.advanceTimersByTime(PRESS_WORD_MS);
    expect(document.activeElement).toBe(terminal);
  });

  it('puts a press right whose word came after the focus went back', () => {
    const { el, tell } = frame();
    el.focus();
    expect(document.activeElement).toBe(terminal);
    focus.pressed(el);
    expect(document.activeElement).toBe(el);
    expect(tell).toHaveBeenLastCalledWith(true);
  });

  it('leaves the user where they are when another page takes the focus, even unseen', () => {
    const mine = frame();
    const other = frame();
    focus.enter(mine.el);
    // The browser tells nobody of this one.
    Object.defineProperty(document, 'activeElement', { value: other.el, configurable: true });
    vi.advanceTimersByTime(LOOK_EVERY_MS);
    delete (document as unknown as Record<string, unknown>).activeElement;
    expect(document.activeElement).toBe(mine.el);
    expect(other.el.inert, 'the other is shut').toBe(true);
    expect(mine.el.inert).toBeFalsy();
    expect(other.tell).not.toHaveBeenCalledWith(true);
  });

  it('tells the page when the user goes, and lets it not come back by itself', () => {
    const { el, tell } = frame();
    focus.enter(el);
    terminal.focus();
    expect(tell).toHaveBeenLastCalledWith(false);
    // As the page does it, not by the app's own `el.focus()`, which gives the focus back after a dialog.
    HTMLElement.prototype.focus.call(el);
    expect(document.activeElement).toBe(terminal);
  });

  it('lets keys through again in a window that comes back to the page the user was in', () => {
    const { el, tell } = frame();
    focus.enter(el);
    tell.mockClear();
    focus.arrived(el);
    expect(tell).toHaveBeenCalledExactlyOnceWith(true);
  });

  it('shuts a page that says it has the focus while the window thinks it is in the terminal, and gives the terminal the keys', () => {
    const { el } = frame();
    const again = vi.fn();
    terminal.addEventListener('focus', again);
    focus.arrived(el);
    expect(el.inert).toBe(true);
    expect(document.activeElement).toBe(terminal);
    expect(again).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1);
    expect(again, 'once more, when the focus has stopped moving').toHaveBeenCalledTimes(2);
  });

  it('opens a shut page for the user: by the button, and by a press where it is', () => {
    const { el } = frame();
    el.focus();
    expect(el.inert).toBe(true);
    focus.enter(el);
    expect(el.inert).toBe(false);
    expect(document.activeElement).toBe(el);
    vi.advanceTimersByTime(ON_THE_WAY_MS);
    terminal.focus();
    focus.arrived(el);
    expect(el.inert).toBe(true);
    el.getBoundingClientRect = () => ({ left: 10, right: 110, top: 10, bottom: 110 }) as DOMRect;
    const press = (clientX: number) => { point('pointerdown', clientX); point('click', clientX); };
    const pane = vi.fn();
    document.body.addEventListener('click', pane, { once: true });
    press(200);
    expect(document.activeElement, 'a press beside it').toBe(terminal);
    expect(pane).toHaveBeenCalledTimes(1);
    document.body.addEventListener('click', pane);
    press(50);
    document.body.removeEventListener('click', pane);
    expect(pane, 'the pane around the page, which takes the focus to its command line').toHaveBeenCalledTimes(1);
    expect(el.inert).toBe(false);
    expect(document.activeElement).toBe(el);
  });

  it('leaves the keyboard where it is when a drag from elsewhere ends over a shut page', () => {
    const { el } = shutPage();
    point('pointerdown', 200);
    point('click', 50);
    expect(el.inert).toBe(true);
    expect(document.activeElement).toBe(terminal);
  });

  it('opens a shut page to a wheel and to a finger, and the user is not in it by that', () => {
    const { el } = shutPage();
    point('wheel', 50);
    expect(el.inert, 'the wheel').toBe(false);
    HTMLElement.prototype.focus.call(el);
    expect(el.inert, 'taken again').toBe(true);
    point('pointerdown', 50, 'touch');
    expect(el.inert, 'the finger').toBe(false);
    expect(document.activeElement).toBe(terminal);
    point('click', 50, 'touch');
    expect(document.activeElement, 'a tap goes in').toBe(el);
  });

  it('does not take the late word of a press the user made before they pressed elsewhere', () => {
    const { el } = frame();
    vi.advanceTimersByTime(2000);
    point('pointerdown', 200);
    vi.advanceTimersByTime(100);
    focus.pressed(el, 1500);
    el.focus();
    expect(document.activeElement).toBe(terminal);
    focus.pressed(el, 50);
    expect(document.activeElement, 'one made since').toBe(el);
  });

  it('gives the focus back when a frame inside the page takes it again after a press on nothing in particular', () => {
    const { el, tell } = frame();
    focus.enter(el);
    document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    el.blur();
    vi.advanceTimersByTime(1);
    expect(tell).toHaveBeenLastCalledWith(false);
    // The page's document hears nothing of it: only the window's own look finds it.
    HTMLElement.prototype.focus.call(el);
    vi.advanceTimersByTime(LOOK_EVERY_MS);
    expect(document.activeElement).toBe(document.body);
    expect(el.inert).toBe(true);
  });

  it('does not let the page back in after a press on nothing in particular', () => {
    const { el, tell } = frame();
    focus.enter(el);
    document.body.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    focus.arrived(el);
    expect(tell).toHaveBeenLastCalledWith(false);
    expect(document.activeElement).toBe(document.body);
  });

  it('puts the user back into the page they were in when the app gives the focus back, and into no other', () => {
    const mine = frame();
    const other = frame();
    focus.enter(mine.el);
    const dialog = document.body.appendChild(document.createElement('button'));
    dialog.focus();
    vi.advanceTimersByTime(ON_THE_WAY_MS);
    mine.el.focus();
    expect(focus.holds(mine.el)).toBe(true);
    dialog.focus();
    other.el.focus();
    expect(focus.holds(other.el)).toBe(false);
    expect(document.activeElement).toBe(dialog);
  });
});
