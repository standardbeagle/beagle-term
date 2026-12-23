import { describe, it, expect } from 'vitest';
import { conflictSides, extractMergeState } from './git-conflict';

const rebasing = (rebase: Record<string, unknown> | null) => extractMergeState({ isRebasing: true, rebase });

describe('conflictSides', () => {
  it('names a rebase by the branch moved onto and the commit being moved', () => {
    const sides = conflictSides(rebasing({
      currentStep: 1, currentCommit: '2222222aaaa', currentSubject: 'second',
      ontoCommit: '0000000bbbb', ontoSubject: 'main change', ontoName: 'main',
    }));
    expect(sides.ours).toEqual({ name: 'main', detail: '0000000 "main change"' });
    expect(sides.theirs).toEqual({ name: 'your commit', detail: '2222222 "second"' });
  });

  it('does not invent a branch or a subject an older host did not send', () => {
    expect(conflictSides(rebasing({ currentStep: 1, currentCommit: '2222222aaaa', ontoCommit: '0000000bbbb' }))).toEqual({
      ours: { name: 'the new base', detail: '0000000' },
      theirs: { name: 'your commit', detail: '2222222' },
    });
    expect(conflictSides(rebasing(null))).toEqual({
      ours: { name: 'the new base', detail: '' },
      theirs: { name: 'your commit', detail: '' },
    });
  });

  it('in a merge the first side is the branch you are on', () => {
    const sides = conflictSides(extractMergeState({ isMerging: true }));
    expect([sides.ours.name, sides.theirs.name]).toEqual(['your branch', 'the merged branch']);
  });
});

it('a plan line written as "pick <hash> # <subject>" keeps only the subject', () => {
  const state = rebasing({ done: [{ action: 'pick', hash: '1', subject: '# topic one' }], todo: [{ action: 'pick', hash: '2', subject: 'fix #12' }] });
  expect(state.rebase?.done[0].subject).toBe('topic one');
  expect(state.rebase?.todo[0].subject).toBe('fix #12');
});
