export interface BisectLogEntry {
  hash: string | null;
  action: string;
  message: string;
}

export interface BisectState {
  isActive: boolean;
  status: string;
  current: string | null;
  good: string[];
  bad: string | null;
  stepsRemaining: number | null;
  firstBad: string | null;
  logEntries: BisectLogEntry[];
}

/**
 * Extract typed bisect state from raw widget data with safe defaults.
 *
 * Three producers write a bisect panel's `data`, in three shapes, and all of them must render:
 *
 *  - the PowerShell object (`Start-GitBisect` / `Step-GitBisect` / `Get-GitBisectStatus`): flat
 *    PascalCase, `Log` entries `{ Hash, Action, Message }`;
 *  - the panel's own restore refill, `git:bisect:status`, handed through verbatim: the RPC's
 *    `{ state: { isActive, ... }, log: [{ hash, action, message }] }`, camelCase and nested;
 *  - the widget's post-action write, which is the first shape again.
 *
 * Reading only the first (and lowercase log entries, which nothing produces) left the log rows
 * blank on every panel and a restored panel showing "Start Git Bisect" over a bisect in progress.
 */
export function extractBisectState(data: Record<string, unknown>): BisectState {
  const nested = data.state && typeof data.state === 'object' ? (data.state as Record<string, unknown>) : null;
  const src = nested ?? data;
  const pick = (pascal: string): unknown => {
    const camel = pascal[0].toLowerCase() + pascal.slice(1);
    return src[pascal] ?? src[camel];
  };
  const str = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);
  const good = pick('Good');
  const steps = pick('StepsRemaining');
  return {
    isActive: pick('IsActive') === true,
    status: str(pick('Status')) ?? 'inactive',
    current: str(pick('Current')),
    good: Array.isArray(good) ? good.filter((g): g is string => typeof g === 'string') : typeof good === 'string' ? [good] : [],
    bad: str(pick('Bad')),
    stepsRemaining: typeof steps === 'number' ? steps : null,
    firstBad: str(pick('FirstBad')),
    logEntries: bisectLogEntries(nested ? data.log ?? data.Log : data.Log ?? data.log),
  };
}

function bisectLogEntries(value: unknown): BisectLogEntry[] {
  if (!Array.isArray(value)) return [];
  const entries: BisectLogEntry[] = [];
  for (const raw of value) {
    if (!raw || typeof raw !== 'object') continue;
    const e = raw as Record<string, unknown>;
    const hash = e.hash ?? e.Hash;
    const action = e.action ?? e.Action;
    const message = e.message ?? e.Message;
    entries.push({
      hash: typeof hash === 'string' && hash !== '' ? hash : null,
      action: typeof action === 'string' ? action : '',
      message: typeof message === 'string' ? message : '',
    });
  }
  return entries;
}

/** Return true when the bisect status indicates the first bad commit was found. */
export function isBisectFound(status: string): boolean {
  return status === "found";
}

/** Filter log entries to only command entries (excludes comments). */
export function filterCommandEntries(
  logEntries: BisectLogEntry[],
): BisectLogEntry[] {
  return logEntries.filter((e) => e.action !== "comment");
}

/** Compute the bisect progress percentage (0-100). */
export function computeProgressPercent(
  commandCount: number,
  stepsRemaining: number | null,
  isActive: boolean,
): number {
  if (!isActive || stepsRemaining === null) return 0;
  const totalSteps = commandCount + stepsRemaining;
  if (totalSteps === 0) return 100;
  return Math.round((commandCount / totalSteps) * 100);
}

/** Return a CSS class name for a bisect log action. */
export function getActionClass(action: string): string {
  if (action === "good") return "log-good";
  if (action === "bad") return "log-bad";
  if (action === "skip") return "log-skip";
  return "log-other";
}

/** Truncate a commit hash to 8 characters for display. */
export function formatLogHash(hash: string | null): string | null {
  if (!hash) return null;
  return hash.length > 8 ? hash.slice(0, 8) : hash;
}
