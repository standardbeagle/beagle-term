import { describe, it, expect } from 'vitest';
import { nextActiveQuestion, roundOrder, skippedCount, withSkipped, type RoundItem } from './question-round';

const items = (...keys: string[]): RoundItem[] => keys.map((key) => ({ key }));

describe('roundOrder', () => {
  it('puts what was skipped last, in the order it was skipped', () => {
    expect(roundOrder(['a', 'b', 'c', 'd'], ['c', 'a'])).toEqual(['b', 'd', 'c', 'a']);
  });

  it('forgets a skip whose question is gone', () => {
    expect(roundOrder(['a', 'b'], ['x', 'a'])).toEqual(['b', 'a']);
    expect(skippedCount(['a', 'b'], ['x', 'a'])).toBe(1);
  });

  it('a second skip moves it to the back again', () => {
    expect(withSkipped(['a', 'b'], 'a')).toEqual(['b', 'a']);
  });
});

describe('nextActiveQuestion', () => {
  it('after an answer: the one that followed it', () => {
    // b was on screen and answered: it is gone from the list.
    const next = nextActiveQuestion({ items: items('a', 'c'), skipped: [], current: 'b', previous: ['a', 'b', 'c'] });
    expect(next).toEqual({ key: 'c', cycled: false });
  });

  it('after the last in order: wraps to the first still asking', () => {
    const next = nextActiveQuestion({ items: items('a', 'b'), skipped: [], current: 'c', previous: ['a', 'b', 'c'] });
    expect(next.key).toBe('a');
  });

  it('a gone question with no remembered order: the first', () => {
    expect(nextActiveQuestion({ items: items('a', 'b'), skipped: [], current: 'z' }).key).toBe('a');
  });

  it('skip: the next one, and the skipped one goes to the back', () => {
    const skipped = withSkipped([], 'a');
    expect(nextActiveQuestion({ items: items('a', 'b', 'c'), skipped, current: 'a' }).key).toBe('b');
  });

  it('cycles back to the skipped ones once every other is answered', () => {
    // a skipped, b answered, c answered: a comes back.
    const next = nextActiveQuestion({ items: items('a'), skipped: ['a'], current: 'c', previous: ['a', 'c'] });
    expect(next).toEqual({ key: 'a', cycled: true });
  });

  it('cycles through several skipped ones in skip order', () => {
    const next = nextActiveQuestion({ items: items('a', 'b', 'c'), skipped: ['b', 'a', 'c'], current: 'c' });
    expect(next).toEqual({ key: 'b', cycled: true });
  });

  it('the only question, skipped: stays on it', () => {
    expect(nextActiveQuestion({ items: items('a'), skipped: ['a'], current: 'a' })).toEqual({ key: 'a', cycled: true });
  });

  it('none left: null (All caught up)', () => {
    expect(nextActiveQuestion({ items: [], skipped: ['a'], current: 'a', previous: ['a'] })).toEqual({ key: null, cycled: false });
  });

  it('prefers the same project, then the global order', () => {
    const list: RoundItem[] = [
      { key: 'a', group: 'p1' },
      { key: 'b', group: 'p2' },
      { key: 'c', group: 'p1' }
    ];
    // x (project p1) answered: c, the other p1 question, before b.
    const next = nextActiveQuestion({ items: list, skipped: [], current: 'x', currentGroup: 'p1', previous: ['a', 'x', 'b', 'c'] });
    expect(next.key).toBe('c');
    // No other p1 question: the global order.
    const other = nextActiveQuestion({ items: [{ key: 'b', group: 'p2' }], skipped: [], current: 'x', currentGroup: 'p1' });
    expect(other.key).toBe('b');
  });

  it('a question that arrives later is still in the round', () => {
    const next = nextActiveQuestion({ items: items('a', 'new'), skipped: ['a'], current: 'b', previous: ['a', 'b'] });
    expect(next.key).toBe('new');
  });

  it('the whole flow: answer, skip, answer, the skipped returns, answer, none', () => {
    let keys = ['q1', 'q2', 'q3'];
    let skipped: string[] = [];
    let current: string | null = 'q1';
    let previous = keys;
    const answer = () => {
      previous = keys;
      keys = keys.filter((k) => k !== current);
      current = nextActiveQuestion({ items: items(...keys), skipped, current, previous }).key;
    };
    answer();
    expect(current).toBe('q2');
    skipped = withSkipped(skipped, 'q2');
    current = nextActiveQuestion({ items: items(...keys), skipped, current, previous: keys }).key;
    expect(current).toBe('q3');
    answer();
    expect(current).toBe('q2');
    answer();
    expect(current).toBeNull();
  });
});
