import { describe, it, expect } from 'vitest';
import { parseStashList, parseTags, parseReflog, refNameProblem, readStartOutcome, ConfirmGate } from './git-ops';

describe('reply parsing', () => {
  it('reads the stash list and drops rows with no index', () => {
    const list = parseStashList({ entries: [
      { index: 0, message: 'WIP on main: x', branch: 'main', date: '2026-11-25T00:00:00Z', hash: 'abc' },
      { message: 'no index' }, null
    ] });
    expect(list).toEqual([{ index: 0, message: 'WIP on main: x', branch: 'main', date: '2026-11-25T00:00:00Z', hash: 'abc' }]);
    expect(parseStashList(null)).toEqual([]);
  });

  it('reads tags, annotated or not', () => {
    const tags = parseTags({ tags: [{ name: 'v1', hash: 'a', isAnnotated: true, message: 'one' }, { name: '' }, { name: 'v0', hash: 'b' }] });
    expect(tags.map((t) => [t.name, t.isAnnotated, t.message])).toEqual([['v1', true, 'one'], ['v0', false, null]]);
  });

  it('reads the reflog and derives a short hash when the daemon gave none', () => {
    const log = parseReflog({ entries: [{ hash: '0123456789', action: 'commit', message: 'x', date: 'd' }] });
    expect(log[0]).toMatchObject({ shortHash: '0123456', action: 'commit', ref: null });
  });
});

describe('refNameProblem', () => {
  it.each(['feature/x', 'fix-1', 'v1.2.3', 'a/b/c'])('accepts %s', (n) => expect(refNameProblem(n)).toBeNull());
  it.each(['', ' ', 'has space', '-x', 'a..b', 'x.lock', 'a/', '/a', 'a//b', 'x.', '.hidden', 'a/.b', 'a~1', 'a^', 'a:b', 'q?', 'a*', 'a[b', 'a\\b', '@', 'a@{1}'])(
    'refuses %j', (n) => expect(refNameProblem(n)).not.toBeNull());
});

describe('readStartOutcome', () => {
  it('reads a clean finish', () => {
    expect(readStartOutcome('merge', 'feat', { success: true })).toEqual({ ok: true, conflicts: false, message: 'Merged feat' });
  });

  it('reads conflicts, whichever way the daemon says so', () => {
    expect(readStartOutcome('merge', 'feat', { success: false, hasConflicts: true, conflictedFiles: ['a', 'b'] }))
      .toMatchObject({ conflicts: true, message: 'Merging feat stopped on conflicts in 2 files' });
    expect(readStartOutcome('rebase', 'main', { success: false, hasConflicts: true })).toMatchObject({ conflicts: true });
  });

  it('passes on the daemon\'s allowlisted failure text', () => {
    expect(readStartOutcome('cherry-pick', 'abc1234', { success: false, error: 'Git command failed' }))
      .toEqual({ ok: false, conflicts: false, message: 'Git command failed' });
  });
});

describe('ConfirmGate', () => {
  it('runs on the second press of the same key within the window', () => {
    const gate = new ConfirmGate(1000);
    expect(gate.press('drop:0', 0)).toBe(false);
    expect(gate.isArmed('drop:0', 10)).toBe(true);
    expect(gate.press('drop:0', 500)).toBe(true);
    expect(gate.isArmed('drop:0', 501)).toBe(false);
  });

  it('a different key or a late press only re-arms', () => {
    const gate = new ConfirmGate(1000);
    gate.press('drop:0', 0);
    expect(gate.press('drop:1', 100)).toBe(false);
    expect(gate.press('drop:0', 200)).toBe(false);
    expect(gate.press('drop:0', 5000)).toBe(false);
  });
});
