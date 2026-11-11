/**
 * How a terminal process is started again after the daemon that held it went away.
 *
 * A restart used to re-run the recorded command line in whatever directory the fresh session
 * happened to be in — `~`, after a daemon upgrade. For `claude` that is a different project and
 * therefore a different (empty) conversation list. Two things fix it, and both live here:
 *
 *  1. The directory the process was STARTED in is recorded with it (see `recordInlinePty`), and the
 *     restart spawns there. That alone is what makes a program that keys its state off the working
 *     directory (claude, opencode, git, make) come back as itself.
 *  2. A {@link ResumeRule} says how a specific program continues its work: `claude` gets
 *     `--continue`, which resumes the newest conversation OF THAT DIRECTORY.
 *
 * Rules are data, not code: the built-ins below are only the defaults the Settings screen starts
 * from, and a user rule with the same `id` replaces the built-in. Matching is on the program name,
 * never on the full line, so `claude --model opus` and `/usr/bin/claude` are the same program.
 */

import { tileArgv } from './desktop-pty-tile';
import { parseCommandLine } from './command-line';

export interface ResumeRule {
  /** Stable key. A user rule with a built-in's id overrides it. */
  id: string;
  /** Program name, compared to the basename of argv[0] without `.exe`, case-insensitively. `*` is a wildcard. */
  match: string;
  /**
   * The command line to run instead. `{command}` is the original program, `{args}` its original
   * arguments. Empty means: run the original line unchanged (the rule then only documents a program).
   */
  resume: string;
  /** Leave the line alone when the original arguments already contain any of these (the user chose). */
  unlessArgs?: string[];
  enabled?: boolean;
}

export const DEFAULT_RESUME_RULES: readonly ResumeRule[] = [
  { id: 'claude', match: 'claude', resume: '{command} --continue {args}', unlessArgs: ['--continue', '-c', '--resume', '-r'] },
  { id: 'opencode', match: 'opencode', resume: '{command} --continue {args}', unlessArgs: ['--continue', '-c', '--session', '-s', '--prompt'] },
];

export interface RestartInvocation {
  /** Tile label: the line as it will run. */
  label: string;
  command: string | undefined;
  args: string[];
  /** Where to spawn. Undefined: no directory was recorded, so the session's own. */
  cwd: string | undefined;
  /** The rule that rewrote the line, if one did. */
  ruleId: string | undefined;
}

/** `/usr/bin/Claude.exe` → `claude`. */
export function programName(argv0: string): string {
  const base = argv0.split(/[\\/]/).pop() ?? argv0;
  return base.replace(/\.exe$/i, '').toLowerCase();
}

function globMatches(pattern: string, name: string): boolean {
  const re = new RegExp('^' + pattern.toLowerCase().replace(/[.+^${}()|[\]\\?]/g, '\\$&').replace(/\*/g, '.*') + '$');
  return re.test(name);
}

/** Built-ins first, then user rules; a user rule with a built-in's id takes its place. */
export function mergeRules(user: readonly ResumeRule[] | undefined): ResumeRule[] {
  const byId = new Map<string, ResumeRule>(DEFAULT_RESUME_RULES.map((r) => [r.id, r]));
  for (const rule of user ?? []) byId.set(rule.id, rule);
  return [...byId.values()].filter((r) => r.enabled !== false);
}

/**
 * Splits `/x claude --model opus` into its program and arguments — with the tokenizer the prompt's
 * own PTY route uses, so a quoted argument stays whole. A whitespace split turned an alias's
 * expansion (`claude --append-system-prompt 'be terse'`, quoted by the backend) into `'be` and
 * `terse'`.
 */
export function splitCommandLine(commandLine: string): string[] {
  const line = commandLine.replace(/^\/x\s*/, '').trim();
  return line.length > 0 ? parseCommandLine(line) : [];
}

/**
 * Where the program starts in a line that may be prefixed by `env` and `NAME=value` assignments
 * (`env CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP=1 claude --dangerously-skip-permissions`). The
 * prefix is kept verbatim on a restart, so the environment the user chose comes back with it; only
 * the program after it is matched against a resume rule.
 */
function programIndex(parts: readonly string[]): number {
  let i = 0;
  if (programName(parts[0] ?? '') === 'env') {
    i = 1;
    while (i < parts.length) {
      if (/^(-u|-C|-S|--unset|--chdir|--split-string)$/.test(parts[i])) i += 2; // option plus its value
      else if (/^-\S*$/.test(parts[i]) || /^[A-Za-z_][A-Za-z0-9_]*=/.test(parts[i])) i++;
      else break;
    }
  } else {
    while (i < parts.length - 1 && /^[A-Za-z_][A-Za-z0-9_]*=/.test(parts[i])) i++;
  }
  return Math.min(i, Math.max(parts.length - 1, 0));
}

export function restartInvocation(
  commandLine: string,
  cwd: string | null | undefined,
  rules: readonly ResumeRule[]
): RestartInvocation {
  const parts = splitCommandLine(commandLine);
  return restartParts(parts, cwd, rules, commandLine);
}

function restartParts(
  parts: string[],
  cwd: string | null | undefined,
  rules: readonly ResumeRule[],
  commandLine: string = parts.join(' ')
): RestartInvocation {
  const spawnCwd = cwd && cwd.length > 0 ? cwd : undefined;
  const plain: RestartInvocation = {
    label: commandLine || '(shell)', command: parts[0], args: parts.slice(1), cwd: spawnCwd, ruleId: undefined
  };
  if (parts.length === 0) return plain;

  const at = programIndex(parts);
  const prefix = parts.slice(0, at);
  const program = parts[at];
  const name = programName(program);
  const rule = rules.find((r) => r.enabled !== false && r.resume.trim().length > 0 && globMatches(r.match, name));
  if (!rule) return plain;

  const original = parts.slice(at + 1);
  if (rule.unlessArgs?.some((a) => original.includes(a))) return { ...plain, ruleId: rule.id };

  const argv = [...prefix, ...rule.resume.trim().split(/\s+/).flatMap((tok) =>
    tok === '{command}' ? [program] : tok === '{args}' ? original : [tok])];
  return {
    label: argv.join(' '), command: argv[0], args: argv.slice(1), cwd: spawnCwd, ruleId: rule.id
  };
}

/**
 * Why a restart was not started. A restart that cannot be run in the directory the process was
 * started in is refused rather than run somewhere else: a program that keys its state off its
 * working directory (claude, git, make) comes back as a different project, and nothing says so.
 */
export const RESTART_NEEDS_CWD =
  'Not restarted: the directory this terminal was started in is not recorded, and restarting it elsewhere would run it in a different project. Start it again from the directory you want.';

export type RestartPlan = { ok: true; run: RestartInvocation } | { ok: false; message: string };

/** {@link restartInvocation} for a command line, refusing when the start directory is unknown. */
export function planRestart(commandLine: string, cwd: string | null | undefined, rules: readonly ResumeRule[]): RestartPlan {
  if (!cwd) return { ok: false, message: RESTART_NEEDS_CWD };
  return { ok: true, run: restartInvocation(commandLine, cwd, rules) };
}

/** What a Restart did: started, or not, with the reason the user is shown in its place. */
export type RestartResult = { ok: true } | { ok: false; message: string };

/** The parts of a recorded inline terminal a restart is planned from. */
export interface RestartRecord {
  /** The line as typed: the label, and the fallback when nothing better was recorded. */
  command: string;
  /**
   * What was actually spawned. A typed alias (`cdsp` → `claude --dangerously-skip-permissions`)
   * only exists inside the PowerShell runspace; the PTY exec'd its expansion. Replaying the typed
   * text asked the host for a program called `cdsp`, which does not exist, and the restart died.
   */
  argv?: readonly string[] | null;
  cwd?: string | null;
}

/**
 * Plans the restart of a recorded inline terminal: from its spawned argv when recorded, else from
 * `resolvedArgv` (the host's launch of the typed line, for a record from before argv was kept),
 * else from the typed line itself.
 */
export function planRecordedRestart(
  rec: RestartRecord,
  rules: readonly ResumeRule[],
  resolvedArgv?: readonly string[] | null
): RestartPlan {
  const argv = rec.argv && rec.argv.length > 0 ? rec.argv : resolvedArgv && resolvedArgv.length > 0 ? resolvedArgv : null;
  if (argv) return planTileRestart(argv[0], argv.slice(1), rec.cwd, rules);
  return planRestart(rec.command, rec.cwd, rules);
}

/** The same for a tile, whose argv is recorded as a list (a quoted argument must not be re-split). */
export function planTileRestart(
  command: string | null | undefined,
  args: readonly string[] | null | undefined,
  cwd: string | null | undefined,
  rules: readonly ResumeRule[]
): RestartPlan {
  if (!cwd) return { ok: false, message: RESTART_NEEDS_CWD };
  // tileArgv: recorded args verbatim, or the legacy `/x ...` line split once.
  const tile = tileArgv({ command, args });
  const argv = [...(tile.command ? [tile.command] : []), ...tile.args];
  if (argv.length === 0) return { ok: true, run: { label: '(shell)', command: undefined, args: [], cwd, ruleId: undefined } };
  const run = restartParts(argv, cwd, rules);
  return { ok: true, run };
}
