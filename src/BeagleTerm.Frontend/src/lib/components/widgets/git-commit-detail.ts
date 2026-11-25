/**
 * The `git:commitDetail` reply, as the commit graph and blame panels show it.
 *
 * The daemon answers (`GitRpcHandler.CommitDetail`, camelCased by `JsonRpcProtocol`) with
 * `authorDate` and per-file `{ path, insertions, deletions, isBinary }`, plus totals. Both panels
 * were written against a shape nothing sends — `date`, a per-file `state`, a `diffStat` string —
 * so the date and every file's change column rendered blank.
 */

export interface CommitDetailFile {
  path: string;
  insertions: number;
  deletions: number;
  isBinary: boolean;
}

export interface CommitDetailView {
  hash: string;
  author: string;
  authorEmail: string;
  authorDate: string;
  subject: string;
  body: string;
  files: CommitDetailFile[];
  filesChanged: number;
  totalInsertions: number;
  totalDeletions: number;
}

const s = (v: unknown): string => (typeof v === 'string' ? v : '');
const n = (v: unknown): number => (typeof v === 'number' && Number.isFinite(v) ? v : 0);

/** Null when the reply names no commit — there is nothing to show, and nothing to key it by. */
export function normalizeCommitDetail(raw: Record<string, unknown>): CommitDetailView | null {
  const hash = s(raw.hash);
  if (!hash) return null;
  const files: CommitDetailFile[] = Array.isArray(raw.files)
    ? raw.files
        .filter((f): f is Record<string, unknown> => !!f && typeof f === 'object')
        .map((f) => ({ path: s(f.path), insertions: n(f.insertions), deletions: n(f.deletions), isBinary: f.isBinary === true }))
        .filter((f) => f.path !== '')
    : [];
  return {
    hash,
    author: s(raw.author),
    authorEmail: s(raw.authorEmail),
    authorDate: s(raw.authorDate),
    subject: s(raw.subject),
    body: s(raw.body),
    files,
    filesChanged: typeof raw.filesChanged === 'number' ? raw.filesChanged : files.length,
    totalInsertions: n(raw.totalInsertions),
    totalDeletions: n(raw.totalDeletions),
  };
}

/** "3 files, +12 -4" — the summary line both panels show above the file list. */
export function commitStatLine(d: CommitDetailView): string {
  const files = `${d.filesChanged} file${d.filesChanged === 1 ? '' : 's'}`;
  return `${files}, +${d.totalInsertions} -${d.totalDeletions}`;
}

/** The change column for one file. */
export function fileChangeLabel(f: CommitDetailFile): string {
  return f.isBinary ? 'binary' : `+${f.insertions} -${f.deletions}`;
}
