import { describe, expect, it } from 'vitest';
import { oneLineRows, SECOND_LINE_PX } from './rail-fit';

const rows = [
  { key: 'ask', needs: true },
  { key: 'work', needs: false },
  { key: 'idle-new', needs: false, idleSince: 900 },
  { key: 'idle-old', needs: false, idleSince: 100 }
];

describe('oneLineRows', () => {
  it('gives every row its title line while they all fit', () => {
    expect(oneLineRows(rows, 400, 400).size).toBe(0);
  });
  it('takes only as many as it must, the ones idle longest first', () => {
    expect([...oneLineRows(rows, 400, 399)]).toEqual(['idle-old']);
    expect([...oneLineRows(rows, 400, 400 - SECOND_LINE_PX)]).toEqual(['idle-old']);
    expect([...oneLineRows(rows, 400, 399 - SECOND_LINE_PX)]).toEqual(['idle-old', 'idle-new']);
  });
  it('never takes the one that needs the user, however little room there is', () => {
    expect([...oneLineRows(rows, 4000, 10)]).toEqual(['idle-old', 'idle-new', 'work']);
  });
  it('decides nothing for a list that is not laid out', () => {
    expect(oneLineRows(rows, 0, 0).size).toBe(0);
    expect(oneLineRows(rows, 100, 0).size).toBe(0);
  });
});
