// @vitest-environment happy-dom
/** The steps of the model `frame-focus` (tests/Statewalk/models/checked/frame-focus.kdl), driven on the code. */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { FrameFocus, LET_GO_MS, LOOK_EVERY_MS, ON_THE_WAY_MS, PRESS_WORD_MS, TYPING_MS } from './frame-focus';

let focus: FrameFocus;
let terminal: HTMLTextAreaElement;
let ends: (() => void)[];

function frame(hovered = false) {
  const el = document.body.appendChild(document.createElement('iframe'));
  el.matches = () => hovered;
  const tell = vi.fn();
  const hand = vi.fn();
  const ask = vi.fn();
  const lost = vi.fn();
  ends.push(focus.guard(el, { tell, hand, ask, lost }));
  return { el, tell, hand, ask, lost };
}
const key = (name: string, taken = false) => {
  const e = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true });
  if (taken) terminal.addEventListener('keydown', (k) => k.preventDefault(), { once: true });
  terminal.dispatchEvent(e);
};

/** An event of the pointer's on what holds the frames, as a shut frame's come. */
const point = (type: string, clientX: number, pointerType = 'mouse', buttons = 0) => {
  const e = new MouseEvent(type, { clientX, clientY: 50, buttons, bubbles: true, cancelable: true });
  Object.defineProperties(e, { isTrusted: { value: true }, pointerType: { value: pointerType }, timeStamp: { value: performance.now() } });
  document.body.dispatchEvent(e);
};
/** A page at x 10 to 110 that took the focus and was shut. */
function shutPage() {
  const it = frame();
  it.el.getBoundingClientRect = () => ({ left: 10, right: 110, top: 10, bottom: 110 }) as DOMRect;
  it.el.focus();
  expect(it.el.inert).toBe(true);
  // The second look after giving the focus back: left waiting, it would forget a key the test presses next.
  vi.advanceTimersByTime(1);
  return it;
}

/** A shut page takes the focus: whether it went back at once. happy-dom gives a shut frame none; the browser does. */
function asksAgain(el: HTMLIFrameElement) {
  const put = vi.spyOn(HTMLElement.prototype, 'focus');
  Object.defineProperty(document, 'activeElement', { value: el, configurable: true });
  focus.look();
  delete (document as unknown as Record<string, unknown>).activeElement;
  const back = put.mock.contexts.includes(terminal);
  put.mockRestore();
  return back;
}

beforeEach(() => {
  vi.useFakeTimers();
  // happy-dom draws nothing: what lies at a point is the open page whose box has it.
  document.elementFromPoint = (x, y) => [...document.querySelectorAll('iframe')].find((el) => {
    const b = el.getBoundingClientRect();
    return !el.inert && x >= b.left && x < b.right && y >= b.top && y < b.bottom;
  }) ?? document.body;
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

describe('a key typed in the instant a page takes the focus', () => {
  let typed: string;
  beforeEach(() => {
    typed = '';
    ends.push(centerFocus.registerTypeSink(terminal, (data) => { typed += data; }));
  });
  const pressed = (name: string, held: Partial<KeyboardEventInit> = {}) => ({ key: name, shiftKey: false, ctrlKey: false, altKey: false, metaKey: false, ...held });
  /** A key in the terminal: whether the terminal got it itself. */
  const inWindow = (name: string, init: KeyboardEventInit = {}) =>
    terminal.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true, ...init }));
  const question = (page: { ask: ReturnType<typeof vi.fn> }) => page.ask.mock.lastCall![0] as number;

  it('goes to the terminal, before the keys pressed after it', () => {
    const page = frame();
    page.el.focus();
    expect(inWindow('b'), 'it could be there first').toBe(false);
    focus.dropped(page.el, pressed('a'));
    expect(inWindow('Enter')).toBe(false);
    expect(typed).toBe('');
    focus.letGo(page.el, question(page));
    expect(typed).toBe('ab\r');
    expect(inWindow('c'), 'nothing is waited for any more').toBe(true);
    expect(page.lost).not.toHaveBeenCalled();
    expect(typed).toBe('ab\r');
  });

  it('waits for the window to act when the page tells of it first', () => {
    const page = frame(true);
    page.el.focus();
    focus.dropped(page.el, pressed('a'));
    focus.dropped(page.el, pressed('Backspace'));
    expect(page.ask).not.toHaveBeenCalled();
    vi.advanceTimersByTime(PRESS_WORD_MS);
    focus.letGo(page.el, question(page));
    expect(typed).toBe('a\x7f');
  });

  it('stays in order when the page takes the focus again meanwhile', () => {
    const page = frame();
    page.el.focus();
    const first = question(page);
    focus.dropped(page.el, pressed('a'));
    inWindow('b');
    asksAgain(page.el);
    inWindow('d');
    focus.letGo(page.el, first);
    focus.dropped(page.el, pressed('c'));
    focus.letGo(page.el, question(page));
    expect(typed).toBe('abcd');
  });

  it.each([['ArrowUp', {}], ['c', { ctrlKey: true }], ['x', { altKey: true }], ['Enter', { shiftKey: true }], ['Dead', {}]])('is told as lost when it cannot be given back (%s %o)', (name, held) => {
    const page = frame();
    page.el.focus();
    focus.dropped(page.el, pressed(name, held));
    focus.letGo(page.el, question(page));
    expect(page.lost).toHaveBeenCalledTimes(1);
    expect(typed).toBe('');
  });

  it('is not typed elsewhere when it was meant for the page', () => {
    const page = frame();
    focus.enter(page.el);
    focus.dropped(page.el, pressed('a'));
    expect(page.lost).toHaveBeenCalledTimes(1);
    terminal.focus();
    focus.pressed(page.el);
    focus.dropped(page.el, pressed('b'));
    expect(page.lost, 'on the way in').toHaveBeenCalledTimes(2);
    expect(typed).toBe('');
  });

  it('holds no key that goes its own way, and lets it go after the ones held', () => {
    const page = frame();
    page.el.focus();
    inWindow('a');
    expect(inWindow('Shift'), 'the start of a capital').toBe(true);
    expect(typed).toBe('');
    expect(inWindow('c', { ctrlKey: true })).toBe(true);
    expect(typed).toBe('a');
    focus.dropped(page.el, pressed('z'));
    expect(page.lost, 'it would be out of order').toHaveBeenCalledTimes(1);
    focus.letGo(page.el, question(page));
    expect(typed).toBe('a');
  });

  it('waits for a busy page only so long', () => {
    const page = frame();
    page.el.focus();
    inWindow('a');
    vi.advanceTimersByTime(LET_GO_MS);
    expect(typed).toBe('a');
    focus.dropped(page.el, pressed('z'));
    expect(page.lost).toHaveBeenCalledTimes(1);
    focus.letGo(page.el, question(page));
    asksAgain(page.el);
    focus.dropped(page.el, pressed('b'));
    focus.letGo(page.el, question(page));
    expect(typed, 'the next time it answers').toBe('ab');
  });

  it('is typed where the user was when they press elsewhere before the page answers', () => {
    const page = frame();
    const next = document.body.appendChild(document.createElement('textarea'));
    page.el.focus();
    inWindow('a');
    next.focus();
    expect(typed).toBe('a');
    expect(next.value).toBe('');
  });

  it('is refused from a page that did not have the focus: it can only be the page\'s own doing', () => {
    const page = frame();
    focus.dropped(page.el, pressed('a'));
    page.el.focus();
    focus.letGo(page.el, question(page));
    focus.dropped(page.el, pressed('Enter'));
    expect(page.lost).toHaveBeenCalledTimes(2);
    expect(typed).toBe('');
  });

  it('does not go where the user went after it was pressed', () => {
    const page = frame();
    const next = document.body.appendChild(document.createElement('textarea'));
    vi.advanceTimersByTime(1000);
    next.focus();
    vi.advanceTimersByTime(100);
    page.el.focus();
    focus.dropped(page.el, pressed('a'), 200);
    focus.letGo(page.el, question(page));
    expect(page.lost).toHaveBeenCalledTimes(1);
    expect(next.value).toBe('');
  });

  it('stays in order when a busy page tells of two times at once', () => {
    const page = frame();
    page.el.focus();
    vi.advanceTimersByTime(100);
    inWindow('b');
    vi.advanceTimersByTime(100);
    asksAgain(page.el);
    vi.advanceTimersByTime(100);
    focus.dropped(page.el, pressed('a'), 310);
    focus.dropped(page.el, pressed('c'), 100);
    focus.letGo(page.el, question(page));
    expect(typed).toBe('abc');
  });

  it('keeps an Enter in its place in a field, while the page has the focus once more', () => {
    const page = frame();
    const field = document.body.appendChild(document.createElement('textarea'));
    const at: string[] = [];
    field.addEventListener('keydown', (e) => { if (e.key === 'Enter') at.push(field.value); });
    field.focus();
    page.el.focus();
    const first = question(page);
    for (const name of ['a', 'Enter', 'b']) field.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true }));
    focus.arrived(page.el);
    focus.letGo(page.el, first);
    expect(at).toEqual(['a']);
    expect(field.value).toBe('ab');
  });

  it('leaves the keys alone where nobody types', () => {
    const page = frame();
    const button = document.body.appendChild(document.createElement('button'));
    button.focus();
    page.el.focus();
    expect(document.activeElement).toBe(button);
    expect(button.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })), 'the button did not get its Enter').toBe(true);
    focus.dropped(page.el, pressed('a'));
    expect(page.lost).toHaveBeenCalledTimes(1);
  });

  it('is not kept from the terminal when the page goes away', () => {
    const page = frame();
    page.el.focus();
    focus.dropped(page.el, pressed('a'));
    inWindow('b');
    ends.shift(); // The sink stays.
    ends.pop()!();
    expect(typed).toBe('ab');
    expect(vi.getTimerCount() <= 1, 'a timer is left behind').toBe(true);
  });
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

  it('gives it back at once when a shut page asks again, though a finger rests on it', () => {
    const { el } = frame(true);
    el.focus();
    expect(document.activeElement, 'an open page: a press may be on its way').toBe(el);
    vi.advanceTimersByTime(PRESS_WORD_MS);
    expect(el.inert).toBe(true);
    expect(asksAgain(el), 'it waited for the word of a press').toBe(true);
  });

  it('does not take a Tab that moved nothing for the way into a shut page', () => {
    const { el, tell } = shutPage();
    tell.mockClear();
    key('Tab');
    expect(asksAgain(el)).toBe(true);
    expect(tell).not.toHaveBeenCalledWith(true);
  });

  it.each([['wheel', 0], ['pointermove', TYPING_MS]])('does not take a Tab from before the page was opened for the way in (%s)', (opener, after) => {
    const { el, tell } = shutPage();
    tell.mockClear();
    key('Tab');
    vi.advanceTimersByTime(after);
    point(opener, 50);
    expect(el.inert).toBe(false);
    HTMLElement.prototype.focus.call(el);
    expect(document.activeElement).toBe(terminal);
    expect(tell).not.toHaveBeenCalledWith(true);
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

  it('opens a shut page to a pointer that moves over it, and gives it no keyboard by that', () => {
    const { el, tell } = shutPage();
    point('pointermove', 200);
    expect(el.inert, 'beside it').toBe(true);
    point('pointermove', 50);
    expect(el.inert).toBe(false);
    expect(document.activeElement).toBe(terminal);
    expect(tell).not.toHaveBeenCalledWith(true);
    HTMLElement.prototype.focus.call(el);
    expect(document.activeElement, 'it took the focus again').toBe(terminal);
    expect(el.inert).toBe(true);
    key('a');
    point('pointermove', 50);
    expect(el.inert, 'the user is typing').toBe(true);
    vi.advanceTimersByTime(TYPING_MS);
    point('pointermove', 50);
    expect(el.inert).toBe(false);
  });

  it.each(['mouse', 'touch'])('hands a press on a shut page to the page, at the place it was made (%s)', (pointer) => {
    const { tell, hand } = shutPage();
    point('pointerdown', 50, pointer);
    expect(hand).not.toHaveBeenCalled();
    point('click', 50, pointer);
    expect(hand).toHaveBeenCalledExactlyOnceWith({ fromX: 40, fromY: 40, x: 40, y: 40, shiftKey: false, ctrlKey: false, altKey: false, metaKey: false });
    expect(tell, 'its keys come first').toHaveBeenLastCalledWith(true);
    expect(tell.mock.invocationCallOrder.at(-1)).toBeLessThan(hand.mock.invocationCallOrder[0]);
  });

  it('hands on a press that came to the window although the page had just been opened', () => {
    const { el, hand } = shutPage();
    point('pointermove', 50);
    expect(el.inert).toBe(false);
    point('pointerdown', 50);
    point('click', 50);
    expect(hand).toHaveBeenCalledTimes(1);
  });

  it('tells the page where a press began and where it ended, and stays shut meanwhile', () => {
    const { el, hand } = shutPage();
    point('pointerdown', 30);
    point('pointermove', 50, 'mouse', 1);
    expect(el.inert, 'it opened under the press').toBe(true);
    point('click', 50);
    expect(hand).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ fromX: 20, x: 40 }));
  });

  it('a press began where the page was then, though the page has moved since', () => {
    const { el, hand } = shutPage();
    point('pointerdown', 30);
    el.getBoundingClientRect = () => ({ left: 20, right: 120, top: 10, bottom: 110 }) as DOMRect;
    point('click', 30);
    expect(hand).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ fromX: 20, x: 10 }));
  });

  it('hands on nothing where the page is not to be seen', () => {
    const { el, hand } = shutPage();
    document.elementFromPoint = () => document.body;
    point('pointerdown', 50);
    point('click', 50);
    expect(hand).not.toHaveBeenCalled();
    expect(el.inert).toBe(true);
    expect(document.activeElement).toBe(terminal);
  });

  it('leaves the keyboard where it is when a drag from elsewhere ends over a shut page', () => {
    const { el, hand } = shutPage();
    point('pointerdown', 200);
    point('click', 50);
    expect(hand).not.toHaveBeenCalled();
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
