// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';
import { RAIL_KEYS_ATTR, isTextEntry, recoverFocus, routeRailKey } from './rail-keys';

function railDom() {
  const tree = document.createElement('div');
  tree.setAttribute(RAIL_KEYS_ATTR, '');
  const row = document.createElement('div');
  const input = document.createElement('input');
  row.appendChild(input);
  tree.appendChild(row);
  const outside = document.createElement('textarea');
  document.body.append(tree, outside);
  return { row, input, outside };
}

describe('routeRailKey (spec §5.1)', () => {
  it('rule 1: a key the rail map knows is the rail\'s while a row has focus', () => {
    const { row } = railDom();
    expect(routeRailKey(row, {}, 'rail:close', 'desktop:close')).toBe('rail');
    expect(routeRailKey(row, {}, 'rail:consume', 'desktop:prev')).toBe('rail');
  });

  it('keys the rail does not bind stay global on a row (Ctrl+Tab, Ctrl+1..9, Ctrl+T, Ctrl+B)', () => {
    const { row } = railDom();
    expect(routeRailKey(row, {}, null, 'desktop:cycle-next')).toBe('global');
  });

  it('rule 2: in the rename field Ctrl+W does nothing, Ctrl+arrows and editing keys stay native', () => {
    const { input } = railDom();
    expect(routeRailKey(input, {}, 'rail:close', 'desktop:close')).toBe('swallow');
    expect(routeRailKey(input, {}, 'rail:consume', 'desktop:prev')).toBe('native');
    expect(routeRailKey(input, {}, 'rail:consume', 'desktop:next')).toBe('native');
    // Ctrl+Z, Delete and "/" are unbound globally: nothing routes them anywhere but the field.
    expect(routeRailKey(input, {}, 'rail:undo', null)).toBe('global');
    expect(routeRailKey(input, {}, 'rail:close', null)).toBe('global');
  });

  it('during IME composition the rail map is not consulted', () => {
    const { row } = railDom();
    expect(routeRailKey(row, { isComposing: true }, 'rail:open', null)).toBe('global');
  });

  it('outside the rail everything is global, a text field included', () => {
    const { outside } = railDom();
    expect(routeRailKey(outside, {}, 'rail:close', 'desktop:close')).toBe('global');
    expect(routeRailKey(null, {}, 'rail:close', 'desktop:close')).toBe('global');
  });
});

describe('isTextEntry', () => {
  it('knows inputs, textareas and contenteditable', () => {
    const div = document.createElement('div');
    expect(isTextEntry(div)).toBe(false);
    expect(isTextEntry(document.createElement('input'))).toBe(true);
    expect(isTextEntry(document.createElement('textarea'))).toBe(true);
    expect(isTextEntry({ tagName: 'DIV', isContentEditable: true } as unknown as Element)).toBe(true);
    expect(isTextEntry(null)).toBe(false);
  });
});

describe('recoverFocus', () => {
  const isTop = (k: string) => k.startsWith('desktop:');
  const prev = ['desktop:a', 'n1', 'n2', 'desktop:b', 'n3', 'desktop:c'];

  it('a closed desktop hands focus to the next desktop, else the previous', () => {
    expect(recoverFocus(prev, ['desktop:a', 'n1', 'n2', 'desktop:c'], 'desktop:b', isTop)).toBe('desktop:c');
    expect(recoverFocus(prev, ['desktop:a', 'n1', 'n2', 'desktop:b', 'n3'], 'desktop:c', isTop)).toBe('desktop:b');
  });

  it('an ended child hands focus to its next sibling, else the previous one, else its desktop', () => {
    expect(recoverFocus(prev, ['desktop:a', 'n2', 'desktop:b', 'n3', 'desktop:c'], 'n1', isTop)).toBe('n2');
    expect(recoverFocus(prev, ['desktop:a', 'n1', 'desktop:b', 'n3', 'desktop:c'], 'n2', isTop)).toBe('n1');
    expect(recoverFocus(prev, ['desktop:a', 'n1', 'n2', 'desktop:b', 'desktop:c'], 'n3', isTop)).toBe('desktop:b');
  });

  it('a key it never saw falls back to the first row', () => {
    expect(recoverFocus(prev, ['desktop:a'], 'zzz', isTop)).toBe('desktop:a');
    expect(recoverFocus([], [], 'zzz', isTop)).toBeNull();
  });
});
