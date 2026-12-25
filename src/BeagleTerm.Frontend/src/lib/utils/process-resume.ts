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
import { parseCommandLine, stripShellPrefix } from './command-line';
import { parseGone, type GoneWork } from './gone-work';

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
  /**
   * Leave the line alone when the original arguments already contain any of these (the user chose).
   * Matched as an option parser would see them ({@link hasOption}): `--resume` also matches
   * `--resume=abc`, and `-c` also matches inside a cluster such as `-pc`.
   */
  unlessArgs?: string[];
  enabled?: boolean;
}

export const DEFAULT_RESUME_RULES: readonly ResumeRule[] = [
  // `-p`/`--print` is a one-shot: it answers and exits, there is no session to continue.
  { id: 'claude', match: 'claude', resume: '{command} --continue {args}', unlessArgs: ['--continue', '-c', '--resume', '-r', '--print', '-p'] },
  { id: 'opencode', match: 'opencode', resume: '{command} --continue {args}', unlessArgs: ['--continue', '-c', '--session', '-s', '--prompt'] },
  // Google Antigravity's CLI: `--continue` resumes the newest conversation OF THE DIRECTORY (checked against agy
  // 1.5.30), the one the restart spawns in. `--conversation`/`--resume`/`-r` name one already; `-p`/`--print`/
  // `--prompt` is a one-shot; `-i`/`--prompt-interactive` would ask its prompt again, so it is left as it was.
  { id: 'agy', match: 'agy', resume: '{command} --continue {args}', unlessArgs: ['--continue', '-c', '--conversation', '--resume', '-r', '--print', '-p', '--prompt', '--prompt-interactive', '-i'] },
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
  const line = stripShellPrefix(commandLine);
  return line.length > 0 ? parseCommandLine(line) : [];
}

/**
 * A `NAME=value` assignment word: NAME a shell identifier, the value anything, empty included. The
 * same grammar as the host's `CommandAliasResolver.EnvAssignment`, which reads such a prefix out of
 * a wrapper function.
 */
const ASSIGNMENT = /^[A-Za-z_][A-Za-z0-9_]*=/;

/**
 * Options of a program that runs another program: which are flags, which take the next word as
 * their value, and which mean the program after it is not run at all (`command -v`) or cannot be
 * found in the argv (`env -S` splits a string of its own). Read the way getopt reads them: a short
 * cluster (`-iu NAME`, `-uNAME`), `--long=value` or `--long value`, and `--` ends the options.
 */
interface PrefixOptions {
  /** Short options that take a value (the rest of the cluster, else the next word). */
  shortValued?: string;
  /** Long options that take a value. */
  longValued?: readonly string[];
  /** Options after which there is no program to find. */
  stop?: readonly string[];
  /** A bare `-N` / `-+N` is a value, not a flag (nice's legacy adjustment). */
  numeric?: boolean;
  /** NAME=value words follow the options (env). */
  assignments?: boolean;
}

/**
 * Programs whose job is to run the program after them. A restart keeps them verbatim; the resume
 * rule is matched against the program they run. `exec`, `command` and `time` are shell words, but
 * a recorded line is a line, and `nohup`, `nice`, `env` and `time` are programs on every host.
 */
const PREFIX_PROGRAMS: Record<string, PrefixOptions> = {
  env: { shortValued: 'uCS', longValued: ['--unset', '--chdir', '--split-string'], stop: ['-S', '--split-string'], assignments: true },
  nohup: {},
  exec: { shortValued: 'a' },
  command: { stop: ['-v', '-V'] },
  time: { shortValued: 'fo', longValued: ['--format', '--output'] },
  nice: { shortValued: 'n', longValued: ['--adjustment'], numeric: true },
};

/**
 * Where the program behind `spec`'s options starts, from `start`; -1 when there is none to find.
 */
function skipPrefixOptions(parts: readonly string[], start: number, spec: PrefixOptions): number {
  let i = start;
  while (i < parts.length) {
    const p = parts[i];
    if (p === '--') { i++; break; }
    if (p === '-') { i++; continue; } // env's synonym for -i; a no-op elsewhere
    if (!p.startsWith('-')) break;
    if (spec.numeric && /^-\+?\d+$/.test(p)) { i++; continue; }

    if (p.startsWith('--')) {
      const name = p.split('=', 1)[0];
      if (spec.stop?.includes(name)) return -1;
      i += spec.longValued?.includes(name) && !p.includes('=') ? 2 : 1;
      continue;
    }

    // A short cluster: flags, until one that takes a value (the rest of the word, else the next).
    let consumedNext = false;
    for (let k = 1; k < p.length; k++) {
      if (spec.stop?.includes('-' + p[k])) return -1;
      if (spec.shortValued?.includes(p[k])) {
        consumedNext = k === p.length - 1;
        break;
      }
    }
    i += consumedNext ? 2 : 1;
  }
  if (spec.assignments) while (i < parts.length && ASSIGNMENT.test(parts[i])) i++;
  return i < parts.length ? i : -1;
}

/**
 * Where the program starts in an argv that may be prefixed by `NAME=value` assignments and by
 * programs that run another one — `env` with its options, `nohup`, `exec`, `command`, `time`,
 * `nice` — in any combination
 * (`env CLAUDE_CODE_DISABLE_BG_SHELL_PRESSURE_REAP=1 nohup claude --dangerously-skip-permissions`).
 * The prefix is kept verbatim on a restart, so the environment and wrapping the user chose come
 * back with it; only the program after it is matched against a resume rule. -1 when the argv runs
 * no program that can be found (`env` alone, `command -v claude`, `env -S '...'`).
 *
 * The frontend owns this because what it reads is the RECORDED argv (`RestartRecord.argv`, the
 * host's own answer) — asking the host again would add a round trip to a restart for a question
 * the record already answers.
 */
export function programIndex(parts: readonly string[]): number {
  let i = 0;
  while (i < parts.length && ASSIGNMENT.test(parts[i])) i++;
  for (let guard = 0; guard < 16 && i >= 0 && i < parts.length; guard++) {
    const spec = PREFIX_PROGRAMS[programName(parts[i])];
    if (!spec) return i;
    i = skipPrefixOptions(parts, i + 1, spec);
  }
  return i >= 0 && i < parts.length ? i : -1;
}

/**
 * Whether `args` already carry `option`, as an option parser would see them: the word itself,
 * `--long=value` for a long option, or a short option inside a cluster (`-c` in `-pc`). Words
 * after `--` are operands, not options.
 */
export function hasOption(args: readonly string[], option: string): boolean {
  const short = /^-[A-Za-z0-9]$/.test(option) ? option[1] : undefined;
  for (const a of args) {
    if (a === '--') return false;
    if (a === option) return true;
    if (option.startsWith('--') && a.startsWith(option + '=')) return true;
    if (short && /^-[A-Za-z0-9]{2,}$/.test(a) && a.includes(short)) return true;
  }
  return false;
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
  if (at < 0) return plain;
  const prefix = parts.slice(0, at);
  const program = parts[at];
  const name = programName(program);
  const rule = rules.find((r) => r.enabled !== false && r.resume.trim().length > 0 && globMatches(r.match, name));
  if (!rule) return plain;

  const original = parts.slice(at + 1);
  if (rule.unlessArgs?.some((a) => hasOption(original, a))) return { ...plain, ruleId: rule.id };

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

/**
 * What the marker offers when the start directory is not recorded and nothing could prove it: the
 * user picks one. The refusal above stands for every AUTOMATED restart (a replace's casualties,
 * restore) — nothing that runs unattended ever picks a directory. An explicit, visible, editable
 * choice is not the silent wrong-project restart it guards against: the user sees where it will run.
 */
export const RESTART_CHOOSE_CWD =
  'The directory this terminal was started in is not recorded. Choose where to run it: it starts in that directory, and a program like claude continues that directory\'s project.';

/**
 * What a Restart did: started, or not, with the reason the user is shown in its place. A refusal
 * for want of a directory carries `chooseCwd`: the marker turns it into "Restart in…" with
 * `suggested` (the owner shell's current directory, else the host's home) prefilled, and the
 * restart is asked again with the user's choice. `message` is still the refusal, for a caller
 * that cannot ask (an automated restart reports it as is).
 */
export type RestartResult =
  /** Started; `executionId` is the new block when one was made (it carries the Continue note after a replace). */
  | { ok: true; executionId?: string }
  | { ok: false; message: string; chooseCwd?: { suggested?: string } };

/** A directory the user picked for a restart, explicitly, in the marker. */
export interface RestartChoice {
  cwd: string;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * The Claude Code conversation an argv names, when it names exactly one: `--resume <id>`,
 * `-r <id>`, `--resume=<id>`, `--session-id <id>`, or `claude attach <id>`. That id is what the
 * host can map to the conversation's directory (`~/.claude/projects/<dir>/<id>.jsonl` records its
 * `cwd`). Null for `--continue` or a bare `claude`: "the newest conversation of the directory" is
 * a function OF the directory, so it cannot be turned back into one — and it is never guessed.
 */
export function claudeSessionIdIn(argv: readonly string[]): string | null {
  const at = programIndex(argv);
  if (at < 0 || programName(argv[at]) !== 'claude') return null;
  const args = argv.slice(at + 1);
  if (args[0] === 'attach' && args[1] && UUID.test(args[1])) return args[1];
  for (let i = 0; i < args.length; i++) {
    const a = args[i];
    if (a === '--') break;
    if (a === '--resume' || a === '-r' || a === '--session-id') {
      const v = args[i + 1];
      if (v && UUID.test(v)) return v;
      continue;
    }
    const eq = /^--(?:resume|session-id)=(.+)$/.exec(a);
    if (eq && UUID.test(eq[1])) return eq[1];
  }
  return null;
}

/** The argv a record ran, or the typed line split, for reading what it names. */
export function recordArgv(rec: Pick<RestartRecord, 'command' | 'argv'>): string[] {
  return rec.argv && rec.argv.length > 0 ? [...rec.argv] : splitCommandLine(rec.command);
}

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
  /** The lost terminal's id on the daemon that went: the restart's spawn names it so the daemon takes its ledger record. */
  continueOf?: string;
  /**
   * Nobody pressed anything: the server decided it comes back by itself. It runs exactly as recorded. A resume rule
   * (`opencode --continue`) turns it into another command, which is only the user's to ask for.
   */
  byItself?: boolean;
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

/**
 * Claude Code refuses to continue a conversation that is still running as one of its background
 * sessions, and exits:
 *
 *   Your most recent conversation is running in the background (session 3de68b43-…). Use `claude
 *   agents` to find and attach to it, or `claude --resume` to pick another session.
 *
 * That is exactly what a restart's `claude --continue` meets when the conversation outlived the
 * daemon (a `--bg` session, or one Claude Code backgrounded itself). The session id it names is
 * the one to attach to. Null when `screen` says nothing of the kind.
 */
export function backgroundSessionIn(screen: string): string | null {
  // The message wraps at the terminal's width, so whitespace between words may be a line break.
  const flat = screen.replace(/\s+/g, ' ');
  const m = /running in the background \(session ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\)/i.exec(flat);
  return m ? m[1] : null;
}

/**
 * `claude attach <id>` in place of a resumed `claude` that found its conversation running in the
 * background (see {@link backgroundSessionIn}): same prefix (`env X=1 …`), same program, same
 * directory. The original arguments go — `attach` takes none of a session's options, the session
 * already has them. Null when `run` does not run claude.
 */
export function attachToBackgroundSession(run: RestartInvocation, sessionId: string): RestartInvocation | null {
  const parts = [...(run.command ? [run.command] : []), ...run.args];
  const at = programIndex(parts);
  if (at < 0 || programName(parts[at]) !== 'claude') return null;
  const argv = [...parts.slice(0, at + 1), 'attach', sessionId];
  return { label: argv.join(' '), command: argv[0], args: argv.slice(1), cwd: run.cwd, ruleId: run.ruleId };
}

/**
 * What a terminal's own program said it is resumed with (OSC 7577 program resume), as the daemon that
 * ran it recorded and judged it: argv element by element, and the directory to run it in. The
 * frontend never builds or rewrites one — no resume rule applies to it, no line is split — it only
 * offers it ("Resume") and runs it as given.
 */
export interface ResumeCommand {
  argv: string[];
  cwd?: string;
  /** BeagleTerm built it (a /claude chat's init message, an argv naming its conversation); the program did not report it. */
  synthesized?: boolean;
}

/**
 * A resume record, as the daemon that ran the work keeps it (`ProgramResumeStore`): the ONE thing every
 * restart and restore of a terminal or agent chat consumes (`stores/resume-records.ts`).
 *
 * - `argv` — OSC 7577's own record: a terminal's program reported it, or the daemon synthesised it
 *   (`claude … --resume <id>` for a /claude chat, run as a pipes chat; for a terminal, as a terminal).
 * - `acp` — the provider's own conversation id, which `acp:create {resumeAgentSessionId}` resumes
 *   (`session/load`). A `copilot` record (the retired Copilot SDK chats) is ignored: no record.
 */
export type ResumeRecord =
  | ({ kind: 'argv' } & ResumeCommand)
  | { kind: 'acp'; agentSessionId: string; command?: string; cwd?: string; synthesized?: boolean };

/** One record off the wire (`resumable[id]`, `*.attached.resume`, `process:transcript` `resume`), or null when malformed. */
export function parseResumeRecord(value: unknown): ResumeRecord | null {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return null;
  const v = value as Record<string, unknown>;
  const str = (x: unknown): string | undefined => (typeof x === 'string' && x.length > 0 ? x : undefined);
  const cwd = str(v.cwd);
  const synthesized = v.synthesized === true ? { synthesized: true } : {};
  const kind = v.kind ?? 'argv';
  if (kind === 'argv') {
    const argv = v.argv;
    if (!Array.isArray(argv) || argv.length === 0 || !argv.every((a) => typeof a === 'string') || argv[0] === '') return null;
    return { kind: 'argv', argv: [...argv], ...(cwd ? { cwd } : {}), ...synthesized };
  }
  const agentSessionId = str(v.agentSessionId);
  if (!agentSessionId) return null;
  if (kind === 'acp') {
    const command = str(v.command);
    return { kind, agentSessionId, ...(command ? { command } : {}), ...(cwd ? { cwd } : {}), ...synthesized };
  }
  return null; // a kind this page does not know: no record, and the marker offers Start over
}

/** The daemon's `resumable` answer (`sm:processes`, `process:interrupted`): `{ id: record }`, malformed entries dropped. */
export function parseResumeRecords(wire: unknown): Record<string, ResumeRecord> {
  const out: Record<string, ResumeRecord> = {};
  if (!wire || typeof wire !== 'object' || Array.isArray(wire)) return out;
  for (const [id, value] of Object.entries(wire as Record<string, unknown>)) {
    const rec = parseResumeRecord(value);
    if (rec) out[id] = rec;
  }
  return out;
}

/**
 * The `resumable` answer as terminals see it: only argv records, as `ResumeCommand`s. Anything else (an
 * agent kind, a malformed entry) is no entry, and the marker offers the ordinary Restart.
 */
export function parseResumable(wire: unknown): Record<string, ResumeCommand> {
  const out: Record<string, ResumeCommand> = {};
  for (const [id, rec] of Object.entries(parseResumeRecords(wire))) {
    if (rec.kind !== 'argv') continue;
    out[id] = { argv: rec.argv, ...(rec.cwd ? { cwd: rec.cwd } : {}), ...(rec.synthesized ? { synthesized: true } : {}) };
  }
  return out;
}

/**
 * What brings a terminal back, by the server's rule that a command never runs a second time by itself:
 *
 * - `shell` — it only opened a shell: the shell is opened again.
 * - `conversation` — an agent whose conversation is known: that is resumed, from its resume record. Its command line is
 *   not run again; it may hold the first prompt.
 * - `asked` — whoever started it asked for it to be run again.
 * - `none` — nothing does. The user is offered it.
 */
export type ComesBack = 'shell' | 'conversation' | 'asked' | 'none';
const COMES_BACK: ReadonlySet<unknown> = new Set<ComesBack>(['shell', 'conversation', 'asked', 'none']);

/** How a terminal is brought back with nobody asking: its recorded command is started, or its conversation is resumed. */
export type ReturnsBy = 'restart' | 'conversation';

/**
 * The one reading of "comes back by itself". Null when it doesn't: the server said no, said nothing, or didn't say what
 * coming back means (an older server, which would have run any command again).
 */
export function returnsBy(decision: Pick<Continuable, 'restart' | 'back'> | null | undefined): ReturnsBy | null {
  if (decision?.restart !== true) return null;
  switch (decision.back) {
    case 'conversation': return 'conversation';
    case 'shell': case 'asked': return 'restart';
    default: return null;
  }
}

/** `back` off the wire, or undefined when it is absent or not a word this page knows. */
export function parseComesBack(value: unknown): ComesBack | undefined {
  return COMES_BACK.has(value) ? (value as ComesBack) : undefined;
}

/**
 * What the daemon decided comes back by itself after a stop or replace cut a terminal off (its shutdown ledger):
 * `restart` it without a click, and — the daemon's part, after the restart names it with `continueOf` — `continue`
 * an agent that was not idle when the shutdown was announced.
 */
export interface Continuable {
  restart: boolean;
  continue: boolean;
  /** What coming back means for it (`ComesBack`); absent from a server too old to say, or a word this page doesn't know. */
  back?: ComesBack;
  /** The reason in a word (`agent-was-working`, `not-rerunnable`, `auto-restart-off`, …). */
  why: string;
  /**
   * Where the terminal's work was when it was cut off, as the daemon recorded it: its restart (`continueOf`) starts
   * there whatever directory the page sends. A fact for the marker — a terminal whose start directory the page never
   * recorded need not ask the user where to run it.
   */
  cwd?: string;
  /** It ended with the computer: what it was (`gone-work.ts`). A command is then never started without a press. */
  gone?: GoneWork;
}

/** The daemon's `continuable` answer (`sm:processes`, `process:interrupted`): `{ id: decision }`, malformed entries dropped. */
export function parseContinuable(wire: unknown): Record<string, Continuable> {
  const out: Record<string, Continuable> = {};
  if (!wire || typeof wire !== 'object' || Array.isArray(wire)) return out;
  for (const [id, value] of Object.entries(wire as Record<string, unknown>)) {
    if (!value || typeof value !== 'object') continue;
    const v = value as { restart?: unknown; continue?: unknown; why?: unknown; cwd?: unknown; gone?: unknown; back?: unknown };
    if (typeof v.restart !== 'boolean') continue;
    const gone = parseGone(v.gone, v.cwd);
    const back = parseComesBack(v.back);
    out[id] = {
      restart: v.restart, continue: v.continue === true, why: typeof v.why === 'string' ? v.why : '',
      ...(back ? { back } : {}),
      ...(typeof v.cwd === 'string' && v.cwd.length > 0 && v.cwd.length <= 4096 ? { cwd: v.cwd } : {}),
      ...(gone ? { gone } : {})
    };
  }
  return out;
}

/** The line a Resume button names (its tooltip): the argv as it will run. */
export function resumeLabel(cmd: ResumeCommand): string {
  return cmd.argv.map((a) => (a === '' || /[\s"'\\]/.test(a) ? JSON.stringify(a) : a)).join(' ');
}

/** The parts of an interruption that decide what its pane marker offers for a lost terminal. */
export interface LostSessionActions {
  reason: string;
  restart?: unknown;
  resume?: unknown;
  resumeCommand?: (sessionId: string) => ResumeCommand | undefined;
  gone?: (sessionId: string) => GoneWork | undefined;
}

/**
 * What the marker of a terminal lost to a daemon restart offers: **Resume** when its program left a
 * resume command (OSC 7577) and the reporter can run it, else **Restart** when the reporter can restart
 * it (the recorded command line, as before), else nothing. Never an automatic relaunch: both are the
 * user's click.
 */
export function lostSessionAction(entry: LostSessionActions | undefined, sessionId: string): 'resume' | 'restart' | null {
  if (!entry || entry.reason !== 'daemon-restarted') return null;
  // A shell opens as a shell: what ran in it is offered there, not started in its place.
  if (entry.resume && !entry.gone?.(sessionId)?.shell && entry.resumeCommand?.(sessionId)) return 'resume';
  return entry.restart ? 'restart' : null;
}
