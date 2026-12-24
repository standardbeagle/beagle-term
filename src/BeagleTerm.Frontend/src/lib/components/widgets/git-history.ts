/**
 * The words and the layout of the before-and-after view (GitHistoryWidget): what a rebase would do,
 * worked out by the host (`git.history.preview`) without changing the repository.
 */

export type RowOutcome = 'same' | 'replayed' | 'already-there' | 'conflict' | 'unknown';

export interface HistoryRow {
  hash: string;
  subject: string;
  author: string;
  outcome: RowOutcome;
  conflictFiles: string[];
  branches: string[];
  onRemote: boolean;
}

export interface HistoryFile { status: string; path: string }

export interface HistoryPreview {
  refusal: string | null;
  branch: string | null;
  onto: string | null;
  newOnBase: number;
  commitCount: number;
  mergeCount: number;
  /** Oldest first, as the host replays them. */
  rows: HistoryRow[];
  /** Null while a conflict leaves the final files open. */
  files: HistoryFile[] | null;
  fileCount: number;
  changedFiles: number;
  untrackedFiles: number;
}

const OUTCOMES: readonly string[] = ['same', 'replayed', 'already-there', 'conflict', 'unknown'];
const str = (v: unknown): string => (typeof v === 'string' ? v : '');
const num = (v: unknown): number => (typeof v === 'number' && Number.isFinite(v) ? v : 0);
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);
const records = (v: unknown): Record<string, unknown>[] =>
  Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => !!x && typeof x === 'object') : [];

/** The base this panel was asked for; null = the host picks. */
export function requestedOnto(data: Record<string, unknown>): string | null {
  return str(data.requestedOnto) || null;
}

/** The reply as the view reads it, or null before the first one arrived. */
export function extractHistory(data: Record<string, unknown>): HistoryPreview | null {
  if (!Array.isArray(data.rows) && !data.refusal) return null;
  return {
    refusal: str(data.refusal) || null,
    branch: str(data.branch) || null,
    onto: str(data.onto) || null,
    newOnBase: num(data.newOnBase),
    commitCount: num(data.commitCount),
    mergeCount: num(data.mergeCount),
    rows: records(data.rows).map((r) => ({
      hash: str(r.hash),
      subject: str(r.subject),
      author: str(r.author),
      // An outcome this window does not know is never shown as a clean one.
      outcome: (OUTCOMES.includes(str(r.outcome)) ? r.outcome : 'unknown') as RowOutcome,
      conflictFiles: strings(r.conflictFiles),
      branches: strings(r.branches),
      onRemote: r.onRemote === true,
    })),
    files: Array.isArray(data.files) ? records(data.files).map((f) => ({ status: str(f.status), path: str(f.path) })) : null,
    fileCount: num(data.fileCount),
    changedFiles: num(data.changedFiles),
    untrackedFiles: num(data.untrackedFiles),
  };
}

export const count = (n: number, one: string, many = `${one}s`): string => `${n} ${n === 1 ? one : many}`;

export function refusalText(p: HistoryPreview): string {
  const base = p.onto ?? 'the new base';
  switch (p.refusal) {
    case 'git-too-old': return 'This needs git 2.38 or newer on this host.';
    case 'no-commits': return 'This repository has no commits yet.';
    case 'unknown-base': return p.onto
      ? `There is no branch, tag or commit called ${p.onto}.`
      : 'No main branch was found. Choose where to put your commits.';
    case 'nothing-in-common': return `Your branch and ${base} have no commit in common.`;
    case 'in-progress': return 'A merge, rebase, cherry-pick or revert is in progress. Finish or abort it first.';
    case 'merge-commits': return `Your branch has ${count(p.mergeCount, 'merge commit')} that ${base} does not have. `
      + 'This view cannot show the result for merge commits yet.';
    case 'too-long': return `${p.commitCount} commits are too many for this view.`;
    default: return 'git could not work out the result.';
  }
}

export type CellTone = 'plain' | 'good' | 'warn';
export interface Cell { id: string; label: string; value: string; tone: CellTone }

export function title(p: HistoryPreview): string {
  const base = p.onto ?? 'the new base';
  if (p.commitCount === 0) return `Everything on your branch is already in ${base}`;
  if (p.newOnBase === 0) return `Your branch is already on the latest ${base}`;
  const left = p.rows.filter((r) => r.outcome === 'already-there').length;
  const moved = `${count(p.commitCount - left, 'commit')} on top of ${base}`;
  return left ? `${moved}, ${left} left out` : moved;
}

/** One cell per fact. Only the facts that are true get one. */
export function barCells(p: HistoryPreview): Cell[] {
  const cells: Cell[] = [];
  const conflict = p.rows.find((r) => r.outcome === 'conflict');
  // Only the first conflict is known: what comes after it depends on the answer.
  const later = p.rows.some((r) => r.outcome === 'unknown');
  cells.push(conflict
    ? { id: 'conflicts', label: 'Conflicts', value: later ? 'At least 1' : '1', tone: 'warn' }
    : { id: 'conflicts', label: 'Conflicts', value: 'None', tone: 'good' });
  cells.push({
    id: 'files', label: 'Final files', tone: 'plain',
    value: p.files === null ? 'Known after the conflict' : p.fileCount === 0 ? 'The same as now' : `${count(p.fileCount, 'file')} changed`,
  });
  const open = p.changedFiles + p.untrackedFiles;
  if (open) cells.push({ id: 'uncommitted', label: 'Not committed', value: count(open, 'file'), tone: 'plain' });
  const others = [...new Set(p.rows.filter((r) => r.outcome !== 'same').flatMap((r) => r.branches))];
  if (others.length) cells.push({ id: 'branches', label: 'Also on these commits', value: others.join(', '), tone: 'plain' });
  const pushed = p.rows.filter((r) => r.onRemote && r.outcome !== 'same').length;
  if (pushed) cells.push({ id: 'pushed', label: 'Already pushed', value: `${count(pushed, 'commit')}: would need a force push`, tone: 'warn' });
  return cells;
}

/** Row height and gap in px: the joining lines are drawn from these, so the rows must keep them. */
export const ROW = 48;
export const GAP = 6;

export interface Join { hash: string; from: number; to: number; outcome: RowOutcome }

/** Both columns newest first, and which row on the left becomes which on the right. */
export function layout(p: HistoryPreview): { before: HistoryRow[]; after: HistoryRow[]; joins: Join[] } {
  const before = [...p.rows].reverse();
  const after = before.filter((r) => r.outcome !== 'already-there');
  const joins = after.map((r, to) => ({ hash: r.hash, from: before.indexOf(r), to, outcome: r.outcome }));
  return { before, after, joins };
}

export const rowMiddle = (index: number): number => index * (ROW + GAP) + ROW / 2;

export function outcomeText(r: HistoryRow, base: string): string {
  switch (r.outcome) {
    case 'same': return 'not changed';
    case 'replayed': return 'no conflict';
    case 'already-there': return `already in ${base}, left out`;
    case 'conflict': return r.conflictFiles.length === 1 ? `Conflict in ${r.conflictFiles[0]}` : `Conflict in ${r.conflictFiles.length} files`;
    case 'unknown': return 'depends on the conflict';
  }
}

const FILE_STATUS: Record<string, string> = { A: 'added', D: 'removed', M: 'changed', T: 'changed' };
export const fileStatus = (s: string): string => FILE_STATUS[s.charAt(0)] ?? 'changed';
