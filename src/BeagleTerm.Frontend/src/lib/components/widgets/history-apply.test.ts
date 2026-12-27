import { describe, expect, it } from 'vitest';
import { extractApplied, leftText, yoursText, type Applied, type Refused } from './history-apply';

const [before, onTop, theirs] = ['a', 'b', 'c'].map((c) => c.repeat(40));
const done = { branch: 'feature', before, after: 'd'.repeat(40), restorePoint: 'refs/r/1', leftOut: theirs };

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
