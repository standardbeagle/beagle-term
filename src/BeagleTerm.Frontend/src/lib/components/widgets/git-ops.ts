/**
 * Pure helpers for the git panel's repository operations: stash, tags, reflog, branch create,
 * and starting a merge, rebase or cherry-pick. GitStatusWidget and GitRefsPanel call the daemon
 * through their bound `GitClient`; this module only shapes what goes out and reads what comes back,
 * so all of it is tested without a DOM.
 *
 * Replies are the daemon's camelCase (JsonSerializerDefaults.Web) records; every field is read
 * defensively because an older daemon may omit one.
 */

export interface GitStashEntry {
  index: number;
  message: string;
  branch: string;
  date: string;
  hash: string;
}

export interface GitTagEntry {
  name: string;
  hash: string;
  tagger: string | null;
  date: string | null;
  message: string | null;
  isAnnotated: boolean;
}

export interface GitReflogEntry {
  hash: string;
  shortHash: string;
  action: string;
  message: string;
  date: string;
  ref: string | null;
}

const str = (v: unknown, fallback = ''): string => (typeof v === 'string' ? v : fallback);
const strOrNull = (v: unknown): string | null => (typeof v === 'string' && v ? v : null);
const rows = (v: unknown): Record<string, unknown>[] =>
  Array.isArray(v) ? v.filter((r): r is Record<string, unknown> => !!r && typeof r === 'object') : [];

export function parseStashList(reply: unknown): GitStashEntry[] {
  const entries = rows((reply as { entries?: unknown } | null)?.entries);
  return entries
    .filter((e) => typeof e.index === 'number')
    .map((e) => ({
      index: e.index as number,
      message: str(e.message),
      branch: str(e.branch),
      date: str(e.date),
      hash: str(e.hash)
    }));
}

export function parseTags(reply: unknown): GitTagEntry[] {
  return rows((reply as { tags?: unknown } | null)?.tags)
    .filter((t) => typeof t.name === 'string' && t.name)
    .map((t) => ({
      name: t.name as string,
      hash: str(t.hash),
      tagger: strOrNull(t.tagger),
      date: strOrNull(t.date),
      message: strOrNull(t.message),
      isAnnotated: t.isAnnotated === true
    }));
}

export function parseReflog(reply: unknown): GitReflogEntry[] {
  return rows((reply as { entries?: unknown } | null)?.entries)
    .filter((e) => typeof e.hash === 'string')
    .map((e) => ({
      hash: e.hash as string,
      shortHash: str(e.shortHash, (e.hash as string).slice(0, 7)),
      action: str(e.action),
      message: str(e.message),
      date: str(e.date),
      ref: strOrNull(e.ref)
    }));
}

/**
 * Why a branch or tag name is refused, or null when git would accept it (`git check-ref-format`
 * rules, checked here so the user is told at the field rather than by a generic git failure).
 */
export function refNameProblem(raw: string): string | null {
  const name = raw.trim();
  if (!name) return 'Enter a name';
  if (name.length > 200) return 'Too long';
  if (/[\s~^:?*[\\\x00-\x1f\x7f]/.test(name)) return 'No spaces or any of ~ ^ : ? * [ \\';
  if (name.startsWith('-')) return 'Cannot start with -';
  if (name.startsWith('/') || name.endsWith('/') || name.includes('//')) return 'Misplaced /';
  if (name.endsWith('.') || name.endsWith('.lock')) return 'Cannot end with . or .lock';
  if (name.includes('..') || name.includes('@{') || name === '@') return 'Cannot contain .. or @{';
  if (name.split('/').some((part) => part.startsWith('.'))) return 'A part cannot start with .';
  return null;
}

/** What a merge / rebase / cherry-pick start reported, read into one shape. */
export interface StartOutcome {
  /** Finished cleanly. */
  ok: boolean;
  /** Stopped on conflicts: the conflict view takes over from here. */
  conflicts: boolean;
  /** What to tell the user. */
  message: string;
}

export function readStartOutcome(kind: 'merge' | 'rebase' | 'cherry-pick', target: string, reply: unknown): StartOutcome {
  const r = (reply ?? {}) as { success?: unknown; hasConflicts?: unknown; error?: unknown; conflictedFiles?: unknown };
  const conflicted = Array.isArray(r.conflictedFiles) ? r.conflictedFiles.length : 0;
  if (r.hasConflicts === true || conflicted > 0) {
    const files = conflicted ? ` in ${conflicted} file${conflicted === 1 ? '' : 's'}` : '';
    return { ok: false, conflicts: true, message: `${verb(kind)} ${target} stopped on conflicts${files}` };
  }
  if (r.success === false) {
    return { ok: false, conflicts: false, message: typeof r.error === 'string' && r.error ? r.error : `${verb(kind)} ${target} failed` };
  }
  return { ok: true, conflicts: false, message: `${past(kind)} ${target}` };
}

function verb(kind: 'merge' | 'rebase' | 'cherry-pick'): string {
  return kind === 'merge' ? 'Merging' : kind === 'rebase' ? 'Rebasing onto' : 'Cherry-picking';
}

function past(kind: 'merge' | 'rebase' | 'cherry-pick'): string {
  return kind === 'merge' ? 'Merged' : kind === 'rebase' ? 'Rebased onto' : 'Cherry-picked';
}

/**
 * Two-step confirmation for a destructive action: the first press arms it (the button says
 * "Confirm …"), a second press of the SAME key within the window runs it, and anything else —
 * another key, or the window passing — disarms. Pure: the caller passes the clock.
 */
export class ConfirmGate {
  private armed: { key: string; at: number } | null = null;

  constructor(private readonly windowMs = 4000) {}

  /** True when this press should run the action; false when it only armed it. */
  press(key: string, now: number): boolean {
    if (this.armed && this.armed.key === key && now - this.armed.at <= this.windowMs) {
      this.armed = null;
      return true;
    }
    this.armed = { key, at: now };
    return false;
  }

  isArmed(key: string, now: number): boolean {
    return !!this.armed && this.armed.key === key && now - this.armed.at <= this.windowMs;
  }

  disarm(): void {
    this.armed = null;
  }
}
