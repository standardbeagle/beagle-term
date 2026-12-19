import { describe, expect, it } from 'vitest';
import {
  ctrlChar, ctrlMenu, CTRL_COMMON, DEFAULT_ORDER, KEY_GAP_PX, layoutKeyBar, loadCtrlUsage, loadKeyUsage, MIN_KEY_PX,
  orderByUsage, recordCtrlUse, recordKeyUse, slotsFor, USAGE_LEAD
} from './key-bar';

/** The row's width on a phone `vw` CSS px wide: the terminal view pads 8px each side. */
const rowWidth = (vw: number) => vw - 16;

function memoryStorage() {
  const m = new Map<string, string>();
  return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v), m };
}

describe('key bar layout', () => {
  it.each([320, 360, 375, 390, 412, 430])('fits a %ipx phone with Enter last and every key at least 44px', (vw) => {
    const w = rowWidth(vw);
    const { row, overflow } = layoutKeyBar(w);
    expect(row[row.length - 1]).toBe('enter');
    // n keys of MIN_KEY_PX with gaps between them fit the row: nothing scrolls, nothing is cut.
    expect(row.length * MIN_KEY_PX + (row.length - 1) * KEY_GAP_PX).toBeLessThanOrEqual(w);
    // Every key is either on the row or behind ⋯, once.
    const shown = row.filter((k) => k !== 'more' && k !== 'enter');
    expect([...shown, ...overflow].sort()).toEqual([...DEFAULT_ORDER].sort());
    expect(row.includes('more')).toBe(overflow.length > 0);
  });

  it.each([360, 390])('at %ipx the row is what drives an agent: Esc, ^C, ↑, ↓ and → (Claude Code accepts with it)', (vw) => {
    const { row, overflow } = layoutKeyBar(rowWidth(vw));
    expect(row).toEqual(['esc', 'ctrlC', 'up', 'down', 'right', 'more', 'enter']);
    // Ctrl is a menu of combinations now; ^C has its own key on the row.
    expect(overflow).toEqual(['tab', 'left', 'ctrl', 'slash', 'pageUp', 'pageDown']);
  });

  it('a wider phone adds Tab, then ← beside →', () => {
    expect(layoutKeyBar(rowWidth(430)).row).toEqual(['esc', 'ctrlC', 'up', 'down', 'right', 'tab', 'more', 'enter']);
    expect(layoutKeyBar(rowWidth(480)).row).toEqual(['esc', 'ctrlC', 'up', 'down', 'right', 'tab', 'left', 'more', 'enter']);
  });

  it('usage re-ranks the seed but never moves Enter off the end', () => {
    const order = orderByUsage({ pageDown: 50, ctrl: 50 });
    const { row } = layoutKeyBar(rowWidth(360), order);
    expect(row[row.length - 1]).toBe('enter');
    expect(row.slice(0, 2)).toEqual(['ctrl', 'pageDown']);
  });

  it('shows everything without ⋯ when it all fits (a tablet, a phone on its side)', () => {
    const { row, overflow } = layoutKeyBar(800);
    expect(overflow).toEqual([]);
    expect(row).toEqual([...DEFAULT_ORDER, 'enter']);
  });

  it('keeps ⋯ and Enter even when nothing else fits, and before the bar is measured', () => {
    expect(layoutKeyBar(0)).toEqual({ row: ['more', 'enter'], overflow: [...DEFAULT_ORDER] });
    expect(layoutKeyBar(60).row).toEqual(['more', 'enter']);
  });

  it('never takes Enter from a custom order (it is pinned, not ranked)', () => {
    const { row } = layoutKeyBar(200, ['enter' as never, 'esc', 'tab']);
    expect(row.filter((k) => k === 'enter')).toHaveLength(1);
    expect(row[row.length - 1]).toBe('enter');
  });

  it('counts slots from the minimum key and the gap', () => {
    expect(slotsFor(44)).toBe(1);
    expect(slotsFor(93)).toBe(1);
    expect(slotsFor(94)).toBe(2);
    expect(slotsFor(-5)).toBe(0);
    expect(slotsFor(Number.NaN)).toBe(0);
  });
});

describe('ordering by use', () => {
  it('keeps the default order with no counts, and on a few taps', () => {
    expect(orderByUsage(null)).toEqual([...DEFAULT_ORDER]);
    expect(orderByUsage({ pageDown: USAGE_LEAD - 1 })).toEqual([...DEFAULT_ORDER]);
  });

  it('moves a key ahead once it leads clearly, ties keep the default order', () => {
    const order = orderByUsage({ pageUp: 40, left: 40, esc: 2 });
    expect(order.slice(0, 2)).toEqual(['left', 'pageUp']);
    expect(order).toHaveLength(DEFAULT_ORDER.length);
    // A much-used key reaches the row at 360px.
    expect(layoutKeyBar(rowWidth(360), order).row).toContain('pageUp');
    expect(layoutKeyBar(rowWidth(360), order).row.at(-1)).toBe('enter');
  });

  it('records presses on the device, never Enter, and survives bad storage', () => {
    const s = memoryStorage();
    recordKeyUse('esc', s);
    recordKeyUse('esc', s);
    recordKeyUse('enter', s);
    expect(loadKeyUsage(s)).toEqual({ esc: 2 });
    s.m.set('beagle.mobile.keyUsage', '{not json');
    expect(loadKeyUsage(s)).toEqual({});
    s.m.set('beagle.mobile.keyUsage', JSON.stringify({ esc: -3, tab: 'x', bogus: 9, up: 4 }));
    expect(loadKeyUsage(s)).toEqual({ up: 4 });
    expect(loadKeyUsage(null)).toEqual({});
    const throwing = { getItem: () => null, setItem: () => { throw new Error('quota'); } };
    expect(recordKeyUse('tab', throwing)).toEqual({ tab: 1 });
  });

  it('halves every count at the cap so a new habit can overtake an old one', () => {
    const s = memoryStorage();
    s.m.set('beagle.mobile.keyUsage', JSON.stringify({ esc: 1000, tab: 10 }));
    expect(recordKeyUse('esc', s)).toEqual({ esc: 500, tab: 5 });
  });
});

describe('Ctrl', () => {
  it('maps letters and the punctuation a terminal keyboard maps', () => {
    expect(ctrlChar('c')).toBe('\x03');
    expect(ctrlChar('C')).toBe('\x03');
    expect(ctrlChar('a')).toBe('\x01');
    expect(ctrlChar('z')).toBe('\x1a');
    expect(ctrlChar('[')).toBe('\x1b');
    expect(ctrlChar('@')).toBe('\x00');
    expect(ctrlChar(' ')).toBe('\x00');
    expect(ctrlChar('?')).toBe('\x7f');
    expect(ctrlChar('1')).toBeNull();
    expect(ctrlChar('ab')).toBeNull();
  });

});

describe('the Ctrl menu', () => {
  it('lists the common combinations first, in the default order, then every other letter and the symbols', () => {
    const { common, rest } = ctrlMenu();
    expect(common.map((c) => c.ch)).toEqual(['C', 'D', 'R', 'L', 'Z', 'A', 'E', 'U', 'K', 'W', 'O', 'T', 'B', 'G']);
    for (const c of common) expect(c.hint).toBeTruthy();
    const letters = rest.filter((c) => /^[A-Z]$/.test(c.ch)).map((c) => c.ch);
    expect(letters).toEqual(['F', 'H', 'I', 'J', 'M', 'N', 'P', 'Q', 'S', 'V', 'X', 'Y']);
    // Together: A–Z exactly once.
    expect([...common.map((c) => c.ch), ...letters].sort()).toEqual('ABCDEFGHIJKLMNOPQRSTUVWXYZ'.split(''));
    expect(rest.slice(-4).map((c) => c.ch)).toEqual(['[', '\\', ']', '_']);
  });

  it.each([
    ['C', '\x03'], ['D', '\x04'], ['R', '\x12'], ['L', '\x0c'], ['Z', '\x1a'], ['A', '\x01'], ['E', '\x05'],
    ['U', '\x15'], ['K', '\x0b'], ['W', '\x17'], ['O', '\x0f'], ['T', '\x14'], ['B', '\x02'], ['G', '\x07'],
    ['[', '\x1b'], ['\\', '\x1c'], [']', '\x1d'], ['_', '\x1f']
  ])('Ctrl+%s sends its control byte', (ch, code) => {
    expect(ctrlChar(ch)).toBe(code);
  });

  it('every item of the menu has a control byte', () => {
    const { common, rest } = ctrlMenu();
    for (const c of [...common, ...rest]) {
      const code = ctrlChar(c.ch);
      expect(code, c.ch).not.toBeNull();
      expect(code!.charCodeAt(0)).toBeLessThan(0x20);
    }
    expect(CTRL_COMMON).toHaveLength(14);
  });

  it('re-ranks the common ones by use on this device, keeping the rest in order', () => {
    const storage = (() => {
      const m = new Map<string, string>();
      return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v) };
    })();
    for (let i = 0; i < USAGE_LEAD + 2; i++) recordCtrlUse('O', storage);
    recordCtrlUse('not-a-key', storage);
    const { common, rest } = ctrlMenu(loadCtrlUsage(storage));
    expect(common[0].ch).toBe('O');
    expect(rest.map((c) => c.ch)).toEqual(ctrlMenu().rest.map((c) => c.ch));
  });
});
