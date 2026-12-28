import { describe, expect, it } from 'vitest';
import type { Plan } from './history-edit';
import { changesIn, moveInto, partText, rowsInPieces, splitOff, wholeRows, type ChangedFile } from './history-split';

const part = { line: 1, removed: 1, added: 1, text: '' };
/** Three changes in a, one in b, and c only whole. */
const files: ChangedFile[] = [
  { path: 'a', status: 'M', binary: false, parts: [part, part, part] },
  { path: 'b', status: 'M', binary: false, parts: [part] },
  { path: 'c', status: 'A', binary: false, parts: [] },
];
const plan = (more: Partial<Plan> = {}): Plan => ({ steps: [['x'], ['y'], ['z']], dropped: [], messages: {}, ...more });
const off = (p: Plan, name: string, ids: string, message?: string) => splitOff(p, name, files, new Set(ids.split(' ')), message)!;

describe('splitting a commit', () => {
  it('puts what was chosen right before the rest, which has everything else', () => {
    const { plan: next, made } = off(plan(), 'y', '0:1 2');
    expect(made).toBe('y/1');
    expect(next.steps).toEqual([['x'], ['y/1'], ['y/2'], ['z']]);
    expect(next.splits).toEqual([{ hash: 'y', pieces: [[{ path: 'a', parts: [1] }, { path: 'c' }]] }]);
    expect(changesIn(next, 'y/1', files)).toEqual(['0:1', '2']);
    expect(changesIn(next, 'y/2', files)).toEqual(['0:0', '0:2', '1:0']);
    expect(partText(next, 'y/2')).toBe('part 2 of 2');
    expect(partText(next, 'x')).toBeNull();
  });

  it('splits a piece again, and messages, files and places follow the new names', () => {
    const start = plan({
      steps: [['y/3'], ['x', 'y/1'], ['z']], dropped: ['y/2'], messages: { 'y/1': 'one', 'y/3': 'three', x: 'ex' },
      uncommitted: [{ path: 'f', into: 'y/1' }, { path: 'g', into: 'y/3' }],
      splits: [{ hash: 'y', pieces: [[{ path: 'a', parts: [0, 2] }], [{ path: 'b' }]] }],
    });
    const { plan: next, made } = off(start, 'y/1', '0:2', 'new\r\n');
    expect(made).toBe('y/1');
    expect(next.steps).toEqual([['y/4'], ['y/1'], ['x', 'y/2'], ['z']]);
    expect(next.dropped).toEqual(['y/3']);
    expect(next.messages).toEqual({ 'y/1': 'new', 'y/2': 'one', 'y/4': 'three', x: 'ex' });
    expect(next.uncommitted).toEqual([{ path: 'f', into: 'y/2' }, { path: 'g', into: 'y/4' }]);
    expect(next.splits![0].pieces).toEqual([[{ path: 'a', parts: [2] }], [{ path: 'a', parts: [0] }], [{ path: 'b' }]]);
    expect(changesIn(next, 'y/4', files)).toEqual(changesIn(start, 'y/3', files));
  });

  it('splits the last piece', () => {
    const once = off(plan({ messages: { y: 'why' } }), 'y', '1:0').plan;
    const { plan: next, made } = off(once, 'y/2', '0:0 0:1 0:2');
    expect(made).toBe('y/2');
    expect(next.steps.flat()).toEqual(['x', 'y/1', 'y/2', 'y/3', 'z']);
    expect(next.splits![0].pieces).toEqual([[{ path: 'b' }], [{ path: 'a' }]]);
    expect(changesIn(next, 'y/3', files)).toEqual(['2']);
    expect(next.messages).toEqual({ 'y/1': 'why', 'y/2': 'why', 'y/3': 'why' });
  });

  it('has nothing to do without a change on both sides, or for a dropped commit', () => {
    expect(off(plan(), 'y', '9')).toBeNull();
    expect(off(plan(), 'y', '0:0 0:1 0:2 1:0 2')).toBeNull();
    expect(off(plan({ steps: [['x']], dropped: ['y'] }), 'y', '2')).toBeNull();
  });

  it('moves a part into another commit, older, newer or of the same split', () => {
    const into = (p: Plan, name: string, ids: string, target: string) => moveInto(p, name, files, new Set(ids.split(' ')), target)!;
    const { plan: next, into: x } = into(plan(), 'y', '0:1', 'x');
    expect([x, next.steps]).toEqual(['x', [['x', 'y/1'], ['y/2'], ['z']]]);
    expect(changesIn(next, 'y/1', files)).toEqual(['0:1']);
    expect(into(plan(), 'y', '2', 'z').plan.steps).toEqual([['x'], ['y/2'], ['z', 'y/1']]);
    const twice = into(next, 'y/2', '2', 'x').plan;
    expect(twice.steps).toEqual([['x', 'y/1', 'y/2'], ['y/3'], ['z']]);
    const apart = off(plan(), 'y', '0:0 0:1').plan;
    const last = into(apart, 'y/1', '0:0', 'y/2');
    expect([last.into, last.plan.steps]).toEqual(['y/3', [['x'], ['y/2'], ['y/3', 'y/1'], ['z']]]);
    expect(into(plan(), 'y', '0:1', 'y')).toBeNull();
    expect(into(plan({ steps: [['x', 'y'], ['z']] }), 'y', '0:1', 'x')).toBeNull();
    expect(into(plan({ steps: [['x'], ['y']], dropped: ['z'] }), 'y', '0:1', 'z')).toBeNull();
    expect(into(plan(), 'y', '0:0 0:1 0:2 1:0 2', 'x')).toBeNull();
  });

  /** Every change is in exactly one piece, whatever is split in whatever order. */
  it('never loses or doubles a change', () => {
    let seed = 7;
    const random = (n: number) => (seed = (seed * 48271) % 2147483647) % n;
    const all = ['0:0', '0:1', '0:2', '1:0', '2'];
    for (let round = 0; round < 200; round++) {
      let now = plan();
      for (let i = 0; i < 6; i++) {
        const names = now.steps.flat().filter((n) => n.startsWith('y'));
        now = splitOff(now, names[random(names.length)], files, new Set(all.filter(() => random(2))))?.plan ?? now;
        const pieces = now.steps.flat().filter((n) => n.startsWith('y'));
        expect(pieces.flatMap((n) => changesIn(now, n, files)).sort()).toEqual(all);
        expect(new Set(pieces).size).toBe((now.splits?.[0]?.pieces.length ?? 0) + 1);
      }
    }
  });
});

it('shows rows for the pieces before the host does, and the whole commits again', () => {
  const rows = [{ hash: 'x', n: 1 }, { hash: 'y', n: 2 }];
  const splits = [{ hash: 'y', pieces: [[{ path: 'b' }]] }];
  const inPieces = rowsInPieces(rows, splits);
  expect(inPieces).toEqual([rows[0], { hash: 'y/1', n: 2 }, { hash: 'y/2', n: 2 }]);
  expect(rowsInPieces(inPieces, [])).toEqual(rows);
  expect(wholeRows(inPieces)).toEqual(rows);
});
