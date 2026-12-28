/**
 * What a terminal started from a typed line runs — asked of the host that will run it.
 *
 * A PTY execs its program directly: no shell sits between the line and the process, so nothing
 * expands an alias, `~`, `$VAR` or a glob unless something does it on purpose. The daemon does
 * (`ps.resolveLaunch`, `CommandAliasResolver.ResolveLaunch`), in the session the line was typed
 * in, against the directory the program will start in. This module is the frontend's only way to
 * turn a line into an argv for spawning; the prompt's own PTY route gets the same answer inside
 * `sm:exec:routed`.
 *
 * The typed words are the fallback, never the plan: a daemon that predates the method, or a line
 * only a shell can expand (`$(...)`), leaves nothing better — and that is what every spawn did
 * before this existed. A session that has ENDED is not such a case: the line meant something there,
 * so the tab connects again and is asked again, and failing that nothing is started.
 */

import { tryRequest } from './rpc';
import { parseCommandLine } from '$lib/utils/command-line';
import type { RepoIdentity } from '$lib/types/terminal';

export interface LaunchArgv {
  command: string | undefined;
  args: string[];
}

/** Silence budget: the host waits briefly for a busy runspace and then expands without it. */
const RESOLVE_TIMEOUT_MS = 10_000;

/** Shown in place of the terminal when the session a line was typed in has ended and no new one could be asked. */
export const LAUNCH_NOT_CHECKED =
  'Not started: the session this was typed in has ended, so BeagleTerm could not check what the command runs. Run it again once the tab is connected.';

/** {@link resolveLaunch}: the session has ended, and connecting again did not give one to ask. */
export class LaunchNotCheckedError extends Error {
  constructor() {
    super(LAUNCH_NOT_CHECKED);
    this.name = 'LaunchNotCheckedError';
  }
}

export interface LaunchWhere {
  sessionManagerId?: string;
  cwd?: string;
  /** Connects the tab the line belongs to again: its new session manager, or null. Left out: it has none. */
  reconnect?: () => Promise<string | null>;
}

const ENDED = Symbol('ended');

/**
 * The host's argv for `line`, or null when it could not say.
 * @throws {LaunchNotCheckedError} the session has ended; the typed words must not be started in its place.
 */
export async function resolveLaunch(line: string, where: LaunchWhere = {}): Promise<string[] | null> {
  const { reconnect, ...at } = where;
  const first = await askHost(line, at);
  if (first !== ENDED) return first;
  // Nothing ran, so asking again is safe: once, on the session the tab gets.
  const sessionManagerId = reconnect ? await reconnect().catch(() => null) : null;
  const second = sessionManagerId ? await askHost(line, { ...at, sessionManagerId }) : ENDED;
  if (second === ENDED) throw new LaunchNotCheckedError();
  return second;
}

async function askHost(
  line: string, where: { sessionManagerId?: string; cwd?: string }
): Promise<string[] | null | typeof ENDED> {
  if (!line.trim() || !where.sessionManagerId) return null;
  const outcome = await tryRequest<{ argv?: string[] | null }>(
    'pty:resolveLaunch',
    { command: line, sessionManagerId: where.sessionManagerId, ...(where.cwd ? { cwd: where.cwd } : {}) },
    { timeoutMs: RESOLVE_TIMEOUT_MS }
  );
  if (!outcome.ok) {
    return (outcome.error.payload as { code?: unknown } | undefined)?.code === 'session-manager-gone' ? ENDED : null;
  }
  const argv = outcome.value.argv;
  return Array.isArray(argv) && argv.length > 0 && argv.every((a) => typeof a === 'string') ? argv : null;
}

/**
 * {@link resolveLaunch}, else the line's own words. An empty line is the session's shell. `error`: start
 * nothing and show it.
 */
export async function launchArgv(line: string, where: LaunchWhere = {}): Promise<LaunchArgv | { error: string }> {
  let argv: string[] | null;
  try {
    argv = await resolveLaunch(line, where);
  } catch (err) {
    if (err instanceof LaunchNotCheckedError) return { error: err.message };
    throw err;
  }
  argv ??= line.trim() ? parseCommandLine(line.trim()) : [];
  return { command: argv[0], args: argv.slice(1) };
}

/**
 * What a `process:spawned` reply says was started. The daemon answers with the argv it ran and
 * the directory it ran it in (`ProcessRpcHandler`); an older daemon answers with neither.
 */
export interface SpawnedLaunch {
  command?: string;
  args?: string[];
  cwd?: string;
  /** The repository `cwd` is in, as the daemon read it at the spawn; absent from an older daemon. */
  repo?: RepoIdentity;
  /**
   * The session manager that answered the spawn. It can differ from the one asked: a spawn refused
   * because its manager was retired (the host's daemon was replaced) is resent on the process's new
   * one, and whatever later addresses this process must use the manager it actually lives under.
   */
  sessionManagerId?: string;
}

export function spawnedLaunch(payload: { command?: unknown; args?: unknown; cwd?: unknown; repo?: unknown; sessionManagerId?: unknown }): SpawnedLaunch | undefined {
  const command = typeof payload.command === 'string' && payload.command ? payload.command : undefined;
  const args = Array.isArray(payload.args) && payload.args.every((a) => typeof a === 'string') ? (payload.args as string[]) : undefined;
  const cwd = typeof payload.cwd === 'string' && payload.cwd ? payload.cwd : undefined;
  const repo = cwd ? repoIdentityOf(payload.repo) : undefined;
  const sessionManagerId = typeof payload.sessionManagerId === 'string' && payload.sessionManagerId ? payload.sessionManagerId : undefined;
  if (!command && !cwd) return sessionManagerId ? { sessionManagerId } : undefined;
  return { command, args: command ? args ?? [] : undefined, cwd, ...(repo ? { repo } : {}), ...(sessionManagerId ? { sessionManagerId } : {}) };
}

function repoIdentityOf(value: unknown): RepoIdentity | undefined {
  if (!value || typeof value !== 'object') return undefined;
  const state = (value as { state?: unknown }).state;
  return state === 'repo' || state === 'none' || state === 'error' ? (value as RepoIdentity) : undefined;
}
