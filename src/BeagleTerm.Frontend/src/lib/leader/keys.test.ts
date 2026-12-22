import { describe, expect, it } from 'vitest';
import {
  SELECTOR_KEYS, chordLabel, codeOfTypedKey, codeOfUsKey, effortOf, isLeaderChord, keyLabel, type KeyFacts
} from './keys';

function key(over: Partial<KeyFacts>): KeyFacts {
  return { key: '', code: '', ctrlKey: false, shiftKey: false, altKey: false, metaKey: false, ...over };
}

describe('the selector keys', () => {
  it('put the home row first, then g h, then the rows above and below', () => {
    const order = [...SELECTOR_KEYS].sort((a, b) => a.effort - b.effort).map((k) => k.us);
    expect(order.slice(0, 8).sort()).toEqual([';', 'a', 'd', 'f', 'j', 'k', 'l', 's']);
    expect(order.slice(8, 10).sort()).toEqual(['g', 'h']);
    for (const k of SELECTOR_KEYS.filter((s) => s.row !== 'home')) {
      expect(k.effort).toBeGreaterThan(effortOf('KeyH'));
    }
  });

  it('cost index fingers less than pinkies on the home row, and twins the same', () => {
    expect(effortOf('KeyF')).toBeLessThan(effortOf('KeyD'));
    expect(effortOf('KeyD')).toBeLessThan(effortOf('KeyS'));
    expect(effortOf('KeyS')).toBeLessThan(effortOf('KeyA'));
    expect(effortOf('KeyF')).toBe(effortOf('KeyJ'));
    expect(effortOf('KeyA')).toBe(effortOf('Semicolon'));
  });

  it('leave out the far corners and the number row', () => {
    for (const code of ['KeyQ', 'KeyP', 'KeyZ', 'Slash', 'Digit1']) expect(effortOf(code)).toBe(Infinity);
  });

  it('are labelled with the layout\'s own character for the position, else the US one', () => {
    const azerty = new Map([['KeyA', 'q'], ['KeyQ', 'a'], ['Semicolon', 'm']]);
    expect(keyLabel('KeyA', azerty)).toBe('q');
    expect(keyLabel('Semicolon', azerty)).toBe('m');
    expect(keyLabel('KeyF', azerty)).toBe('f');
    expect(keyLabel('KeyF', null)).toBe('f');
  });

  it('read a KDL key as the position that types it on this layout, else the US position', () => {
    expect(codeOfUsKey('f')).toBe('KeyF');
    expect(codeOfUsKey(';')).toBe('Semicolon');
    expect(codeOfUsKey('q')).toBeNull();
    const azerty = new Map([['KeyA', 'q'], ['Semicolon', 'm']]);
    expect(codeOfTypedKey('q', azerty)).toBe('KeyA');
    expect(codeOfTypedKey('m', azerty)).toBe('Semicolon');
    expect(codeOfTypedKey('F', null)).toBe('KeyF');
  });
});

describe("the leader chord Ctrl+'", () => {
  const chord = "ctrl+'" as const;

  it('is the physical Quote key with Ctrl, on a US board', () => {
    expect(isLeaderChord(key({ key: "'", code: 'Quote', ctrlKey: true }), chord)).toBe(true);
  });

  it('is the Quote position even where that key types another letter (German ä, French ù)', () => {
    expect(isLeaderChord(key({ key: 'ä', code: 'Quote', ctrlKey: true }), chord)).toBe(true);
    expect(isLeaderChord(key({ key: 'ù', code: 'Quote', ctrlKey: true }), chord)).toBe(true);
  });

  it("is the layout's own apostrophe elsewhere, Shift included when the layout needs it (German Shift+#)", () => {
    expect(isLeaderChord(key({ key: "'", code: 'Backslash', ctrlKey: true, shiftKey: true }), chord)).toBe(true);
    expect(isLeaderChord(key({ key: "'", code: 'Minus', ctrlKey: true }), chord)).toBe(true);
  });

  it('is not Ctrl+Shift+Quote (Ctrl+") on a US board', () => {
    expect(isLeaderChord(key({ key: '"', code: 'Quote', ctrlKey: true, shiftKey: true }), chord)).toBe(false);
  });

  it('is never AltGr (Ctrl+Alt on Windows), Meta, or the key alone', () => {
    expect(isLeaderChord(key({ key: "'", code: 'Quote', ctrlKey: true, altKey: true }), chord)).toBe(false);
    expect(isLeaderChord(key({ key: "'", code: 'Quote', ctrlKey: true, metaKey: true }), chord)).toBe(false);
    expect(isLeaderChord(key({ key: "'", code: 'Quote' }), chord)).toBe(false);
  });

  it('leaves Ctrl+B alone, so readline and a nested tmux get it', () => {
    expect(isLeaderChord(key({ key: 'b', code: 'KeyB', ctrlKey: true }), chord)).toBe(false);
  });

  it('can be put back to Ctrl+B, or turned off', () => {
    expect(isLeaderChord(key({ key: 'b', code: 'KeyB', ctrlKey: true }), 'ctrl+b')).toBe(true);
    expect(isLeaderChord(key({ key: 'B', code: 'KeyB', ctrlKey: true }), 'ctrl+b')).toBe(true);
    expect(isLeaderChord(key({ key: "'", code: 'Quote', ctrlKey: true }), 'off')).toBe(false);
    expect(isLeaderChord(key({ key: ' ', code: 'Space', ctrlKey: true }), 'ctrl+space')).toBe(true);
    expect(chordLabel("ctrl+'")).toBe("Ctrl+'");
  });
});
