/**
 * `mergedCleanup:list` — the merged branches each connected host's session server knows of, what it makes of them, and the ones it
 * removed (docs/features/merged-cleanup.md). The daemon decides; the window shows it.
 */

export type MergedCleanupMode = 'off' | 'report' | 'auto';
/** `due`: the next run removes it. `unproven`: whether it may go can't be told, so it stays. */
export type MergedCleanupVerdict = 'due' | 'stays' | 'unproven';

export interface MergedCleanupItem {
  /** The folder of the repository. */
  repository: string;
  branch: string;
  tip: string;
  worktree?: string | null;
  verdict: MergedCleanupVerdict;
  why: string;
}

export interface MergedCleanupRecord {
  id: string;
  repository: string;
  branch: string;
  tip: string;
  worktree?: string | null;
  /** Its copy on the remote went too. */
  pushed: boolean;
  why: string;
  at: number;
  /** `gone` is the one that can be brought back. */
  state: 'going' | 'gone' | 'broughtBack';
  /** It is there again, and its copy on the remote is not. */
  notPushedBack?: boolean;
}

export interface HostMergedCleanup {
  supported: boolean;
  mode: MergedCleanupMode;
  /** The server's environment sets the mode, so it can't be changed here. */
  pinned: boolean;
  /** How many branches one run may remove. */
  limit: number;
  /** Names of ignored files that keep a folder. */
  keepFiles: string[];
  counts: Partial<Record<MergedCleanupVerdict, number>>;
  /** At most 300: what is due, then what is unproven, first. */
  items: MergedCleanupItem[];
  /** The newest 100, newest first. */
  records: MergedCleanupRecord[];
  /** How long a removed branch can be brought back. */
  keptDays: number;
}

/** One connected host's answer, or why there is none. */
export interface MergedCleanupHost {
  hostKey: string;
  label: string;
  result?: HostMergedCleanup | null;
  error?: string | null;
  /** Its session server is too old to be asked. */
  unsupported?: boolean;
}
