import { describe, expect, it } from 'vitest';
import {
  asItIs, barCells, extractHistory, fateText, findCommits, foldRuns, hasColumns, isRun, isSameList, layout, outcomeText, refusalText, textsOf, title, type HistoryPreview,
} from './git-history';
import { appliedText, applyRefusalText, blockedText, extractApplied, type Applied } from './history-apply';

const row = (hash: string, outcome: string, extra: Record<string, unknown> = {}) =>
  ({ hash, subject: hash, author: 'A', outcome, conflictFiles: [], branches: [], onRemote: false, ...extra });
const make = (extra: Record<string, unknown>): HistoryPreview =>
  extractHistory({ branch: 'feature', onto: 'main', newOnBase: 2, commitCount: 3, rows: [], ...extra })!;
const cell = (p: HistoryPreview, id: string) => barCells(p).find((c) => c.id === id)?.value;

describe('appliedText', () => {
  it('says when the remembered answers could not be saved', () => {
    const reply = { branch: 'feature', restorePoint: 'r', commitsBefore: 1, commitsAfter: 1 };
    const said = (extra: object) => appliedText(extractApplied({ ...reply, ...extra }) as Applied, false);
    expect(said({})).toBe('Applied to feature: 1 commit.');
    expect(said({ answersNotSaved: true })).toContain('your remembered answers could not be saved');
  });
});

describe('extractHistory', () => {
  it('leaves out the wish to be asked for a host that would refuse it', () => {
    const answers = [{ path: 'a', take: 'ask' }, { path: 'b', take: 'below' }];
    expect(make({ answers }).plan.answers!.map((a) => a.path)).toEqual(['b']);
    expect(make({ answers, canRemember: true }).plan.answers).toHaveLength(2);
  });

  it('is null before a reply', () => expect(extractHistory({})).toBeNull());

  it('never shows an outcome it does not know as a clean one', () => {
    expect(make({ rows: [row('a', 'brand-new')] }).rows[0].outcome).toBe('unknown');
  });
});

it('names what became of a branch with a commit in parts', () => {
  const said = (steps: string[][], names = ['a', 'b/1', 'b/2', 'c']) =>
    title(make({ rows: names.map((n) => row(n, 'replayed')), steps, splits: [{ hash: 'b', pieces: [[{ path: 'x' }]] }] }));
  expect(said([['a'], ['b/1'], ['b/2'], ['c']])).toBe('3 commits become 4 on top of main');
  expect(said([['a', 'b/1'], ['b/2'], ['c']])).toBe('3 commits with changes moved between them on top of main');
  expect(said([['a'], ['b/2'], ['c']])).toBe('3 commits with some changes left out on top of main');
  expect(said([['a'], ['b/1', 'b/2'], ['c']])).toBe('3 commits on top of main');
  const onMain = (there: string[], steps: string[][]) => title(make({
    rows: ['a', 'b/1', 'b/2', 'c'].map((n) => row(n, there.includes(n) ? 'already-there' : 'replayed')), steps, splits: [{ hash: 'b', pieces: [[{ path: 'x' }]] }],
  }));
  expect(onMain(['a'], [['a'], ['b/1'], ['b/2'], ['c']])).toBe('3 commits with some changes left out on top of main');
  expect(onMain(['b/1', 'b/2'], [['a'], ['b/1', 'b/2'], ['c']])).toBe('2 commits on top of main, 1 left out');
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

  it('knows how the branch ends although a commit in the middle has a question', () => {
    const p = make({
      rows: [row('b', 'conflict', { conflictFiles: ['x'] }), row('a', 'known'), row('c', 'replayed')], steps: [['b'], ['a'], ['c']], files: [],
    });
    expect(cell(p, 'conflicts')).toBe('1');
    expect(cell(p, 'files')).toBe('The same as now, whatever the answer');
    expect(blockedText({ ...p, canApply: true })).toBe(applyRefusalText('open-question'));
    expect(outcomeText(p.rows[1], 'main')).toContain('files as in your history');
  });

  it('counts a commit with two conflicting parts once', () => {
    const p = make({ rows: ['a', 'b', 'c'].map((h) => row(h, 'conflict', { conflictFiles: ['x'] })), steps: [['a', 'b'], ['c']], files: [] });
    expect(cell(p, 'conflicts')).toBe('2');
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

  it('is the same list only while every commit is its own, in its place and under its title', () => {
    const rows = [row(a, 'replayed'), row(b, 'replayed')];
    const same = (steps: string[][], extra: Record<string, unknown> = {}) => isSameList(layout(edited({ rows, commitCount: 2, steps, ...extra })));
    expect(same([[a], [b]])).toBe(true);
    expect(same([[b], [a]])).toBe(false);
    expect(same([[a, b]])).toBe(false);
    expect(same([[a]], { dropped: [b] })).toBe(false);
    expect(same([[a], [b]], { messages: [{ hash: a, text: 'Another title' }] })).toBe(false);
    expect(isSameList(layout(make({ rows: [row('a', 'replayed'), row('b', 'already-there')] })))).toBe(false);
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
    expect(old.plan).toEqual({ steps: [[a]], dropped: [], messages: {}, answers: [] });
    expect(old.rows[0].message).toBeNull();
  });
});

describe('long branches', () => {
  // Oldest first: c1 … c20.
  const names = Array.from({ length: 20 }, (_, i) => `c${i + 1}`);
  const long = (outcome = (_: string) => 'replayed', extra = {}) => make({ rows: names.map((n) => row(n, outcome(n))), commitCount: 20, ...extra });
  const none = () => false;
  const lines = (items: { hash: string }[]) => items.map((i) => (isRun(i) ? `${i.hash}…${i.hashes.at(-1)}` : i.hash));
  const newest = ['c20', 'c19', 'c18', 'c17', 'c16', 'c15', 'c14', 'c13'];

  it('keeps the newest commits in view and shows the older run as one line on both sides', () => {
    const { before, after, joins } = foldRuns(layout(long()), none);
    expect(lines(before)).toEqual([...newest, 'c12…c1']);
    expect(lines(after)).toEqual(lines(before));
    expect(joins.at(-1)).toMatchObject({ hash: 'c12', from: 8, to: 8, outcome: 'replayed' });
    expect(joins).toHaveLength(9);
  });

  it('leaves a short branch, and a commit that has to stay, alone', () => {
    const short = make({ rows: names.slice(0, 16).map((n) => row(n, 'replayed')), commitCount: 16 });
    expect(foldRuns(layout(short), none).after).toHaveLength(16);
    // Two halves of at most eight are not long runs any more.
    expect(foldRuns(layout(long()), (h) => h === 'c6').after).toHaveLength(20);
    expect(lines(foldRuns(layout(long()), (h) => h === 'c12').after)).toEqual([...newest, 'c12', 'c11…c1']);
  });

  it('never hides a conflict, a changed commit or a move', () => {
    expect(foldRuns(layout(long((n) => (n === 'c6' ? 'conflict' : 'same'))), none).after).toHaveLength(20);
    const answered = long();
    answered.rows.find((r) => r.hash === 'c6')!.answered = [{ path: 'a', base: null, belowHash: null, commitHash: null, take: 'below', text: null }];
    expect(foldRuns(layout(answered), none).after).toHaveLength(20);
    const steps = names.map((n) => [n]);
    const moved = long(undefined, { steps: [steps[1], steps[0], ...steps.slice(2)] });
    expect(lines(foldRuns(layout(moved), none).after)).toEqual([...newest, 'c12…c3', 'c1', 'c2']);
    const folded = long(undefined, { steps: [['c1', 'c2'], ...steps.slice(2)] });
    const { before, after, joins } = foldRuns(layout(folded), none);
    expect(lines(before)).toEqual([...newest, 'c12…c3', 'c2', 'c1']);
    expect(lines(after)).toEqual([...newest, 'c12…c3', 'c1']);
    expect(joins.slice(-2).map((j) => [j.hash, j.from, j.to])).toEqual([['c1', 10, 9], ['c2', 9, 9]]);
  });

  it('says the least certain result of the commits in a line', () => {
    const last = (p: HistoryPreview) => foldRuns(layout(p), none).after.at(-1);
    expect(last(long(() => 'same'))).toMatchObject({ outcome: 'same' });
    expect(last(long((n) => (n === 'c1' ? 'same' : 'replayed')))).toMatchObject({ outcome: 'replayed' });
    expect(last(long((n) => (n === 'c12' ? 'unknown' : 'replayed')))).toMatchObject({ outcome: 'unknown' });
  });

  it('shows the branch as it is, whatever the plan and the result are', () => {
    const p = make({ rows: [row('a', 'already-there'), row('b', 'conflict'), row('c', 'dropped')], steps: [['b', 'a']] });
    expect(asItIs(p).after.map((r) => [r.hash, r.outcome])).toEqual([['c', 'same'], ['b', 'same'], ['a', 'same']]);
  });

  it('finds commits by the message they have now, or the start of their hash', () => {
    const p = make({ rows: [row('abc1', 'replayed', { subject: 'Sort', message: 'Sort\n\nBy name' }), row('def2', 'replayed', { subject: 'Filter' })], messages: [{ hash: 'def2', text: 'Search box' }] });
    const find = (q: string) => findCommits(p, textsOf(p, p.plan), q);
    expect(find('BY NAME')).toEqual(['abc1']);
    expect(find('def')).toEqual(['def2']);
    expect(find('search')).toEqual(['def2']);
    expect(find('filter')).toEqual([]);
    expect(find('s')).toEqual(['def2', 'abc1']);
    expect(find('  ')).toEqual([]);
  });
});
