/**
 * Pure utility functions for GitStatusWidget.
 * Extracted for testability and reusability.
 */
import { extractRecovered } from './git-history';

/** A single file entry in git status with path and state code. */
export interface FileEntry {
  path: string;
  state: string;
}

/** A parsed diff hunk with header and content lines. */
export interface DiffHunk {
  header: string;
  lines: string[];
  selected: boolean;
}

/**
 * `GitDiffLineType`, in declaration order. `git:diff` replies are forwarded verbatim from the
 * daemon, whose RPC serialises enums as ordinals — so the index is the contract, as with
 * `GIT_FILE_STATES`. The widget used to compare against 'added'/'deleted', which nothing ever
 * sent: every line rendered as context, and Stage hunk sent a patch with no changes in it.
 */
const GIT_DIFF_LINE_PREFIXES = [' ', '+', '-'] as const;

/** The unified-diff prefix for a line type that may arrive as an ordinal or a name. */
export function diffLinePrefix(type: unknown): string {
  if (typeof type === 'number') return GIT_DIFF_LINE_PREFIXES[type] ?? ' ';
  if (typeof type === 'string') {
    const t = type.toLowerCase();
    if (t === 'addition' || t === 'added') return '+';
    if (t === 'deletion' || t === 'deleted') return '-';
  }
  return ' ';
}

/**
 * The patch `git apply --cached` needs to stage one hunk: a hunk alone is "patch fragment
 * without header", so it carries the file's `---`/`+++` header, and it ends in a newline.
 */
export function hunkPatch(path: string, oldPath: string | null | undefined, hunk: DiffHunk): string {
  return `--- a/${oldPath || path}\n+++ b/${path}\n${hunk.header}\n${hunk.lines.join('\n')}\n`;
}

/** Branch info extracted from widget data. */
export interface BranchInfo {
  branch: string;
  trackingBranch: string;
  ahead: number;
  behind: number;
}

/** File lists extracted from widget data. */
export interface FileLists {
  staged: FileEntry[];
  unstaged: FileEntry[];
  untracked: FileEntry[];
}

/** Complete git status data extracted from raw widget data. */
export interface GitStatusData {
  branch: BranchInfo;
  files: FileLists;
  counts: {
    staged: number;
    unstaged: number;
    untracked: number;
  };
}

/**
 * Extract typed branch info from raw widget data with safe defaults.
 */
export function extractBranchInfo(data: Record<string, unknown>): BranchInfo {
  return {
    branch: (data.Branch as string) ?? 'unknown',
    trackingBranch: (data.TrackingBranch as string) ?? '',
    ahead: (data.Ahead as number) ?? 0,
    behind: (data.Behind as number) ?? 0,
  };
}

/**
 * Extract typed file lists from raw widget data with safe defaults.
 */
export function extractFileLists(data: Record<string, unknown>): FileLists {
  return {
    staged: fileEntries(data.Staged),
    unstaged: fileEntries(data.Unstaged),
    untracked: fileEntries(data.Untracked),
  };
}

/**
 * The file entries of one zone, whichever producer wrote them.
 *
 * `Get-GitStatus` emits `{ Path, State, OldPath }` (PascalCase, the PowerShell object), while a
 * refresh through `normalizeStatusReply` yields `{ path, state }`. Casting the first to
 * `FileEntry[]` rendered every file of a freshly spawned panel nameless, and Stage sent
 * `paths: [undefined]` — a panel worked only once something had refreshed it over RPC.
 */
function fileEntries(value: unknown): FileEntry[] {
  if (!Array.isArray(value)) return [];
  const entries: FileEntry[] = [];
  for (const raw of value) {
    if (!raw || typeof raw !== 'object') continue;
    const e = raw as Record<string, unknown>;
    const path = e.path ?? e.Path;
    if (typeof path !== 'string' || path === '') continue;
    entries.push({ path, state: fileStateName(e.state ?? e.State) });
  }
  return entries;
}

/**
 * Extract complete typed git status data from raw widget data.
 */
export function extractGitStatusData(data: Record<string, unknown>): GitStatusData {
  const files = extractFileLists(data);
  return {
    branch: extractBranchInfo(data),
    files,
    counts: {
      staged: files.staged.length,
      unstaged: files.unstaged.length,
      untracked: files.untracked.length,
    },
  };
}

/**
 * Return the CSS class name for a diff line based on its prefix.
 * '+' lines are additions (green), '-' lines are deletions (red),
 * all others are context (neutral).
 */
export function getDiffLineClass(line: string): string {
  if (line.startsWith('+')) return 'diff-add';
  if (line.startsWith('-')) return 'diff-del';
  return 'diff-ctx';
}

/** A git branch entry from the backend. */
export interface GitBranchEntry {
  name: string;
  isCurrent: boolean;
  isRemote: boolean;
  trackingBranch: string | null;
  lastCommitHash: string | null;
  lastCommitSubject: string | null;
  lastCommitDate: string | null;
  ahead: number;
  behind: number;
}

/** A git log commit entry from the backend. */
export interface GitLogEntry {
  hash: string;
  shortHash: string;
  author: string;
  authorEmail: string;
  authorDate: string;
  subject: string;
}

/** A file change entry within a commit detail. */
export interface GitCommitFileStat {
  path: string;
  insertions: number;
  deletions: number;
  isBinary: boolean;
}

/** Detailed commit information returned by git:commitDetail. */
export interface GitCommitDetail {
  hash: string;
  shortHash: string;
  author: string;
  authorEmail: string;
  authorDate: string;
  subject: string;
  body: string | null;
  parents: string[];
  refs: string[];
  tags: string[];
  branches: string[];
  files: GitCommitFileStat[];
  totalInsertions: number;
  totalDeletions: number;
  filesChanged: number;
}

/** Format a relative time string from an ISO date. */
export function formatRelativeTime(isoDate: string): string {
  const date = new Date(isoDate);
  const now = new Date();
  const diffMs = now.getTime() - date.getTime();
  const diffMins = Math.floor(diffMs / 60000);
  if (diffMins < 1) return 'just now';
  if (diffMins < 60) return `${diffMins}m ago`;
  const diffHours = Math.floor(diffMins / 60);
  if (diffHours < 24) return `${diffHours}h ago`;
  const diffDays = Math.floor(diffHours / 24);
  if (diffDays < 30) return `${diffDays}d ago`;
  const diffMonths = Math.floor(diffDays / 30);
  return `${diffMonths}mo ago`;
}

/**
 * The `git.status` RPC reply, as it arrives on `git:statusRefresh:result`.
 *
 * It is NOT the same shape as the widget's `data`. `data` comes from the PowerShell object
 * (`BeagleGitStatus`), whose properties keep their PascalCase names because the GUI serializer
 * applies a naming policy to POCO properties, not to dictionary keys. The RPC reply comes from
 * `GitStatusResult` through `JsonRpcProtocol`, which camelCases it — and its `state` is a C# enum
 * with no string converter, so it arrives as an ordinal.
 *
 * Two producers, one consumer: the widget reads one shape, so the other is normalised here.
 */
export interface GitStatusReply {
  branch?: string;
  trackingBranch?: string | null;
  ahead?: number;
  behind?: number;
  staged?: Array<{ path?: string; state?: unknown; oldPath?: string | null }>;
  unstaged?: Array<{ path?: string; state?: unknown; oldPath?: string | null }>;
  untracked?: Array<{ path?: string; state?: unknown; oldPath?: string | null }>;
  hasConflicts?: boolean;
  recovered?: unknown;
}

/**
 * `GitFileState`, in declaration order. The RPC serialises it as an ordinal, so the index IS the
 * contract — appending to the C# enum is safe, reordering it is not.
 */
const GIT_FILE_STATES = [
  'Added',
  'Modified',
  'Deleted',
  'Renamed',
  'Copied',
  'Unmerged',
  'Untracked',
] as const;

/** Renders a file state that may arrive as an ordinal, a name, or something unexpected. */
export function fileStateName(state: unknown): string {
  if (typeof state === 'number') return GIT_FILE_STATES[state] ?? String(state);
  if (typeof state === 'string') return state;
  return '';
}

function normalizeFiles(
  entries: GitStatusReply['staged']
): FileEntry[] {
  return (entries ?? []).map((e) => ({
    path: e.path ?? '',
    state: fileStateName(e.state),
  }));
}

/**
 * Converts a `git.status` RPC reply into the shape the widget renders, so a panel refreshed over
 * RPC shows the same thing as one populated by the PowerShell object that spawned it.
 */
export function normalizeStatusReply(reply: GitStatusReply): Record<string, unknown> {
  return {
    Branch: reply.branch ?? 'unknown',
    TrackingBranch: reply.trackingBranch ?? '',
    Ahead: reply.ahead ?? 0,
    Behind: reply.behind ?? 0,
    Staged: normalizeFiles(reply.staged),
    Unstaged: normalizeFiles(reply.unstaged),
    Untracked: normalizeFiles(reply.untracked),
    HasConflicts: reply.hasConflicts ?? false,
    Recovered: extractRecovered(reply.recovered),
  };
}
