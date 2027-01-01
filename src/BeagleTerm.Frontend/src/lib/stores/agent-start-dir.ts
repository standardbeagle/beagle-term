/**
 * Where `/acp --cwd <path>` and `/claude --cwd <path>` start their agent (§6.3): the host decides what the typed
 * path names — `~`, or a path relative to the session's current directory — and whether it is there
 * (`process:resolve-path`, the daemon's `PrintedPathResolver`). The window never builds a path on a host it is not.
 */
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';

export type AgentStartDir = { ok: true; cwd: string } | { ok: false; error: string };

/** @param from What a relative path is relative to; the session's current directory when not given. */
export async function resolveAgentStartDir(sessionManagerId: string | undefined, typed: string, from?: string | null): Promise<AgentStartDir> {
  const base = from ? from : sessionManagerId ? sessionManagerStore.getCwd(sessionManagerId) : undefined;
  if (sessionManagerId) {
    const outcome = await tryRequest<{ path?: string | null; exists?: boolean }>('process:resolve-path', {
      sessionManagerId, path: typed, ...(base ? { fallbackCwd: base } : {})
    }, { timeoutMs: 5_000 });
    if (outcome.ok) {
      return outcome.value.exists && outcome.value.path
        ? { ok: true, cwd: outcome.value.path }
        : { ok: false, error: `No such directory on this session's host: ${typed}` };
    }
    // The path is on another host than the daemon that would start the agent: it starts nowhere.
    if ((outcome.error.payload as { code?: unknown } | undefined)?.code === 'host-work-unavailable') return { ok: false, error: outcome.error.message };
  }
  // No session to ask, or a host too old to answer: an absolute path goes as typed (the host still refuses one that
  // is not a directory); anything else cannot be placed without the host.
  return /^(\/|[A-Za-z]:[\\/]|\\\\)/.test(typed)
    ? { ok: true, cwd: typed }
    : { ok: false, error: `Could not resolve ${typed} on this session's host; give an absolute path` };
}

/** Where `/claude` starts and the flags it starts with: the line's folder and its `--add-dir`s, each as the host names it. */
export async function resolveClaudeStart(
  sessionManagerId: string | undefined, start: { cwd?: string; args?: string[]; addDirs?: string[] }
): Promise<{ ok: true; cwd?: string; args: string[] } | { ok: false; error: string }> {
  const typed = [...(start.cwd ? [start.cwd] : []), ...(start.addDirs ?? [])];
  const args = [...(start.args ?? [])];
  let cwd: string | undefined;
  const dirs = await Promise.all(typed.map((dir) => resolveAgentStartDir(sessionManagerId, dir)));
  for (const [i, dir] of dirs.entries()) {
    if (!dir.ok) return dir;
    if (i === 0 && start.cwd) cwd = dir.cwd; else args.push('--add-dir', dir.cwd);
  }
  return { ok: true, args, ...(cwd ? { cwd } : {}) };
}
