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
 * before this existed.
 */

import { tryRequest } from './rpc';
import { parseCommandLine } from '$lib/utils/command-line';

export interface LaunchArgv {
  command: string | undefined;
  args: string[];
}

/** Silence budget: the host waits briefly for a busy runspace and then expands without it. */
const RESOLVE_TIMEOUT_MS = 10_000;

/** The host's argv for `line`, or null when it could not say. Never throws. */
export async function resolveLaunch(
  line: string,
  where: { sessionManagerId?: string; cwd?: string } = {}
): Promise<string[] | null> {
  if (!line.trim() || !where.sessionManagerId) return null;
  const outcome = await tryRequest<{ argv?: string[] | null }>(
    'pty:resolveLaunch',
    { command: line, sessionManagerId: where.sessionManagerId, ...(where.cwd ? { cwd: where.cwd } : {}) },
    { timeoutMs: RESOLVE_TIMEOUT_MS }
  );
  if (!outcome.ok) return null;
  const argv = outcome.value.argv;
  return Array.isArray(argv) && argv.length > 0 && argv.every((a) => typeof a === 'string') ? argv : null;
}

/** {@link resolveLaunch}, else the line's own words. An empty line is the session's shell. */
export async function launchArgv(
  line: string,
  where: { sessionManagerId?: string; cwd?: string } = {}
): Promise<LaunchArgv> {
  const argv = (await resolveLaunch(line, where)) ?? (line.trim() ? parseCommandLine(line.trim()) : []);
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
}

export function spawnedLaunch(payload: { command?: unknown; args?: unknown; cwd?: unknown }): SpawnedLaunch | undefined {
  const command = typeof payload.command === 'string' && payload.command ? payload.command : undefined;
  const args = Array.isArray(payload.args) && payload.args.every((a) => typeof a === 'string') ? (payload.args as string[]) : undefined;
  const cwd = typeof payload.cwd === 'string' && payload.cwd ? payload.cwd : undefined;
  return command || cwd ? { command, args: command ? args ?? [] : undefined, cwd } : undefined;
}
