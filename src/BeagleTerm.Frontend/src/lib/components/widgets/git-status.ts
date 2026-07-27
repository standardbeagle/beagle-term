/**
 * Pure utility functions for GitStatusWidget.
 * Extracted for testability and reusability.
 */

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
    staged: (data.Staged as FileEntry[]) ?? [],
    unstaged: (data.Unstaged as FileEntry[]) ?? [],
    untracked: (data.Untracked as FileEntry[]) ?? [],
  };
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
