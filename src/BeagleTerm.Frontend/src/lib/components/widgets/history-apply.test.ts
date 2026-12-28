import { describe, expect, it } from 'vitest';
import { extractHistory } from './git-history';
import { applyHint, extractApplied, leftText, yoursText, type Applied, type Refused } from './history-apply';

const [before, onTop, theirs] = ['a', 'b', 'c'].map((c) => c.repeat(40));
const done = { branch: 'feature', before, after: 'd'.repeat(40), restorePoint: 'refs/r/1', leftOut: theirs };

describe('what a click would do', () => {
  const [into, diff] = ['e'.repeat(40), 't1..t2'];
  const hint = (more: Record<string, unknown>) => applyHint(extractHistory({
    rows: [{ hash: into }], steps: [[into]], uncommitted: 'tree',
    openFiles: [{ status: 'M', path: 'a.ts', into, parts: [0], diff }, { status: 'M', path: 'b.ts', into }], ...more,
  })!);

  it('names the files, and those of which only some changes go in', () => {
    expect(hint({})).toContain('1 changed file and the chosen changes of 1 file become part of your commits.');
  });

  it('says beforehand that the rest of a file is in the way', () => {
    expect(hint({ files: [{ status: 'M', path: 'a.ts' }], fileCount: 1 })).toContain('more changes in a.ts, where the rest of your work is not committed. So Apply will stop');
    expect(hint({ files: [{ status: 'M', path: 'b.ts' }], fileCount: 1 })).not.toContain('Apply will stop');
  });
});

describe('what became of the changed files', () => {
  it('gives the range of a lost commit without the one that held the files', () => {
    expect(yoursText(extractApplied(done) as Applied)).toContain(`git cherry-pick ${before.slice(0, 10)}..${theirs.slice(0, 10)}`);
    expect(yoursText(extractApplied({ ...done, leftOutAfter: onTop }) as Applied)).toContain(`git cherry-pick ${onTop.slice(0, 10)}..${theirs.slice(0, 10)}`);
  });

  it('says what a refusal left behind, and nothing when that is nothing', () => {
    const left = (value: Record<string, unknown>) => leftText(extractApplied({ refusal: 'branch-moved', ...value }) as Refused);
    expect(left({})).toBe('');
    expect(left({ stillStaged: true })).toContain('are staged now');
    expect(left({ stillOnTop: onTop })).toContain(onTop.slice(0, 10));
    expect(left({ takenAlong: ['a.ts', 1] })).toContain('your change to a.ts,');
  });
});
