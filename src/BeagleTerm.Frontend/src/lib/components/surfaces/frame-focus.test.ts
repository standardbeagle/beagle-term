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
    const back = vi.spyOn(mine.el, 'focus');
    vi.advanceTimersByTime(LOOK_EVERY_MS);
    expect(back).toHaveBeenCalled();
    expect(other.tell).not.toHaveBeenCalledWith(true);
    delete (document as unknown as Record<string, unknown>).activeElement;
  });

  it('tells the page when the user goes, and lets it not come back by itself', () => {
    const { el, tell } = frame();
    focus.enter(el);
    terminal.focus();
    expect(tell).toHaveBeenLastCalledWith(false);
    el.focus();
    expect(document.activeElement).toBe(terminal);
  });

  it('lets keys through again in a window that comes back to the page the user was in', () => {
    const { el, tell } = frame();
    focus.enter(el);
    tell.mockClear();
    focus.arrived(el);
    expect(tell).toHaveBeenCalledExactlyOnceWith(true);
  });
});
