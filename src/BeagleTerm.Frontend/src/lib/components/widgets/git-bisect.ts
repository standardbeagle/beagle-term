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

/** Extract typed bisect state from raw widget data with safe defaults. */
export function extractBisectState(data: Record<string, unknown>): BisectState {
  return {
    isActive: (data.IsActive as boolean) ?? false,
    status: (data.Status as string) ?? "inactive",
    current: (data.Current as string | null) ?? null,
    good: (data.Good as string[]) ?? [],
    bad: (data.Bad as string | null) ?? null,
    stepsRemaining: (data.StepsRemaining as number | null) ?? null,
    firstBad: (data.FirstBad as string | null) ?? null,
    logEntries: (data.Log as BisectLogEntry[]) ?? [],
  };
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
