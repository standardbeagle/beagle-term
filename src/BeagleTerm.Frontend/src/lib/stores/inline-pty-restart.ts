/**
 * Restart of an inline terminal whose daemon went away — the one act behind both reporters of that
 * loss (restore's re-verify and the backend's `process:interrupted`).
 *
 * Two things made it fail silently. It replayed the line as TYPED, and a typed alias exists only
 * inside the PowerShell runspace: `cdsp` (`claude --dangerously-skip-permissions` in the user's
 * ~/.bashrc) was spawned as a program called `cdsp`, which the host does not have, and the PTY
 * exited at once with nothing on screen. And the marker dismissed its tombstone whatever happened,
 * so a refusal — reported as an error on whichever tab was in front — left nothing where the user
 * clicked. Now the record carries the argv that actually ran, an older record without one is
 * expanded by the session first, and the outcome is returned for the marker to show.
 */

import {
  planRecordedRestart, type RestartRecord, type RestartResult, type ResumeRule
} from '$lib/utils/process-resume';

/** The session's expansion of a typed line (an alias or wrapper), or null when it has none. */
export type CommandLineResolver = (line: string, sessionManagerId?: string) => Promise<string | null>;

export interface InlinePtyRestartDeps {
  rules(): readonly ResumeRule[];
  /** Absent: no expansion is asked for, and an argv-less record runs as typed. */
  resolve?: CommandLineResolver | null;
  /** Appends the terminal block that spawns the run; null when the owner is not on screen. */
  spawn(
    ownerProcessId: string,
    label: string,
    info: { command?: string; args: string[]; sessionManagerId?: string; cwd?: string }
  ): string | null;
}

export const RESTART_OWNER_GONE =
  'Not restarted: the tab this terminal belonged to is no longer open.';

export function restartInlinePty(
  deps: InlinePtyRestartDeps,
  ownerProcessId: string,
  rec: RestartRecord,
  sessionManagerId?: string
): RestartResult | Promise<RestartResult> {
  const start = (resolvedLine?: string | null): RestartResult => {
    // In the directory it was started in, resumed the way its program resumes (claude
    // --continue): a bare re-run in the fresh session's `~` was a different project.
    const plan = planRecordedRestart(rec, deps.rules(), resolvedLine);
    if (!plan.ok) return plan;
    const run = plan.run;
    const id = deps.spawn(ownerProcessId, run.label, {
      command: run.command,
      args: run.args,
      sessionManagerId,
      ...(run.cwd ? { cwd: run.cwd } : {})
    });
    return id ? { ok: true } : { ok: false, message: RESTART_OWNER_GONE };
  };

  // Nothing to expand: argv recorded, a refusal coming anyway (no directory), or no resolver.
  const line = rec.command.replace(/^\/x\s*/, '').trim();
  if ((rec.argv && rec.argv.length > 0) || !rec.cwd || !deps.resolve || line.length === 0) return start();
  // A failed expansion is not a reason to refuse: the typed line runs, and a program the host
  // does not have is reported on the new block by the daemon.
  return deps.resolve(line, sessionManagerId).then((resolved) => start(resolved), () => start());
}
