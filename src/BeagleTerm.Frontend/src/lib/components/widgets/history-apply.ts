/** The words of Apply in the rebase preview: when it can be done, what it did, and why not. */
import { count, type HistoryPreview } from './git-history';

/** What the host did. `restorePoint` keeps the commits the branch had before. */
export interface Applied {
  branch: string;
  before: string;
  after: string;
  restorePoint: string;
  /** The last commit somebody made in the instant before git moved the branch. It is on no branch now. */
  leftOut: string | null;
  /** Files that git did not write, although it moved the branch, and what it said. */
  notWritten: string[];
  message: string | null;
  /** What to remember or forget could not be saved. */
  answersNotSaved: boolean;
  commitsBefore: number;
  commitsAfter: number;
}

/** `message` is what git said. */
export interface Refused { refusal: string; message: string | null }

export function extractApplied(value: Record<string, unknown>): Applied | Refused {
  const text = (key: string): string => (typeof value[key] === 'string' ? value[key] : '');
  const number = (key: string): number => (typeof value[key] === 'number' ? value[key] : 0);
  if (value.refusal || !text('restorePoint')) return { refusal: text('refusal') || 'failed', message: text('message') || null };
  return {
    branch: text('branch'), before: text('before'), after: text('after'), restorePoint: text('restorePoint'),
    leftOut: text('leftOut') || null,
    notWritten: Array.isArray(value.notWritten) ? value.notWritten.filter((f) => typeof f === 'string') : [],
    message: text('message') || null, answersNotSaved: value.answersNotSaved === true,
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
  return nothingNew(p) ? applyRefusalText('nothing-to-apply') : null;
}

/** What a click would do. */
export function applyHint(p: HistoryPreview): string {
  return p.fileCount === 0
    ? 'Nothing has been changed yet. Apply moves your branch and changes no file.'
    : `Nothing has been changed yet. Apply moves your branch, and git changes ${count(p.fileCount, 'file')} on disk. If your own uncommitted work is in the way, git stops before it changes anything.`;
}

export function applyRefusalText(refusal: string): string {
  switch (refusal) {
    case 'not-on-this-host-yet': return 'Apply does not work on this host yet. You can still use git for the rebase.';
    case 'no-branch': return 'You are not on a branch, so there is no branch to change.';
    case 'open-question': return 'A commit has a conflict, so this cannot be applied.';
    case 'git-refused': return 'git did not do it, and nothing was changed. It said:';
    case 'submodule-goes': return 'Nothing was changed: a submodule would go, and git can delete its folder with your work in it. Do this with git in a terminal. It is about:';
    case 'brings-back': return 'Nothing was changed: git would bring back what you deleted and did not commit. Commit that or restore it first:';
    case 'stopped-halfway': return 'git stopped while it changed files on disk. Your branch was not moved.';
    // From a session server older than this window.
    case 'changes-files': return 'This would change files on disk, which the session server of this host cannot do yet.';
    case 'nothing-to-apply': return 'Nothing to apply: your commits stay as they are.';
    case 'branch-moved': return 'Your branch has changed since this was worked out. Look at the new result, then apply it.';
    case 'base-moved': return 'The new base has changed since this was worked out. Look at the new result, then apply it.';
    case 'draft-changed': return 'This draft, or an answer it uses, was changed in another window. Look at the new result, then apply it.';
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

/** What became of the user's own work. */
export function yoursText(done: Applied): string {
  const lost = done.leftOut === null ? '' : `Something was committed at that very moment, and it is not on ${done.branch} now. To get it back: git cherry-pick ${done.before.slice(0, 10)}..${done.leftOut.slice(0, 10)}`;
  const wrong = done.notWritten.length === 0 ? '' : `But these files are not as the new version has them: ${done.notWritten.join(', ')}. Look at them before you commit. The folder of a submodule still has its earlier commit.${done.message ? ` git said: ${done.message}` : ''}`;
  return [wrong, lost].filter(Boolean).join(' ') || 'Your uncommitted changes are as you left them.';
}

export function appliedText(done: Applied, wentBack: boolean): string {
  return wentBack
    ? `${done.branch} is back on its earlier commits.`
    : `Applied to ${done.branch}: ${count(done.commitsBefore, 'commit')}${done.commitsBefore === done.commitsAfter ? '' : ` became ${done.commitsAfter}`}.${done.answersNotSaved ? ' But the change to your remembered answers could not be saved.' : ''}`;
}

