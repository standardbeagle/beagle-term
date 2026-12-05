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
  attachToBackgroundSession, backgroundSessionIn, planRecordedRestart, recordArgv, resumeLabel,
  type RestartChoice, type RestartInvocation, type RestartRecord, type RestartResult, type ResumeCommand, type ResumeRule
} from '$lib/utils/process-resume';
import { startCwdFor, type StartCwd, type StartCwdDeps } from './restart-cwd';
import { onceInlinePtyExited, type InlinePtyExit } from './inline-pty-exits';
import { resolveLaunch } from './launch';
import { stripShellPrefix } from '$lib/utils/command-line';
import type { AutoContinueAsk } from '$lib/utils/auto-continue';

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
    info: { command?: string; args: string[]; sessionManagerId?: string; cwd?: string; autoContinue?: AutoContinueAsk }
  ): string | null;
  /**
   * Calls back once when a block's program ends, with its final screen; returns the cancel.
   * Defaults to the inline terminal's own hand-off (inline-pty-exits.ts).
   */
  onceExited?(executionId: string, listener: (exit: InlinePtyExit) => void): () => void;
  /**
   * How a record with no directory gets one (restart-cwd.ts): proven from the claude conversation
   * its argv names, else asked of the user with a suggestion.
   */
  cwd?: StartCwdDeps;
}

/**
 * How long after a restart its program may still turn out to have refused (Claude Code's "running
 * in the background" exit comes at once). Past it an exit is the program's own business.
 */
export const BACKGROUND_REFUSAL_WINDOW_MS = 60_000;

/**
 * Background sessions an attach was started for, and until when that holds. Several restarts can
 * name the same conversation — two tiles resumed in one directory, both `--continue`, are refused
 * with the same session id, as is a Restart clicked again on the marker and on the dock card — and
 * Claude Code's session takes one attached terminal: a second attach would contend for it. The
 * first refusal attaches; the rest leave their refusal on screen.
 */
const attachedSessions = new Map<string, number>();

/** Test seam: forget which background sessions were attached. */
export function resetBackgroundAttaches(): void {
  attachedSessions.clear();
}

function claimBackgroundAttach(sessionId: string, now: number): boolean {
  for (const [id, until] of attachedSessions) if (until <= now) attachedSessions.delete(id);
  if (attachedSessions.has(sessionId)) return false;
  attachedSessions.set(sessionId, now + BACKGROUND_REFUSAL_WINDOW_MS);
  return true;
}

/**
 * A resumed `claude` whose conversation is still running as a Claude Code background session
 * refuses and exits, naming the session. The conversation is alive, so the restart is not over:
 * it attaches to it (`claude attach <id>`) through `spawn` — a new block under the refusal, which
 * stays on screen to say why. Once only: an attach that fails is reported by its own block. Both
 * restart paths use it (an inline block's, and a desktop tile's in desktop-restore.ts). Returns
 * the cancel.
 */
export function followBackgroundRefusal(
  executionId: string,
  run: RestartInvocation,
  spawn: (attach: RestartInvocation) => string | null,
  onceExited: (executionId: string, listener: (exit: InlinePtyExit) => void) => () => void = onceInlinePtyExited
): () => void {
  if (!run.command) return () => {};
  let timer: ReturnType<typeof setTimeout> | undefined;
  const cancelWatch = onceExited(executionId, (exit) => {
    if (timer) clearTimeout(timer);
    const sessionId = backgroundSessionIn(exit.screen);
    const attach = sessionId ? attachToBackgroundSession(run, sessionId) : null;
    if (attach && sessionId && claimBackgroundAttach(sessionId, Date.now())) spawn(attach);
  });
  timer = setTimeout(cancelWatch, BACKGROUND_REFUSAL_WINDOW_MS);
  return () => {
    if (timer) clearTimeout(timer);
    cancelWatch();
  };
}

export const RESTART_OWNER_GONE =
  'Not restarted: the tab this terminal belonged to is no longer open.';

/**
 * Resume (OSC 7577): runs the command the lost terminal's own program recorded, exactly as the
 * daemon answered it — argv as given, in its directory (none recorded: the session's own) — as a
 * fresh terminal under the same owner. No resume rule, no alias lookup, no directory question: the
 * program said how it is resumed, and the daemon judged the report.
 */
export function resumeInlinePty(
  deps: Pick<InlinePtyRestartDeps, 'spawn'>,
  ownerProcessId: string,
  cmd: ResumeCommand,
  sessionManagerId?: string,
  /** Auto-continue's ask (auto-continue.ts): the daemon may continue the agent's cut turn once it is back. */
  autoContinue?: AutoContinueAsk
): RestartResult {
  const id = deps.spawn(ownerProcessId, resumeLabel(cmd), {
    command: cmd.argv[0],
    args: cmd.argv.slice(1),
    sessionManagerId,
    ...(cmd.cwd ? { cwd: cmd.cwd } : {}),
    ...(autoContinue ? { autoContinue } : {})
  });
  return id ? { ok: true } : { ok: false, message: RESTART_OWNER_GONE };
}

export function restartInlinePty(
  deps: InlinePtyRestartDeps,
  ownerProcessId: string,
  rec: RestartRecord,
  sessionManagerId?: string,
  /** The directory the user picked in the marker's "Restart in…"; never passed by an automated restart. */
  choice?: RestartChoice,
  /**
   * Auto-continue's ask (auto-continue.ts), carried by the restart's own spawn only — never by the
   * `claude attach` that follows a background refusal, which joins a conversation still running.
   */
  autoContinue?: AutoContinueAsk
): RestartResult | Promise<RestartResult> {
  const spawnRun = (run: RestartInvocation, ask?: AutoContinueAsk) => deps.spawn(ownerProcessId, run.label, {
    command: run.command,
    args: run.args,
    sessionManagerId,
    ...(run.cwd ? { cwd: run.cwd } : {}),
    ...(ask ? { autoContinue: ask } : {})
  });

  const withCwd = (where: StartCwd): RestartResult | Promise<RestartResult> => {
    // No directory recorded, none proven, none chosen: refused, with the question the marker asks.
    if (!where.ok) return where.refusal;
    const placed: RestartRecord = { ...rec, cwd: where.cwd };

    const start = (resolvedArgv?: string[] | null): RestartResult => {
      // In the directory it was started in, resumed the way its program resumes (claude
      // --continue): a bare re-run in the fresh session's `~` was a different project.
      const plan = planRecordedRestart(placed, deps.rules(), resolvedArgv);
      if (!plan.ok) return plan;
      const run = plan.run;
      const id = spawnRun(run, autoContinue);
      if (id) followBackgroundRefusal(id, run, (attach) => spawnRun(attach), deps.onceExited);
      return id ? { ok: true } : { ok: false, message: RESTART_OWNER_GONE };
    };

    // Nothing to resolve: argv recorded, or an empty line.
    const line = stripShellPrefix(placed.command);
    if ((placed.argv && placed.argv.length > 0) || line.length === 0) return start();
    // A host that cannot answer is not a reason to refuse: the typed line runs, and a program the
    // host does not have is reported on the new block by the daemon.
    const resolve = deps.resolve ?? resolveLaunch;
    return resolve(line, { sessionManagerId, cwd: where.cwd }).then((argv) => start(argv), () => start());
  };

  const where = startCwdFor(rec.cwd, recordArgv(rec), sessionManagerId, choice, deps.cwd);
  return where instanceof Promise ? where.then(withCwd) : withCwd(where);
}
