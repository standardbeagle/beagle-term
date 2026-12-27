/** The words of Apply in the rebase preview: when it can be done, what it did, and why not. */
import { count, type HistoryPreview, type StackBranch } from './git-history';

/** What the host did. `restorePoint` keeps the commits the branch had before. */
export interface Applied {
  branch: string;
  before: string;
  after: string;
  restorePoint: string;
  /** The branches that moved along, each with where it is now. */
  stack: { name: string; after: string }[];
  /** Branches that were to move along and stayed. */
  notMoved: string[];
  /** The last commit somebody made in the instant before git moved the branch. It is on no branch now. */
  leftOut: string | null;
  /** What it was made on top of, when that is not `before`. */
  leftOutAfter: string | null;
  /** git could not say whether it has written every file. */
  notChecked: boolean;
  /** Files that git did not write, although it moved the branch, and what it said. */
  notWritten: string[];
  message: string | null;
  /** The commit that only holds changed files, when it is still on the branch. */
  stillOnTop: string | null;
  /** The changed files are staged now: git could not put its index back. */
  stillStaged: boolean;
  /** What to remember or forget could not be saved. */
  answersNotSaved: boolean;
  commitsBefore: number;
  commitsAfter: number;
}

/** `message` is what git said. */
export interface Refused { refusal: string; message: string | null; stillOnTop: string | null; stillStaged: boolean; takenAlong: string[] }

export function extractApplied(value: Record<string, unknown>): Applied | Refused {
  const text = (key: string): string => (typeof value[key] === 'string' ? value[key] : '');
  const names = (key: string): string[] => (Array.isArray(value[key]) ? value[key].filter((n) => typeof n === 'string') : []);
  const number = (key: string): number => (typeof value[key] === 'number' ? value[key] : 0);
  if (value.refusal || !text('restorePoint')) return { refusal: text('refusal') || 'failed', message: text('message') || null, stillOnTop: text('stillOnTop') || null, stillStaged: value.stillStaged === true, takenAlong: names('takenAlong') };
  return {
    branch: text('branch'), before: text('before'), after: text('after'), restorePoint: text('restorePoint'),
    stack: Array.isArray(value.stack)
      ? value.stack.filter((b) => typeof b?.name === 'string' && typeof b.after === 'string').map((b) => ({ name: b.name, after: b.after })) : [],
    notMoved: Array.isArray(value.notMoved) ? value.notMoved.filter((n) => typeof n === 'string') : [],
    leftOut: text('leftOut') || null, leftOutAfter: text('leftOutAfter') || null, stillStaged: value.stillStaged === true,
    notChecked: value.notChecked === true,
    notWritten: Array.isArray(value.notWritten) ? value.notWritten.filter((f) => typeof f === 'string') : [],
    message: text('message') || null, stillOnTop: text('stillOnTop') || null, answersNotSaved: value.answersNotSaved === true,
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

/** What becomes of another branch of the stack. */
export function stackText(b: StackBranch, moves: boolean): string {
  if (b.elsewhere) return 'stays on its earlier commits, because it is open in another worktree';
  if (!moves) return 'stays on its earlier commits';
  const more = [
    b.at === null ? 'nothing is left of its commits' : '',
    b.gains ? `gets ${count(b.gains, 'commit')} it does not have now` : '',
    b.loses ? `no longer has ${count(b.loses, 'commit')} it has now` : '',
  ].filter(Boolean).join(', ');
  return `moves along${more ? `: ${more}` : ''}`;
}

/** What a click would do. */
export function applyHint(p: HistoryPreview): string {
  const put = p.uncommitted === null ? [] : p.openFiles.filter((f) => f.into && !f.problem && !p.plan.dropped.includes(f.into));
  const inPart = put.filter((f) => f.parts && !f.all);
  const files = put.length - inPart.length;
  const what = [files ? count(files, 'changed file') : '', inPart.length ? `the chosen changes of ${count(inPart.length, 'file')}` : ''].filter(Boolean).join(' and ');
  const inTheWay = inPart.filter((f) => p.files?.some((c) => c.path === f.path)).map((f) => f.path);
  const own = !what ? '' : inTheWay.length
    ? ` But the new version has more changes in ${inTheWay.join(', ')}, where the rest of your work is not committed. So Apply will stop before it changes anything. Commit the rest first, or put the whole file in.`
    : ` ${what[0].toUpperCase()}${what.slice(1)} ${put.length === 1 && files ? 'becomes' : 'become'} part of your commits. Go back makes ${put.length === 1 && files ? 'it' : 'them'} uncommitted again.`;
  return own ? applyHint({ ...p, uncommitted: null }) + own : p.fileCount === 0
    ? 'Nothing has been changed yet. Apply moves your branch and changes no file.'
    : `Nothing has been changed yet. Apply moves your branch, and git changes ${count(p.fileCount, 'file')} on disk. If your own uncommitted work is in the way, git stops before it changes anything.`;
}

export function applyRefusalText(refusal: string): string {
  switch (refusal) {
    // From an older session server only.
    case 'not-on-this-host-yet': return 'The BeagleTerm session server on this host is too old to change the branch here. Update it, or use git for the rebase.';
    case 'no-branch': return 'You are not on a branch, so there is no branch to change.';
    case 'open-question': return 'A commit has a conflict, so this cannot be applied.';
    case 'git-refused': return 'git did not do it, and nothing was changed. It said:';
    case 'submodule-goes': return 'Nothing was changed: a submodule would go, and git can delete its folder with your work in it. Do this with git in a terminal. It is about:';
    case 'brings-back': return 'Nothing was changed: git would bring back what you deleted and did not commit. Commit that or restore it first:';
    case 'path-too-long': return 'Nothing was changed: a path is too long for git on Windows. Set core.longpaths to true, or put the repository in a shorter folder. It is about:';
    case 'case-clash': return 'Nothing was changed: these names differ only in upper and lower case, or in how an accent is stored, from another file or folder, and this disk can keep only one of the two. Rename one of them first:';
    case 'branch-case': return 'Nothing was changed: you checked out this branch under a name with other upper or lower case. Run git checkout with its own name first:';
    case 'stopped-halfway': return 'git stopped while it changed files on disk. Your branch was not moved.';
    // From a session server older than this window.
    case 'changes-files': return 'This would change files on disk, which the session server of this host cannot do yet.';
    case 'nothing-to-apply': return 'Nothing to apply: your commits stay as they are.';
    case 'branch-moved': return 'Your branch has changed since this was worked out. Look at the new result, then apply it.';
    case 'base-moved': return 'The new base has changed since this was worked out. Look at the new result, then apply it.';
    case 'draft-changed': return 'This draft, or an answer it uses, was changed in another window. Look at the new result, then apply it.';
    case 'files-changed': return 'Nothing was changed: a file that goes into a commit was saved or staged since this was worked out. Look at what it is now, then try again.';
    case 'staged-in-part': return 'Nothing was changed: going back would lose something of these files, such as a version that is only staged. Commit them, or stage them as they are now, then try again:';
    case 'filter-changes': return 'Nothing was changed: git would write these files anew, and a filter or the ident setting of this repository makes them different from what you have on disk. Leave them uncommitted:';
    case 'rest-in-the-way': return 'Nothing was changed: only some changes of these files go into a commit, and git would have to write the files, where the rest is not committed. Commit the rest first, or put the whole file in:';
    case 'in-progress': return 'A merge, rebase, cherry-pick or revert is in progress. Finish or abort it first.';
    case 'other-worktree': return 'This branch is also open in another worktree.';
    case 'stack-changed': return 'Nothing was changed: another branch that was to move along has moved, is gone, or is open in a worktree. Look at the new result, then try again. It is about:';
    case 'stack-halfway': return 'git was stopped while it moved the branches. Yours did not move, but these did. Restore points keep where they were:';
    case 'no-identity': return 'git does not know your name and email address on this host. Set user.name and user.email first.';
    case 'signing-failed': return 'git could not sign the new commits.';
    case 'hook-refused': return 'A git hook of this repository refused it.';
    case 'cannot-keep': return 'A commit has text or a date that Apply cannot keep exactly. Use git rebase for this branch.';
    case 'outcome-unknown': return 'git did not say whether it was applied. Look below at where your branch is now. Your earlier commits are kept as a restore point.';
    case 'no-restore-point': return 'The earlier commits have no restore point any more.';
    default: return 'git could not do it.';
  }
}

/** The files are safe, but their commit is one the user did not make. */
export const onTopText = (commit: string): string =>
  `Your changed files are safe, on disk and in the commit ${commit.slice(0, 10)} (“Not committed: …”), which is still on your branch.`;

const STAGED_TEXT = 'Your changed files are staged now, because git could not put its index back. Their text is as it was.';

/** What a refusal left behind, if anything. */
export const leftText = (r: Refused): string => [
  r.stillOnTop ? onTopText(r.stillOnTop) : '', r.stillStaged ? STAGED_TEXT : '',
  r.takenAlong.length ? `A commit made at that very moment also has your change to ${r.takenAlong.join(', ')}, which was staged just then.` : '',
].filter(Boolean).join(' ');

/** What became of the user's own work. */
export function yoursText(done: Applied): string {
  const lost = done.leftOut === null ? '' : `Something was committed at that very moment, and it is not on ${done.branch} now. To get it back: git cherry-pick ${(done.leftOutAfter ?? done.before).slice(0, 10)}..${done.leftOut.slice(0, 10)}`;
  const wrong = done.notWritten.length === 0 ? '' : `But these files are not as the new version has them: ${done.notWritten.join(', ')}. Look at them before you commit. The folder of a submodule still has its earlier commit.${done.message ? ` git said: ${done.message}` : ''}`;
  const stayed = done.notMoved.length === 0 ? '' : `These branches did not move along, because somebody changed or opened them at that moment, or git was stopped: ${done.notMoved.join(', ')}. See where they are before you go on.`;
  const unsure = done.notChecked ? 'git could not say whether it has written every file. Look at git status before you go on.' : '';
  const onTop = done.stillOnTop ? onTopText(done.stillOnTop) : '';
  const staged = done.stillStaged ? STAGED_TEXT : '';
  return [wrong, unsure, stayed, lost, onTop, staged].filter(Boolean).join(' ') || 'Your uncommitted changes are as you left them.';
}

export function appliedText(done: Applied, wentBack: boolean): string {
  const along = done.stack.length === 0 ? '' : ` ${done.stack.map((b) => b.name).join(', ')} moved along.`;
  return wentBack
    ? `${done.branch} is back on its earlier commits.${along}`
    : `Applied to ${done.branch}: ${count(done.commitsBefore, 'commit')}${done.commitsBefore === done.commitsAfter ? '' : ` became ${done.commitsAfter}`}.${done.answersNotSaved ? ' But the change to your remembered answers could not be saved.' : ''}${along}`;
}

