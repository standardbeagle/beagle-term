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
 * launched by its host first (`resolveLaunch` — aliases, `~`, `$VAR`, globs, in the directory it
 * will run in), and the outcome is returned for the marker to show.
 */

import {
  planRecordedRestart, type RestartRecord, type RestartResult, type ResumeRule
} from '$lib/utils/process-resume';
import { resolveLaunch } from './launch';
import { stripShellPrefix } from '$lib/utils/command-line';

/** The host's argv for a typed line, or null when it could not say. */
export type LaunchResolver = (line: string, where: { sessionManagerId?: string; cwd?: string }) => Promise<string[] | null>;

export interface InlinePtyRestartDeps {
  rules(): readonly ResumeRule[];
  /** How an argv-less record is launched; defaults to asking its host. */
  resolve?: LaunchResolver;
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
  const start = (resolvedArgv?: string[] | null): RestartResult => {
    // In the directory it was started in, resumed the way its program resumes (claude
    // --continue): a bare re-run in the fresh session's `~` was a different project.
    const plan = planRecordedRestart(rec, deps.rules(), resolvedArgv);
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

  // Nothing to resolve: argv recorded, a refusal coming anyway (no directory), or an empty line.
  const line = stripShellPrefix(rec.command);
  if ((rec.argv && rec.argv.length > 0) || !rec.cwd || line.length === 0) return start();
  // A host that cannot answer is not a reason to refuse: the typed line runs, and a program the
  // host does not have is reported on the new block by the daemon.
  const resolve = deps.resolve ?? resolveLaunch;
  return resolve(line, { sessionManagerId, cwd: rec.cwd }).then((argv) => start(argv), () => start());
}
