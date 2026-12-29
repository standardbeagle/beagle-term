import { expect, it } from 'vitest';
import { together } from './list-order';

it('keeps a group together at its first place, and everything else where it is', () => {
  expect(together(['l1', 's1', 'm', 'l2', 's2', 'x', 'y'], (x) => (/^[ls]/.test(x) ? x[0] : null))).toEqual(['l1', 'l2', 's1', 's2', 'm', 'x', 'y']);
});
