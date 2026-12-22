import { describe, expect, it } from 'vitest';
import { cardSizes, focusCeilingPx, cardCeilingPx } from './console-cards';
import { cardWindow } from './pty-shrink';

const card = (id: string, needsYou = false) => ({ id, needsYou });
const none = new Set<string>();

describe('cardSizes', () => {
  it('the only live item fills', () => {
    expect([...cardSizes([card('a')], 1, null, none)]).toEqual([['a', 'fill']]);
  });

  it('with another live item, the one card is the focused size', () => {
    expect(cardSizes([card('a')], 2, null, none).get('a')).toBe('focus');
  });

  it('the focused card is 60 %, the others a glance; with none focused, the newest', () => {
    expect([...cardSizes([card('a'), card('b'), card('c')], 3, 'a', none)]).toEqual([['a', 'focus'], ['b', 'glance'], ['c', 'glance']]);
    expect([...cardSizes([card('a'), card('b')], 2, null, none)]).toEqual([['a', 'glance'], ['b', 'focus']]);
    // Focus on something that is no longer a live card (the entry, an ended one): the newest.
    expect(cardSizes([card('a'), card('b')], 2, 'gone', none).get('b')).toBe('focus');
  });

  it('a card that needs you is never a glance', () => {
    expect([...cardSizes([card('a', true), card('b')], 2, 'b', none)]).toEqual([['a', 'focus'], ['b', 'focus']]);
  });

  it('a card the user sized keeps its size', () => {
    expect([...cardSizes([card('a'), card('b')], 2, 'b', new Set(['a']))]).toEqual([['a', 'fill'], ['b', 'focus']]);
  });

  it('no cards, no sizes', () => {
    expect(cardSizes([], 3, null, none).size).toBe(0);
  });
});

describe('focusCeilingPx', () => {
  it('is 60 % of the view', () => {
    expect(focusCeilingPx(500)).toBe(300);
    expect(focusCeilingPx(0)).toBe(0);
  });
});

describe('cardCeilingPx', () => {
  const shell = { rows: 31, alternate: false };
  const fullScreen = { rows: 31, alternate: true };

  it('a glance is 3 rows, the focused card its share of the view but never under 12 rows', () => {
    expect(cardCeilingPx('glance', 380, 16, shell)).toBe(48);
    expect(cardCeilingPx('focus', 380, 16, shell)).toBe(380);
    expect(cardCeilingPx('focus', 100, 16, shell)).toBe(192);
  });

  it("a full-screen program's focused card is its whole screen", () => {
    expect(cardCeilingPx('focus', 380, 16, fullScreen)).toBe(31 * 16);
    // Its glance is still a glance.
    expect(cardCeilingPx('glance', 380, 16, fullScreen)).toBe(48);
  });

  // Claude Code's /usage in a 31-row card: the dialog fills rows 1-28, the cursor parked on the tabs (row 4). With
  // the 60 % ceiling the window held rows 6-28, and the dialog's title and tabs were above it.
  it('the window onto a full-screen frame starts at its first row', () => {
    const view = { rows: 31, usedLines: 28, baseY: 0, cursorY: 3 };
    expect(cardWindow(view, 16, cardCeilingPx('focus', 380, 16, shell)).offsetPx).toBeGreaterThan(0);
    expect(cardWindow(view, 16, cardCeilingPx('focus', 380, 16, fullScreen))).toEqual({ heightPx: 28 * 16, offsetPx: 0 });
  });
});
