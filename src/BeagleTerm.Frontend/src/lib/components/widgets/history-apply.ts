/** The words of Apply in the rebase preview: when it can be done, what it did, and why not. */
import { count, inPlace, type HistoryPreview } from './git-history';

/** What the host did. `restorePoint` keeps the commits the branch had before. */
export interface Applied {
  branch: string;
  before: string;
  after: string;
  restorePoint: string;
  commitsBefore: number;
  commitsAfter: number;
}

export function extractApplied(value: Record<string, unknown>): Applied | { refusal: string } {
  const text = (key: string): string => (typeof value[key] === 'string' ? value[key] : '');
  const number = (key: string): number => (typeof value[key] === 'number' ? value[key] : 0);
  if (value.refusal || !text('restorePoint')) return { refusal: text('refusal') || 'failed' };
  return {
    branch: text('branch'), before: text('before'), after: text('after'), restorePoint: text('restorePoint'),
    commitsBefore: number('commitsBefore'), commitsAfter: number('commitsAfter'),
  };
}

const nothingNew = (p: HistoryPreview): boolean => p.rows.every((r) => r.outcome === 'same');

export function applyLabel(p: HistoryPreview, after: number): string {
  if (nothingNew(p)) return 'Apply';
  return `Apply: ${p.commitCount === after ? count(after, 'commit') : `${count(p.commitCount, 'commit becomes', 'commits become')} ${after}`}`;
}

/** Why the result on screen cannot be applied, or null when it can. */
export function blockedText(p: HistoryPreview): string | null {
  if (!p.canApply) return applyRefusalText('not-on-this-host-yet');
  if (!p.branch) return applyRefusalText('no-branch');
  if (p.rows.some((r) => r.questions.some((q) => q.canAnswer))) return 'A commit has a conflict. Choose the commit to answer it, then this can be applied.';
  if (p.files === null || p.rows.some((r) => r.outcome === 'conflict')) return applyRefusalText('open-question');
  if (p.fileCount > 0) {
    const why = `This would change ${count(p.fileCount, 'file')} on disk, which Apply cannot do yet.`;
    return p.newOnBase > 0 && !inPlace(p)
      ? `${why} To only tidy up your commits, choose “Where it started”.`
      : why;
  }
  return nothingNew(p) ? applyRefusalText('nothing-to-apply') : null;
}

export function applyRefusalText(refusal: string): string {
  switch (refusal) {
    case 'not-on-this-host-yet': return 'Apply does not work on this host yet. You can still use git for the rebase.';
    case 'no-branch': return 'You are not on a branch, so there is no branch to change.';
    case 'open-question': return 'A commit has a conflict, so this cannot be applied.';
    case 'changes-files': return 'This would change files on disk, which Apply cannot do yet.';
    case 'nothing-to-apply': return 'Nothing to apply: your commits stay as they are.';
    case 'branch-moved': return 'Your branch has changed since this was worked out. Look at the new result, then apply it.';
    case 'base-moved': return 'The new base has changed since this was worked out. Look at the new result, then apply it.';
    case 'draft-changed': return 'This draft was changed in another window. Look at the new result, then apply it.';
    case 'in-progress': return 'A merge, rebase, cherry-pick or revert is in progress. Finish or abort it first.';
    case 'other-worktree': return 'This branch is also open in another worktree.';
    case 'no-identity': return 'git does not know your name and email address on this host. Set user.name and user.email first.';
    case 'signing-failed': return 'git could not sign the new commits.';
    case 'hook-refused': return 'A git hook of this repository refused it.';
    case 'cannot-keep': return 'A commit has text or a date that Apply cannot keep exactly. Use git rebase for this branch.';
    case 'outcome-unknown': return 'git did not say whether it was applied. Look below at where your branch is now. Your earlier commits are kept as a restore point.';
    case 'no-restore-point': return 'The earlier commits have no restore point any more.';
    default: return 'git could not do it.';
  }
}

export function appliedText(done: Applied, wentBack: boolean): string {
  return wentBack
    ? `${done.branch} is back on its earlier commits.`
    : `Applied to ${done.branch}: ${count(done.commitsBefore, 'commit')}${done.commitsBefore === done.commitsAfter ? '' : ` became ${done.commitsAfter}`}.`;
}

