/** The restore points of a repository: the commits a branch had before each Apply (HistoryApply.svelte). */
import { count } from './git-history';
import { applyRefusalText, noFilesText } from './history-apply';

export interface RestorePoint {
  name: string;
  branch: string;
  hash: string;
  subject: string;
  made: string | null;
  /** Commits on none of this repository's branches and tags, or null when the host could not tell. */
  onlyHere: number | null;
  sameFiles: boolean;
  /** Commits that would leave the branch by going back, or null when the host could not tell. */
  leaving: number | null;
  /** git cannot read the commit. */
  broken: boolean;
  /** The folder on the host with copies of files that were put away, or null. */
  kept: string | null;
  /** Files whose copy was written to after it was put away, so that text is only there. */
  writtenSince: string[];
}

export interface RestorePoints {
  branch: string | null;
  head: string | null;
  canGoBack: boolean;
  /** Also when the files differ. */
  canChangeFiles: boolean;
  filesRefusal: string | null;
  inProgress: boolean;
  total: number;
  points: RestorePoint[];
}

/** Null when the host could not read them, which is not the same as having none. */
export function parseRestorePoints(reply: unknown): RestorePoints | null {
  const r = (reply ?? {}) as Record<string, unknown>;
  if (r.refusal || !Array.isArray(r.points)) return null;
  const text = (v: unknown): string | null => (typeof v === 'string' && v ? v : null);
  const points = (r.points as Record<string, unknown>[])
    .filter((p) => text(p?.name) && text(p.branch) && text(p.hash))
    .map((p) => ({
      name: p.name as string, branch: p.branch as string, hash: p.hash as string,
      subject: text(p.subject) ?? '', made: text(p.made),
      onlyHere: typeof p.onlyHere === 'number' ? p.onlyHere : null, sameFiles: p.sameFiles === true,
      leaving: typeof p.leaving === 'number' ? p.leaving : null, broken: p.broken === true, kept: text(p.kept),
      writtenSince: Array.isArray(p.writtenSince) ? p.writtenSince.filter((f): f is string => typeof f === 'string') : [],
    }));
  return {
    branch: text(r.branch), head: text(r.head), canGoBack: r.canGoBack === true, canChangeFiles: r.canChangeFiles === true,
    filesRefusal: text(r.filesRefusal), inProgress: r.inProgress === true,
    total: typeof r.total === 'number' ? r.total : points.length, points,
  };
}

/** Why the branch cannot be put back on this one now, or null when it can. */
export function goBackBlocked(list: RestorePoints, point: RestorePoint): string | null {
  if (point.broken) return 'git cannot read these commits: this repository is damaged.';
  if (!list.canGoBack) return 'Going back does not work on this host yet.';
  if (list.inProgress) return applyRefusalText('in-progress');
  if (list.branch !== point.branch || !list.head) return `You are not on ${point.branch} now.`;
  if (list.head === point.hash) return `${point.branch} is on these commits now.`;
  return point.sameFiles || list.canChangeFiles ? null : changesFiles(list.filesRefusal);
}

const changesFiles = (refusal: string | null): string => `Going back would change files on disk. ${noFilesText(refusal)}`;

/** What to confirm before going back. */
export function goBackHint(point: RestorePoint): string {
  const leaving = point.leaving === null ? 'The commits it has now' : count(point.leaving, 'commit');
  // It can be ahead of the branch, after an earlier way back.
  const what = point.leaving === 0 ? `No commit leaves ${point.branch}. A new restore point keeps where it is now.`
    : `${leaving} will leave ${point.branch}. A new restore point keeps ${point.leaving === 1 ? 'it' : 'them'}.`;
  const files = point.sameFiles ? '' : ' Files on disk change to that version. If one of them has uncommitted changes, it stops first.';
  return what + files;
}

export function goBackRefusalText(refusal: string): string {
  switch (refusal) {
    case 'changes-files': case 'untested-disk': case 'two-disks': return changesFiles(refusal);
    case 'branch-moved': return 'Nothing was changed: the branch has moved since this list was read. The list is up to date again now.';
    case 'nothing-to-apply': return 'The branch is on these commits already.';
    case 'no-restore-point': return 'Nothing was changed: this restore point is gone.';
    case 'outcome-unknown':
      return 'git did not say whether it moved the branch. See in the Log tab where the branch is before you try again. Where it was is kept as a restore point.';
    case 'cannot-do-files':
      return 'BeagleTerm cannot change these files, for example because of a submodule, .gitattributes, a sparse checkout, or a folder that is another disk. Nothing was changed.';
    case 'lock-taken': return 'Another program changed git’s index meanwhile, so this stopped. The branch was not moved.';
    case 'saved-meanwhile':
      return 'This stopped, and the branch was not moved. A file was saved meanwhile, on top of its other version, so it was left alone and can hold text of both. Look at git diff before you commit.';
    case 'files-left':
      return 'Something else was checked out meanwhile, so this stopped. The branch was not moved, but some files of the earlier commits can still be on disk. See git status. Copies of the files that were there are kept with the restore point.';
    default: return applyRefusalText(refusal);
  }
}

export function keptText(point: RestorePoint): string {
  const since = point.writtenSince.length;
  const files = since ? `${count(since, 'kept copy was', 'kept copies were')} changed later` : point.kept ? 'copies of files kept' : '';
  return [commitsText(point), files].filter(Boolean).join(', ');
}

function commitsText(point: RestorePoint): string {
  if (point.onlyHere === null) return '';
  return point.onlyHere > 0 ? `${count(point.onlyHere, 'commit')} on no branch or tag here` : 'also on a branch or tag here';
}

/** What to confirm before deleting. */
export function deleteHint(point: RestorePoint): string {
  const copies = point.kept ? ` The copies of files in ${point.kept} are deleted too. They can hold changes that are nowhere else.` : '';
  const since = point.writtenSince.length ? ` A program went on writing to these copies: ${point.writtenSince.join(', ')}.` : '';
  return commitsHint(point) + copies + since;
}

function commitsHint(point: RestorePoint): string {
  if (point.onlyHere === null) return 'Once deleted, git can remove commits that are on no branch or tag here for good.';
  return point.onlyHere > 0
    ? `${count(point.onlyHere, 'commit is', 'commits are')} on no branch or tag here. Once deleted, git can remove ${point.onlyHere === 1 ? 'it' : 'them'} from this repository for good.`
    : 'Every commit is also on a branch or tag here.';
}
