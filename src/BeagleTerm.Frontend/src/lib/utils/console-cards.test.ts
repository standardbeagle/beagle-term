import { describe, expect, it } from 'vitest';
import { cardSizes, focusCeilingPx } from './console-cards';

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
