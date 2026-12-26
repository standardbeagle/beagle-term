/** The words of Apply in the rebase preview: when it can be done, what it did, and why not. */
import { count, inPlace, type HistoryPreview, type Recovered } from './git-history';

/** What the host did. `restorePoint` keeps the commits the branch had before. */
export interface Applied {
  branch: string;
  before: string;
  after: string;
  restorePoint: string;
  commitsBefore: number;
  commitsAfter: number;
  /** What is staged was changed meanwhile, so it was left alone and still belongs to the earlier commits. */
  indexLeft: boolean;
}

export function extractApplied(value: Record<string, unknown>): Applied | { refusal: string; file: string | null } {
  const text = (key: string): string => (typeof value[key] === 'string' ? value[key] : '');
  const number = (key: string): number => (typeof value[key] === 'number' ? value[key] : 0);
  if (value.refusal || !text('restorePoint')) return { refusal: text('refusal') || 'failed', file: text('file') || null };
  return {
    branch: text('branch'), before: text('before'), after: text('after'), restorePoint: text('restorePoint'),
    commitsBefore: number('commitsBefore'), commitsAfter: number('commitsAfter'),
    indexLeft: value.indexLeft === true,
  };
}

/** The way that is left. A typed rebase has no check for ignored files, which Rebase onto has. */
const OTHER_WAY = 'To rebase without your edits, use “Rebase onto” in the Branches tab. A typed git rebase replaces ignored files that are in its way without asking.';

/** Why no file can be changed here, for Apply and for going back. */
export function noFilesText(refusal: string | null): string {
  switch (refusal) {
    case 'untested-disk': return 'BeagleTerm changes no files here, because it has not been tested on this kind of disk, for example a Windows or network disk.';
    case 'two-disks': return 'BeagleTerm cannot change files here, because this folder is on another disk or mount than its git folder.';
    default: return 'BeagleTerm cannot change files here now.';
  }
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
  if (p.files === null) return applyRefusalText('open-question');
  if (p.fileCount > 0 && !p.canChangeFiles) {
    const why = `This would change ${count(p.fileCount, 'file')} on disk. ${noFilesText(p.filesRefusal)}`;
    return p.newOnBase > 0 && !inPlace(p)
      ? `${why} To only tidy up your commits, choose “Where it started”. ${OTHER_WAY}`
      : `${why} ${OTHER_WAY}`;
  }
  return nothingNew(p) ? applyRefusalText('nothing-to-apply') : null;
}

/** What a click would do. */
export function applyHint(p: HistoryPreview): string {
  return p.fileCount === 0
    ? 'Nothing has been changed yet. Apply moves your branch and changes no file.'
    : `Nothing has been changed yet. Apply moves your branch and changes ${count(p.fileCount, 'file')} on disk. If one of them has uncommitted changes, it stops first.`;
}

/** Why it was refused, with the file that stopped it when the host named one. */
export function refusedText(reply: { refusal: string; file: string | null }, words = applyRefusalText): string {
  return words(reply.refusal) + (reply.file ? ` The file: ${reply.file}` : '');
}

export function applyRefusalText(refusal: string): string {
  switch (refusal) {
    case 'not-on-this-host-yet': return 'Apply does not work on this host yet. You can still use git for the rebase.';
    case 'no-branch': return 'You are not on a branch, so there is no branch to change.';
    case 'open-question': return 'A commit has a conflict, so this cannot be applied.';
    case 'changes-files': case 'untested-disk': case 'two-disks': return `This would change files on disk. ${noFilesText(refusal)}`;
    case 'nothing-to-apply': return 'Nothing to apply: your commits stay as they are.';
    case 'branch-moved': return 'Your branch has changed since this was worked out. Look at the new result, then apply it.';
    case 'base-moved': return 'The new base has changed since this was worked out. Look at the new result, then apply it.';
    case 'draft-changed': return 'This draft was changed in another window. Look at the new result, then apply it.';
    case 'in-progress': return 'A merge, rebase, cherry-pick or revert is in progress. Finish or abort it first.';
    case 'other-worktree': return 'This branch is also open in another worktree.';
    case 'no-identity': return 'git does not know your name and email address on this host. Set user.name and user.email first.';
    case 'signing-failed': return 'git could not sign the new commits.';
    case 'hook-refused': return 'A git hook of this repository refused it.';
    case 'cannot-keep': return `A commit has text or a date that Apply cannot keep exactly. ${OTHER_WAY}`;
    case 'outcome-unknown': return 'git did not say whether it was applied. Look below at where your branch is now. Your earlier commits are kept as a restore point.';
    case 'apply-running': return 'Another Apply is running in this repository. Try again when it is done.';
    case 'unfinished-apply': return 'An earlier Apply stopped halfway and has to be finished first. Refresh the rebase preview to do that.';
    case 'git-busy': return 'git is working in this folder, or left its index.lock behind. Nothing was changed.';
    case 'file-in-the-way': return 'A file on disk has changes that are not committed, and it would have to be replaced. Commit or stash them first.';
    case 'staged-in-the-way': return 'A file that would change has staged changes. Commit or unstage them first.';
    case 'saved-meanwhile': return 'Apply stopped, and your branch was not moved. A file was saved meanwhile, on top of its new version, so it was left alone and can hold text of the new commits. Look at git diff before you commit.';
    case 'files-left': return 'Something else was checked out while Apply ran, so it stopped. Your branch was not moved, but some new files can still be on disk. See git status. The earlier files are kept with the restore point.';
    case 'lock-taken': return 'Another program changed git’s index while Apply ran, so Apply stopped. Your branch was not moved.';
    case 'cannot-do-files': return `Apply cannot change these files, for example because of a submodule, .gitattributes, a sparse checkout, or a folder that is another disk. ${OTHER_WAY}`;
    case 'no-restore-point': return 'The earlier commits have no restore point any more.';
    default: return 'git could not do it.';
  }
}

/** Recovery could not end, so it is tried again with every look. */
export const isPending = (r: Recovered): boolean => ['busy', 'refs-refused', 'worktree-broken', 'untested-disk'].includes(r.outcome);

/** What became of an Apply that stopped halfway, for example because its process was killed. */
export function recoveredText(r: Recovered): string {
  const branch = r.branch ?? 'Your branch';
  const more = r.saved.length > 5 ? ` and ${count(r.saved.length - 5, 'more file')}` : '';
  const saved = r.saved.length
    ? ` Not as before: ${r.saved.slice(0, 5).join(', ')}${more}. Something was saved there since, so it was left alone and can hold text of the new commits. Look at git diff before you commit.`
    : '';
  const kept = r.kept ? ` Copies of files that could not go back are in ${r.kept}.` : '';
  switch (r.outcome) {
    case 'went-back': return `An Apply stopped halfway. It was undone: ${branch} and your ${saved ? 'other ' : ''}files are as they were before.${saved}${kept}`;
    case 'finished': return `An Apply stopped halfway, after ${branch} had moved. It is finished now.`;
    case 'finished-index-left': return `An Apply stopped halfway, after ${branch} had moved. What is staged was changed since, so it was left alone and can still show the old files. Look at git status before you commit.`;
    case 'busy': return r.detail
      ? `An Apply stopped halfway, and ${r.detail} could not be put back yet. Refresh to try again.`
      : 'An Apply is still running, or one stopped halfway and git is busy here. Refresh to look again.';
    case 'refs-refused': return `An Apply stopped halfway, and git does not let BeagleTerm finish it: ${r.detail ?? 'it gave no reason'}. If no git is running, a left-over lock file can be the cause.`;
    case 'worktree-broken': return `An Apply stopped halfway in ${r.detail ?? 'another worktree'}, which git no longer knows. Run git worktree repair there, then refresh.`;
    case 'untested-disk': return `An Apply stopped halfway in this repository, which is now on a kind of disk where BeagleTerm changes no files. Nothing was touched. Files it had set aside are in ${r.detail ?? 'the folder beagle-apply of the git folder'}.`;
    case 'unreadable': return 'An Apply stopped halfway, and its record is damaged, so BeagleTerm cannot tell how far it got. No file was changed now. Look at git status and at the Restore points tab.'
      + (r.kept ? ` Files it had set aside are kept in ${r.kept}.` : '');
    default: return (r.detail
      ? `An Apply stopped halfway in ${r.detail}, which is not there now.`
      : 'An Apply stopped halfway, and something else was checked out or committed since. That was left alone.')
      + (r.kept ? ` The earlier files are kept in ${r.kept}.` : '');
  }
}

export function appliedText(done: Applied, wentBack: boolean): string {
  return wentBack
    ? `${done.branch} is back on its earlier commits.`
    : `Applied to ${done.branch}: ${count(done.commitsBefore, 'commit')}${done.commitsBefore === done.commitsAfter ? '' : ` became ${done.commitsAfter}`}.`;
}

/** What became of the user's own work, and what the way back does to `files` files. */
export function filesText(done: Applied, wentBack = false, files = 0): string {
  const back = files > 0 ? ` ${wentBack ? 'Applying it again' : 'Going back'} changes ${count(files, 'file')} on disk.` : '';
  return (done.indexLeft
    ? 'What is staged was changed meanwhile, so it was left alone and can still show the earlier files. Look at git status before you commit.'
    : 'Your uncommitted changes are as you left them.') + back;
}

