import { describe, expect, it } from 'vitest';
import { barCells, extractHistory, layout, refusalText, title, type HistoryPreview } from './git-history';

const row = (hash: string, outcome: string, extra: Record<string, unknown> = {}) =>
  ({ hash, subject: hash, author: 'A', outcome, conflictFiles: [], branches: [], onRemote: false, ...extra });
const make = (extra: Record<string, unknown>): HistoryPreview =>
  extractHistory({ branch: 'feature', onto: 'main', newOnBase: 2, commitCount: 3, rows: [], ...extra })!;
const cell = (p: HistoryPreview, id: string) => barCells(p).find((c) => c.id === id)?.value;

describe('extractHistory', () => {
  it('is null before a reply', () => expect(extractHistory({})).toBeNull());

  it('never shows an outcome it does not know as a clean one', () => {
    expect(make({ rows: [row('a', 'brand-new')] }).rows[0].outcome).toBe('unknown');
  });
});

describe('the bar', () => {
  it('says a clean result is clean, and which files differ', () => {
    const p = make({ rows: [row('a', 'replayed')], files: [{ status: 'M', path: 'x' }], fileCount: 1, changedFiles: 1, untrackedFiles: 1 });
    expect(cell(p, 'conflicts')).toBe('None');
    expect(cell(p, 'files')).toBe('1 file changed');
    expect(cell(p, 'uncommitted')).toBe('2 files');
    expect(cell(p, 'pushed')).toBeUndefined();
  });

  it('does not promise one conflict when later commits are not known', () => {
    const p = make({ rows: [row('a', 'conflict', { conflictFiles: ['x'] }), row('b', 'unknown')] });
    expect(cell(p, 'conflicts')).toBe('At least 1');
    expect(cell(p, 'files')).toBe('Known after the conflict');
    expect(cell(make({ rows: [row('a', 'conflict')] }), 'conflicts')).toBe('1');
  });

  it('names pushed commits and other branches only when they would change', () => {
    const extra = { onRemote: true, branches: ['api'] };
    expect(cell(make({ rows: [row('a', 'replayed', extra)], files: [] }), 'pushed')).toContain('1 commit');
    expect(cell(make({ rows: [row('a', 'replayed', extra)], files: [] }), 'branches')).toBe('api');
    expect(cell(make({ rows: [row('a', 'same', extra)], files: [] }), 'pushed')).toBeUndefined();
  });
});

describe('layout', () => {
  it('is newest first, leaves out what the base has, and joins each row to its own', () => {
    const { before, after, joins } = layout(make({ rows: [row('a', 'replayed'), row('b', 'already-there'), row('c', 'replayed')] }));
    expect(before.map((r) => r.hash)).toEqual(['c', 'b', 'a']);
    expect(after.map((r) => r.hash)).toEqual(['c', 'a']);
    expect(joins.map((j) => [j.from, j.to])).toEqual([[0, 0], [2, 1]]);
  });
});

describe('words', () => {
  it('titles the result', () => {
    expect(title(make({ rows: [row('a', 'replayed'), row('b', 'already-there')], commitCount: 2 }))).toBe('1 commit on top of main, 1 left out');
    expect(title(make({ newOnBase: 0 }))).toBe('Your branch is already on the latest main');
    expect(title(make({ commitCount: 0 }))).toBe('Everything on your branch is already in main');
  });

  it('explains a refusal, a new one included', () => {
    expect(refusalText(extractHistory({ refusal: 'unknown-base', onto: 'nope' })!)).toContain('nope');
    expect(refusalText(extractHistory({ refusal: 'something-new' })!)).toBe('git could not work out the result.');
  });
});
