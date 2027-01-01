/**
 * `cleanup:list` — what each connected host's session server makes of the old transcripts and temporary folders on its disk, and
 * what it cleaned up (docs/features/disk-cleanup.md). The daemon decides; the window shows it.
 */

export type DiskCleanupMode = 'off' | 'report' | 'auto';
export type DiskCleanupKind = 'transcript' | 'folder' | 'cache';
/** `due`: a pass cleans it up. `early`: not old enough yet. `unproven`: whether it may go can't be told, so it stays. */
export type DiskCleanupVerdict = 'due' | 'early' | 'stays' | 'unproven';

export interface DiskCleanupItem {
  kind: DiskCleanupKind;
  path: string;
  verdict: DiskCleanupVerdict;
  why: string;
  bytes: number;
}

export interface DiskCleanupRecord {
  id: string;
  kind: DiskCleanupKind;
  path: string;
  /** `trimmed` is the one that can be put back. */
  state: 'reported' | 'planned' | 'trimmed' | 'puttingBack' | 'putBack' | 'freed' | 'takenBack';
  at: number;
  changedAt: number;
  why: string;
  bytes: number;
  problem?: string | null;
}

export interface HostDiskCleanup {
  /** False where nothing is cleaned up (a Windows or macOS host, or not its main server): the rest is then left out. */
  supported: boolean;
  /** The first look at the disk has not ended: there are no items yet. */
  goesOn: boolean;
  problem?: string | null;
  mode: DiskCleanupMode;
  /** The server's environment sets the mode, so it can't be changed here. */
  pinned: boolean;
  limit: number;
  /** How long a trimmed transcript can be put back. */
  originalHours: number;
  counts: Partial<Record<DiskCleanupVerdict, number>>;
  dueBytes: number;
  /** At most 300: what is due, then what is unproven, first. */
  items: DiskCleanupItem[];
  /** The newest 100, oldest first. */
  records: DiskCleanupRecord[];
  /** Bytes freed since the host began to count, without what the kept originals take up. */
  freed: number;
  /** The same by the hour (its start, in milliseconds), for 30 days. Less than nothing when an original was put back. `byAge`: how much of it was of
   *  things that went by their age alone, since nothing said whose they were, and `countByAge` how many those were (an older host does not say). */
  hours: { at: number; bytes: number; byAge: number; countByAge?: number }[];
}

/** One connected host's answer, or why there is none. */
export interface DiskCleanupHost {
  hostKey: string;
  label: string;
  result?: HostDiskCleanup | { supported: false } | null;
  error?: string | null;
  /** Its session server is too old to be asked. */
  unsupported?: boolean;
}
