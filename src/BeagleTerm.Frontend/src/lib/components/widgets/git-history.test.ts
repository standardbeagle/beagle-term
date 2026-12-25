import { describe, expect, it } from 'vitest';
import { barCells, extractHistory, fateText, hasColumns, layout, refusalText, title, type HistoryPreview } from './git-history';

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

describe('an edited draft', () => {
  const hash = (c: string) => c.repeat(40);
  const [a, b, c, d] = ['a', 'b', 'c', 'd'].map(hash);
  const edited = (extra: Record<string, unknown> = {}) => make({
    commitCount: 4, mergeBase: hash('0'), draft: { version: 5, at: 1, versions: ['x'], gone: 0 },
    rows: [row(a, 'replayed'), row(b, 'dropped'), row(c, 'conflict', { conflictFiles: ['x'] }), row(d, 'unknown')],
    steps: [[c, a], [d]], ...extra,
  });

  it('joins every commit to the one it becomes part of, and a dropped one to none', () => {
    const { before, after, joins } = layout(edited());
    expect(before.map((r) => r.hash)).toEqual([d, c, b, a]);
    expect(after.map((r) => [r.hash, r.outcome])).toEqual([[d, 'unknown'], [c, 'conflict']]);
    expect(joins.map((j) => [j.from, j.to])).toEqual([[0, 0], [1, 1], [3, 1]]);
  });

  it('says how many commits there will be', () => {
    expect(title(edited())).toBe('4 commits become 2 on top of main');
    expect(title(edited({ onto: hash('0'), newOnBase: 0 }))).toBe('4 commits become 2');
    expect(title(edited({ steps: [[b], [a], [c], [d]] }))).toBe('4 commits in a new order on top of main');
    expect(title(edited({ steps: [] }))).toBe('4 commits become none');
  });

  it('shows new messages, and does not call them a new order', () => {
    const steps = [[a], [b], [c], [d]];
    const messages = [{ hash: a, text: 'Better\n\nWhy' }, { hash: b, text: 'Not in use' }];
    expect(title(edited({ steps, messages: messages.slice(0, 1) }))).toBe('4 commits on top of main, 1 with a new message');
    expect(title(edited({ steps, messages: messages.slice(0, 1), onto: hash('0'), newOnBase: 0 }))).toBe('4 commits, on the base they have now, 1 with a new message');
    const p = edited({ steps: [[a, b], [c], [d]], messages });
    expect(layout(p).after.map((r) => [r.subject, r.reworded])).toEqual([[d, false], [c, false], ['Better', true]]);
    expect(fateText(p, p.plan, p.rows[1])).toBe('folded into Better');
  });

  it('says what happened to each commit', () => {
    const p = edited();
    expect(p.rows.map((r) => fateText(p, p.plan, r))).toEqual([`folded into ${c}`, 'dropped', null, null]);
  });

  it('shows no earlier result for a plan the host has not answered yet', () => {
    const { after } = layout(edited(), { steps: [[a], [b]], dropped: [c, d], messages: {} });
    expect(after.map((r) => r.outcome)).toEqual(['updating', 'updating']);
  });

  it('can start on a branch that is up to date, but only where the host keeps drafts', () => {
    expect(hasColumns(edited({ newOnBase: 0 }))).toBe(true);
    const old = make({ newOnBase: 0, commitCount: 1, rows: [row(a, 'same')] });
    expect(hasColumns(old)).toBe(false);
    expect(old.plan).toEqual({ steps: [[a]], dropped: [], messages: {} });
    expect(old.rows[0].message).toBeNull();
  });
});
