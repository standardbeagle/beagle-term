// @vitest-environment happy-dom
import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import type { ObjectData } from '$lib/types';
import { FilePopovers, PEEK_DELAY_MS, PEEK_HIDE_MS } from './file-popovers.svelte';
import { toFileEntry } from './file-entry';

function entry(name: string) {
  return toFileEntry({ id: name, typeName: 'x', displayName: name, kind: 'fileInfo', properties: { Name: name } } as ObjectData, Date.now());
}

function el(): HTMLElement {
  const b = document.createElement('button');
  document.body.appendChild(b);
  return b;
}

function pointer(type: string): PointerEvent {
  return { pointerType: type } as PointerEvent;
}

describe('FilePopovers', () => {
  let pop: FilePopovers;

  beforeEach(() => {
    vi.useFakeTimers();
    pop = new FilePopovers();
  });

  afterEach(() => {
    pop.destroy();
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  it('a mouse resting on an entry peeks after the delay, and leaving hides it', () => {
    const a = el();
    pop.hoverStart(pointer('mouse'), entry('a'), a);
    vi.advanceTimersByTime(PEEK_DELAY_MS - 1);
    expect(pop.peek).toBeNull();
    vi.advanceTimersByTime(1);
    expect(pop.peek?.entry.name).toBe('a');
    expect(pop.peek?.pinned).toBe(false);

    pop.hoverEnd();
    vi.advanceTimersByTime(PEEK_HIDE_MS);
    expect(pop.peek).toBeNull();
  });

  it('moving onto the card keeps it', () => {
    pop.hoverStart(pointer('mouse'), entry('a'), el());
    vi.advanceTimersByTime(PEEK_DELAY_MS);
    pop.hoverEnd();
    pop.holdPeek();
    vi.advanceTimersByTime(PEEK_HIDE_MS * 2);
    expect(pop.peek?.entry.name).toBe('a');
  });

  it('a touch never peeks — there is no hover to rest with', () => {
    pop.hoverStart(pointer('touch'), entry('a'), el());
    vi.advanceTimersByTime(PEEK_DELAY_MS * 2);
    expect(pop.peek).toBeNull();
  });

  it('leaving before the delay cancels the peek', () => {
    pop.hoverStart(pointer('mouse'), entry('a'), el());
    vi.advanceTimersByTime(PEEK_DELAY_MS / 2);
    pop.hoverEnd();
    vi.advanceTimersByTime(PEEK_DELAY_MS);
    expect(pop.peek).toBeNull();
  });

  it('Shift+F10 and the Menu key open the menu; other keys do not', () => {
    const a = el();
    const press = (init: KeyboardEventInit) => pop.onMenuKey(new KeyboardEvent('keydown', init), entry('a'), a);
    expect(press({ key: 'F10' })).toBe(false);
    expect(pop.menu).toBeNull();
    expect(press({ key: 'F10', shiftKey: true })).toBe(true);
    expect(pop.menu?.entry.name).toBe('a');
    pop.closeMenu(false);
    expect(press({ key: 'ContextMenu' })).toBe(true);
    expect(pop.menu).not.toBeNull();
  });

  it('`.` and Ctrl+. open the menu too (the keymap\'s tree:menu), and the menu names its opener', () => {
    const a = el();
    const press = (init: KeyboardEventInit) => pop.onMenuKey(new KeyboardEvent('keydown', init), entry('a'), a);
    expect(press({ key: '.' })).toBe(true);
    expect(pop.opener).toBe(a);
    pop.closeMenu(false);
    expect(pop.opener).toBeNull();
    expect(press({ key: '.', ctrlKey: true })).toBe(true);
    pop.closeMenu(false);
    expect(press({ key: ',' })).toBe(false);
    expect(press({ key: '.', altKey: true })).toBe(false);
  });

  it('a menu opened after a touch is a sheet; after a mouse it is a menu', () => {
    pop.notePointer(pointer('touch'));
    pop.openMenu(entry('a'), el());
    expect(pop.menu?.sheet).toBe(true);
    pop.closeMenu(false);
    pop.notePointer(pointer('mouse'));
    pop.openMenu(entry('a'), el());
    expect(pop.menu?.sheet).toBe(false);
  });

  it('opening the menu drops a peek, and a pending peek does not appear over it', () => {
    const a = el();
    pop.hoverStart(pointer('mouse'), entry('a'), a);
    vi.advanceTimersByTime(PEEK_DELAY_MS);
    expect(pop.peek).not.toBeNull();
    pop.openMenu(entry('a'), a);
    expect(pop.peek).toBeNull();
    pop.hoverStart(pointer('mouse'), entry('b'), el());
    vi.advanceTimersByTime(PEEK_DELAY_MS);
    expect(pop.peek).toBeNull();
  });

  it('Details pins the card in place of the menu; dismiss closes the topmost', () => {
    const a = el();
    pop.openMenu(entry('a'), a, a);
    pop.pinPeek(entry('a'));
    expect(pop.menu).toBeNull();
    expect(pop.peek?.pinned).toBe(true);
    // A pinned card survives hover-out and scrolling.
    pop.hoverEnd();
    pop.onScroll();
    vi.advanceTimersByTime(PEEK_HIDE_MS * 2);
    expect(pop.peek?.pinned).toBe(true);
    expect(pop.dismiss()).toBe(true);
    expect(pop.peek).toBeNull();
    expect(pop.dismiss()).toBe(false);
  });

  it('a right-click from the keyboard (0,0) anchors to the element', () => {
    const a = el();
    const ev = new MouseEvent('contextmenu', { clientX: 0, clientY: 0, cancelable: true });
    pop.onContextMenu(ev, entry('a'), a);
    expect(ev.defaultPrevented).toBe(true);
    expect(pop.menu?.entry.name).toBe('a');
  });

  it('destroy cancels pending timers', () => {
    pop.hoverStart(pointer('mouse'), entry('a'), el());
    pop.destroy();
    vi.advanceTimersByTime(PEEK_DELAY_MS * 2);
    expect(pop.peek).toBeNull();
  });
});
