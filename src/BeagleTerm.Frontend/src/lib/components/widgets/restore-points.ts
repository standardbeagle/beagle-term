/** The restore points of a repository: the commits a branch had before each Apply (HistoryApply.svelte). */
import { count } from './git-history';
import { applyRefusalText } from './history-apply';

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
  /** The other branches of the same Apply that go back along, each with the commit it is on now. */
  with: { name: string; from: string }[];
  /** git cannot read the commit. */
  broken: boolean;
}

export interface RestorePoints {
  branch: string | null;
  head: string | null;
  canGoBack: boolean;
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
      leaving: typeof p.leaving === 'number' ? p.leaving : null, broken: p.broken === true,
      with: (Array.isArray(p.with) ? p.with : []).filter((b) => text(b?.name) && text(b.from)).map((b) => ({ name: b.name as string, from: b.from as string })),
    }));
  return {
    branch: text(r.branch), head: text(r.head), canGoBack: r.canGoBack === true, inProgress: r.inProgress === true,
    total: typeof r.total === 'number' ? r.total : points.length, points,
  };
}

/** Why the branch cannot be put back on this one now, or null when it can. */
export function goBackBlocked(list: RestorePoints, point: RestorePoint): string | null {
  if (point.broken) return 'git cannot read these commits: this repository is damaged.';
  if (!list.canGoBack) return 'The BeagleTerm session server on this host is too old to go back. Update it first.';
  if (list.inProgress) return applyRefusalText('in-progress');
  if (list.branch !== point.branch || !list.head) return `You are not on ${point.branch} now.`;
  if (list.head === point.hash) return `${point.branch} is on these commits now.`;
  return null;
}

/** What to confirm before going back. */
export function goBackHint(point: RestorePoint): string {
  const files = point.sameFiles ? '' : ' git changes the files on disk to that version. If your own uncommitted work is in the way, git stops before it changes anything.';
  const along = point.with.length ? ` ${point.with.map((b) => b.name).join(', ')} ${point.with.length === 1 ? 'goes' : 'go'} back too.` : '';
  // It can be ahead of the branch, after an earlier way back.
  if (point.leaving === 0) return `No commit leaves ${point.branch}. A new restore point keeps where it is now.${along}${files}`;
  const leaving = point.leaving === null ? 'The commits it has now' : count(point.leaving, 'commit');
  return `${leaving} will leave ${point.branch}. A new restore point keeps ${point.leaving === 1 ? 'it' : 'them'}.${along}${files}`;
}

export function goBackRefusalText(refusal: string): string {
  switch (refusal) {
    case 'stopped-halfway':
      return 'git stopped while it changed files on disk. The branch was not moved. Preview rebase in the Branches tab names the files and says what you can do.';
    case 'changes-files': return 'Going back would change files on disk, which the session server of this host cannot do yet.';
    case 'branch-moved': return 'Nothing was changed: the branch has moved since this list was read. The list is up to date again now.';
    case 'nothing-to-apply': return 'The branch is on these commits already.';
    case 'no-restore-point': return 'Nothing was changed: this restore point is gone.';
    case 'outcome-unknown':
      return 'git did not say whether it moved the branch. See in the Log tab where the branch is before you try again. Where it was is kept as a restore point.';
    default: return applyRefusalText(refusal);
  }
}

export function keptText(point: RestorePoint): string {
  if (point.onlyHere === null) return '';
  return point.onlyHere > 0 ? `${count(point.onlyHere, 'commit')} on no branch or tag here` : 'also on a branch or tag here';
}

/** What to confirm before deleting. */
export function deleteHint(point: RestorePoint): string {
  if (point.onlyHere === null) return 'Once deleted, git can remove commits that are on no branch or tag here for good.';
  return point.onlyHere > 0
    ? `${count(point.onlyHere, 'commit is', 'commits are')} on no branch or tag here. Once deleted, git can remove ${point.onlyHere === 1 ? 'it' : 'them'} from this repository for good.`
    : 'Every commit is also on a branch or tag here.';
}
