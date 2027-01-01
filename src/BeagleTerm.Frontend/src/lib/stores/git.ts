import { tryRequest, type RpcOutcome, RpcError } from '$lib/stores/rpc';

/**
 * The repository a git surface acts on, captured once when the surface is created.
 *
 * Both halves are load-bearing and neither is derivable later:
 *
 *  - `sessionManagerId` says WHICH HOST. It is not the active desktop's session — a widget spawned
 *    from a WSL listing must keep querying that WSL host even while a local terminal is focused.
 *  - `repoPath` says WHICH WORKING TREE, and pins it. The session's cwd moves whenever the user
 *    `cd`s, so a panel that read the session's *current* cwd would silently re-point at another
 *    repository and keep the old title. `GitMessageHandler` takes `cwd` as an explicit override
 *    (`GetString(payload, "cwd") ?? session?.Cwd`), which is exactly this.
 *
 * Spawning a second widget after a `cd` therefore produces a second, independently-bound surface
 * rather than mutating the first.
 */
export interface GitTarget {
  sessionManagerId: string;
  repoPath: string;
}

/** Two targets address the same repository on the same host. */
export function sameGitTarget(a: GitTarget, b: GitTarget): boolean {
  return a.sessionManagerId === b.sessionManagerId && a.repoPath === b.repoPath;
}

/**
 * Reply event for a git method.
 *
 * Mirrors `GitMessageHandler.ResultEvent`. Kept as one function on each side rather than a lookup
 * table so the derivable majority stays derivable and only the two historical exceptions are
 * written down.
 */
export function gitResultEvent(method: string): string {
  if (method === 'git:commitDetail') return 'git:commitDetailData';
  if (method.startsWith('git:bisect:')) return 'git:bisect:result';
  return `${method}:result`;
}

/** Raised when a call is made on a disconnected client. Never reaches the wire. */
export const GIT_DISCONNECTED = 'This panel is disconnected.';

export interface GitClient {
  readonly target: GitTarget;
  /** False while frozen: calls short-circuit and no request reaches the backend. */
  readonly connected: boolean;
  connect(): void;
  /** Freeze. In-flight calls are aborted; the caller keeps whatever it last rendered. */
  disconnect(): void;
  /** Permanently release. Used when the surface is closed. */
  dispose(): void;
  call<TResult = Record<string, unknown>>(
    method: string,
    params?: Record<string, unknown>,
    /**
     * With a signal of its own, the call is a step of work the user started: only that signal ends it, and it is made also
     * when the surface was frozen or closed meanwhile. Whoever passes one does not start such work while frozen.
     */
    options?: { signal?: AbortSignal }
  ): Promise<RpcOutcome<TResult>>;
}

/**
 * A git surface bound to one repository on one host.
 *
 * Every call carries `sessionId` + `cwd`, which the backend has always accepted and echoed — the
 * git widgets simply never sent them, so every `git:*` message ran against whatever session the
 * handler defaulted to and every reply was a broadcast that any listening widget would consume.
 */
export function createGitClient(target: GitTarget): GitClient {
  let connected = true;
  let disposed = false;
  // One controller for the whole client rather than per call: disconnect and close both mean
  // "abandon everything this panel asked for", and neither wants to enumerate in-flight work.
  let lifetime = new AbortController();

  function abortInFlight(): void {
    lifetime.abort();
    lifetime = new AbortController();
  }

  return {
    target,
    get connected() {
      return connected && !disposed;
    },
    connect() {
      if (disposed) return;
      connected = true;
    },
    disconnect() {
      if (!connected) return;
      connected = false;
      abortInFlight();
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      connected = false;
      abortInFlight();
    },
    call<TResult = Record<string, unknown>>(method: string, params: Record<string, unknown> = {}, options: { signal?: AbortSignal } = {}) {
      if (!options.signal && (!connected || disposed)) {
        // Not an error the user needs to see — it is the state they asked for. Reported as a
        // failed outcome so callers have exactly one shape to handle.
        return Promise.resolve<RpcOutcome<TResult>>({
          ok: false,
          error: new RpcError('aborted', method, '', GIT_DISCONNECTED)
        });
      }

      return tryRequest<TResult>(
        method,
        { ...params, sessionId: target.sessionManagerId, cwd: target.repoPath },
        { resultTypes: [gitResultEvent(method)], signal: options.signal ?? lifetime.signal }
      );
    }
  };
}

/** One working tree as `git:worktree:list` reports it. */
export interface WorktreeEntry {
  path: string;
  branch?: string | null;
  isMain?: boolean;
}

/**
 * Where a directory sits in its repository: the working tree that CONTAINS it (`root` — a task
 * worktree is its own project) and the repository's main checkout (`main`).
 */
export interface RepoLocation {
  root: string;
  main: WorktreeEntry | null;
  branch: string | null;
}

function normRepoPath(p: string): string {
  return p.replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

/**
 * Read a `git:worktree:list` reply against the directory it was asked about. Pure, and the ONE
 * reading of that reply: the task store takes `main` from it to cut a worktree, code intelligence
 * takes `root` as the project. The deepest containing tree wins, so a task worktree nested under
 * the main checkout's directory is its own project. Comparison ignores case and separators
 * (Windows paths come back either way); the returned paths are the host's own spelling.
 */
export function repoLocationFrom(reply: unknown, cwd: string): RepoLocation | null {
  const raw = reply && typeof reply === 'object' ? (reply as { worktrees?: unknown }).worktrees : null;
  const trees = (Array.isArray(raw) ? raw : []).filter(
    (w): w is WorktreeEntry =>
      !!w && typeof w === 'object' && typeof (w as WorktreeEntry).path === 'string' && !!(w as WorktreeEntry).path
  );
  if (trees.length === 0) return null;
  const main = trees.find((w) => w.isMain) ?? null;
  const dir = normRepoPath(cwd);
  let best: WorktreeEntry | null = null;
  for (const t of trees) {
    const root = normRepoPath(t.path);
    if (dir === root || dir.startsWith(root + '/')) {
      if (!best || root.length > normRepoPath(best.path).length) best = t;
    }
  }
  // git answered for this cwd, so it IS inside the repository even when no listed tree prefixes
  // it textually (a symlinked or 8.3 spelling): fall back to the main checkout.
  const at = best ?? main;
  if (!at) return null;
  return { root: at.path, main, branch: at.branch ?? null };
}

/**
 * The repository a session's directory belongs to, asked of that session's host. Null when the
 * directory is not in a repository, or the host could not say.
 */
export async function resolveRepo(
  sessionManagerId: string,
  cwd: string,
  signal?: AbortSignal
): Promise<RepoLocation | null> {
  const outcome = await tryRequest<Record<string, unknown>>(
    'git:worktree:list',
    { sessionId: sessionManagerId, cwd },
    { resultTypes: [gitResultEvent('git:worktree:list')], signal }
  );
  return outcome.ok ? repoLocationFrom(outcome.value, cwd) : null;
}
