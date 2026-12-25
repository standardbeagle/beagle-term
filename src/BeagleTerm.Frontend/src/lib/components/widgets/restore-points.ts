/** The restore points of a repository: the commits a branch had before each Apply (HistoryApply.svelte). */
import { count } from './git-history';
import { applyRefusalText } from './history-apply';

export interface RestorePoint {
  name: string;
  branch: string;
  hash: string;
  subject: string;
  made: string | null;
  /** Commits on no branch or tag, or null when the host could not tell. */
  onlyHere: number | null;
  sameFiles: boolean;
}

export interface RestorePoints {
  branch: string | null;
  head: string | null;
  canGoBack: boolean;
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
    }));
  return {
    branch: text(r.branch), head: text(r.head), canGoBack: r.canGoBack === true,
    total: typeof r.total === 'number' ? r.total : points.length, points,
  };
}

/** Why the branch cannot be put back on this one now, or null when it can. */
export function goBackBlocked(list: RestorePoints, point: RestorePoint): string | null {
  if (!list.canGoBack) return 'BeagleTerm cannot do this on this host yet.';
  if (list.branch !== point.branch || !list.head) return `Check out ${point.branch} first.`;
  if (list.head === point.hash) return `${point.branch} is on these commits now.`;
  return point.sameFiles ? null : GO_BACK_CHANGES_FILES;
}

const GO_BACK_CHANGES_FILES =
  'This would change files on disk, which BeagleTerm cannot do yet. “Branch here” gets you the earlier commits on a new branch.';

export function goBackRefusalText(refusal: string): string {
  return refusal === 'changes-files' ? GO_BACK_CHANGES_FILES : applyRefusalText(refusal);
}

export function keptText(point: RestorePoint): string {
  if (point.onlyHere === null) return '';
  return point.onlyHere > 0 ? `${count(point.onlyHere, 'commit')} kept only here` : 'also on a branch or tag';
}

export function deleteHint(point: RestorePoint): string {
  if (point.onlyHere === null) return 'Once deleted, git can remove commits that no branch or tag has for good.';
  return point.onlyHere > 0
    ? `${count(point.onlyHere, 'commit is', 'commits are')} on no branch or tag. Once deleted, git can remove ${point.onlyHere === 1 ? 'it' : 'them'} for good.`
    : 'Every commit is also on a branch or tag, so nothing is lost.';
}
