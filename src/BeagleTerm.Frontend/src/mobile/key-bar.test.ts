import { describe, expect, it } from 'vitest';
import {
  ctrlBarKey, ctrlChar, DEFAULT_ORDER, KEY_GAP_PX, layoutKeyBar, loadKeyUsage, MIN_KEY_PX, orderByUsage, recordKeyUse,
  slotsFor, USAGE_LEAD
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

  it('puts the most useful keys on the row at the narrowest phones', () => {
    const { row, overflow } = layoutKeyBar(rowWidth(360));
    expect(row).toEqual(['esc', 'tab', 'ctrlC', 'up', 'down', 'more', 'enter']);
    expect(overflow).toEqual(['ctrl', 'left', 'right', 'pageUp', 'pageDown']);
    expect(layoutKeyBar(rowWidth(430)).row).toEqual(['esc', 'tab', 'ctrlC', 'up', 'down', 'ctrl', 'more', 'enter']);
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

  it('sends the modifier form of arrows and pages, and other keys unchanged', () => {
    expect(ctrlBarKey('left', '\x1b[D')).toBe('\x1b[1;5D');
    expect(ctrlBarKey('up', '\x1b[A')).toBe('\x1b[1;5A');
    expect(ctrlBarKey('pageUp', '\x1b[5~')).toBe('\x1b[5;5~');
    expect(ctrlBarKey('esc', '\x1b')).toBe('\x1b');
  });
});
