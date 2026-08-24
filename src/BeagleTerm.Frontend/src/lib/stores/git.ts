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
    params?: Record<string, unknown>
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
    call<TResult = Record<string, unknown>>(method: string, params: Record<string, unknown> = {}) {
      if (!connected || disposed) {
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
        { resultTypes: [gitResultEvent(method)], signal: lifetime.signal }
      );
    }
  };
}
