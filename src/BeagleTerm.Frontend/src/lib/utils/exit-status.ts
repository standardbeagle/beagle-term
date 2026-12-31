/**
 * The exit code a `process:exited` reports, or null when it has none to report.
 *
 * A terminal the daemon adopted in a live upgrade is not its child, so when it ends the daemon cannot
 * learn its status and reports a placeholder -1 with `exitCodeKnown: false`. That placeholder is not
 * the program's code: read as one it drew a red "✗ -1" on a program that most likely quit normally.
 * Null is what every surface already draws as "ended" with no verdict. A real -1 (exitCodeKnown absent
 * or true) stays -1.
 */
export interface ExitReport {
  exitCode?: number | null;
  /** False: `exitCode` is a placeholder. Absent from older daemons, which always meant it. */
  exitCodeKnown?: boolean;
  /** The server that ran it was stopping and may have ended it: the next one says whether it comes back. */
  serverStopping?: boolean;
  /** A /claude chat's CLI, ended so that its conversation goes on in a terminal. */
  handedOver?: boolean;
}

/** False when what ended goes on elsewhere, or may come back with the next server: nothing to start over. */
export function endedForGood(payload: ExitReport): boolean {
  return !payload.serverStopping && !payload.handedOver;
}

export function reportedExitCode(payload: ExitReport): number | null {
  if (payload.exitCodeKnown === false) return null;
  return typeof payload.exitCode === 'number' ? payload.exitCode : null;
}

/** What an ended chat adds to "This agent ended": its exit code, or nothing where none is known. */
export function exitReason(exitCode: number | null): string {
  return exitCode === null ? '' : ` with exit code ${exitCode}`;
}
