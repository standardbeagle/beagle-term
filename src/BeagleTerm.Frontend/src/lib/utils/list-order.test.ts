import { describe, expect, it } from 'vitest';
import { needsFirst, storedOrder, together } from './list-order';

describe('the order a list is drawn in', () => {
  it('puts what needs the user first and moves nothing else', () => {
    expect(needsFirst(['a', 'b', 'c', 'd'], (x) => x === 'c')).toEqual(['c', 'a', 'b', 'd']);
    expect(needsFirst(['a', 'b', 'c', 'd'], () => false)).toEqual(['a', 'b', 'c', 'd']);
  });

  it('keeps a group together at its first place', () => {
    expect(together(['l1', 's1', 'm', 'l2', 's2', 'x', 'y'], (x) => (/^[ls]/.test(x) ? x[0] : null))).toEqual(['l1', 'l2', 's1', 's2', 'm', 'x', 'y']);
  });
});

describe('the order a drag stores', () => {
  const stored = ['a', 'b', 'c', 'd'];
  const drawn = ['c', 'a', 'b', 'd'];   // c needs the user

  it('moves only what was dragged: the one drawn first keeps its stored place', () => {
    expect(storedOrder(stored, drawn, ['c', 'b', 'a', 'd'])).toEqual(['b', 'a', 'c', 'd']);
    expect(storedOrder(stored, drawn, ['c', 'a', 'd', 'b'])).toEqual(['a', 'c', 'd', 'b']);
  });

  it('an unchanged list stores nothing new', () => {
    expect(storedOrder(stored, drawn, drawn)).toEqual(stored);
  });

  it('without anything drawn first it is the drag as made', () => {
    expect(storedOrder(stored, stored, ['b', 'c', 'd', 'a'])).toEqual(['b', 'c', 'd', 'a']);
    expect(storedOrder(stored, stored, ['d', 'a', 'b', 'c'])).toEqual(['d', 'a', 'b', 'c']);
  });
});
