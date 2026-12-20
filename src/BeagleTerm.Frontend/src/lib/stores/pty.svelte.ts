import { flushSync } from 'svelte';
import { userOpened } from './user-open';
import { on, send } from './messages';
import { tryRequest } from './rpc';
import type {
  PtyResolveCommandResultPayload,
  WorkspaceConnectionStatus,
  WorkspaceRemoteSession,
  WorkspaceSessionsPayload,
  WorkspaceErrorPayload
} from '$lib/types';

/**
 * Workspace connection tracking
 */
export interface WorkspaceConnection {
  status: WorkspaceConnectionStatus;
  sessions: WorkspaceRemoteSession[];
  error?: string;
}

/**
 * Outcome of a `pty:resolveCommand` round-trip.
 *
 * `failure` is set when the command type could not be determined at all —
 * timeout, bridge rejection, or a backend-reported error. It is a user-facing
 * reason string, not a debug detail: callers surface it instead of routing the
 * command anywhere.
 */
export interface PtyResolveOutcome {
  recommendPty: boolean;
  failure?: string;
  /**
   * Set only when the typed command was an alias or thin wrapper function: the command line
   * it expands to. A PTY spawns an executable directly — there is no shell to expand aliases
   * — so callers must launch THIS rather than what the user typed, or the spawn fails with
   * "could not start terminal process".
   */
  resolvedCommand?: string;
}

/**
 * Store for PTY command routing (`resolveCommand`) and workspace connection tracking.
 * PTY session lifecycle (create, exit, background, foreground) is managed by the desktop store.
 *
 * It used to also keep, per `pty:*` session, the terminal mode (`pty:modeChanged`), a buffer of
 * every `pty:richOutput` chunk (up to 10 000 per session), and iframe requests — none of which had
 * a reader anywhere in the app, and none of which was ever deleted when its session ended. A
 * long-lived page accumulated a capped buffer for every legacy PTY session it ever saw. They are
 * gone; `pty-unverified.ts` still listens to `pty:richOutput` as evidence of life, which is the
 * one use the event has.
 */
function createPtyStore() {
  // Aborted by cleanup() so in-flight resolves settle with the store rather than outliving it.
  // Recreated by initialize(), since an AbortSignal cannot be un-aborted.
  let lifetime = new AbortController();

  // Workspace connection state (host -> connection info)
  let workspaceConnections = $state<Map<string, WorkspaceConnection>>(new Map());

  // Unsubscribe functions for cleanup
  let unsubscribes: (() => void)[] = [];

  /**
   * Initialize the store by subscribing to PTY I/O events from the backend.
   * Should be called once on component mount.
   */
  function initialize() {
    // Clean up any existing subscriptions
    cleanup();

    // Command-type resolution — correlation, the silence deadline (restarted by
    // `pty:resolveCommand:progress` and by the generic `rpc:progress`), and the fail-fast on a
    // dropped link all live in `rpc.ts` now. See `resolveCommand`.

    // Subscribe to workspace:sessions events (remote session list)
    unsubscribes.push(
      on<WorkspaceSessionsPayload>('workspace:sessions', (payload) => {
        const existing = workspaceConnections.get(payload.host);
        workspaceConnections.set(payload.host, {
          status: 'connected',
          sessions: payload.sessions,
          error: existing?.error
        });
        // Force reactivity by reassigning
        workspaceConnections = new Map(workspaceConnections);
        flushSync();
      })
    );

    // Subscribe to workspace:error events
    unsubscribes.push(
      on<WorkspaceErrorPayload>('workspace:error', (payload) => {
        workspaceConnections.set(payload.host, {
          status: 'error',
          sessions: [],
          error: payload.error
        });
        workspaceConnections = new Map(workspaceConnections);
        flushSync();
      })
    );

    // Keep workspace connection status in sync with the authoritative connection:stateChanged
    // signal (the same event connectionStore consumes). Without this, workspaceConnections went
    // permanently stale on a remote disconnect — two stores holding divergent connection truth.
    unsubscribes.push(
      on<{ connectionKey: string; state: string }>('connection:stateChanged', (payload) => {
        const target = hostPart(payload.connectionKey);
        let changed = false;
        for (const [host, conn] of workspaceConnections) {
          if (hostPart(host) !== target) continue;
          const nextStatus: WorkspaceConnectionStatus | undefined =
            payload.state === 'disconnected' || payload.state === 'failed'
              ? 'disconnected'
              : payload.state === 'reconnecting' || payload.state === 'connecting'
                ? 'connecting'
                : undefined; // 'connected' is owned by the workspace:sessions handler
          if (nextStatus && conn.status !== nextStatus) {
            workspaceConnections.set(host, { ...conn, status: nextStatus });
            changed = true;
          }
        }
        if (changed) {
          workspaceConnections = new Map(workspaceConnections);
          flushSync();
        }
      })
    );

    // Fail-fast on a dropped link is the RPC layer's job now — it settles every in-flight request,
    // not only this store's. Without it, each await hung the full silence budget during a blip.
  }

  /**
   * Extract the bare host from a connectionKey or workspace host string so the two can be matched
   * regardless of user@ prefix or :port suffix. WSL distro keys (no @/port) pass through unchanged.
   *   alice@myhost:22 -> myhost ; myhost:22 -> myhost ; Ubuntu -> Ubuntu
   */
  function hostPart(key: string): string {
    let h = key.includes('@') ? key.slice(key.indexOf('@') + 1) : key;
    const colon = h.lastIndexOf(':');
    if (colon > -1 && /^\d+$/.test(h.slice(colon + 1))) h = h.slice(0, colon);
    return h;
  }

  /**
   * Clean up event subscriptions
   */
  function cleanup() {
    unsubscribes.forEach((unsub) => unsub());
    unsubscribes = [];

    // Clear workspace state
    workspaceConnections.clear();

    // Settle any in-flight resolve rather than leaving it attached to a store that is gone.
    lifetime.abort();
    lifetime = new AbortController();
  }

  /**
   * Resolve whether a command should run in PTY mode by asking the backend.
   * The backend checks CommandAliasResolver overrides, PS aliases, then Get-Command.
   *
   * `recommendPty` is true for a native executable / external script, false for
   * PowerShell-native (cmdlet, function, alias, script).
   *
   * When resolution *fails* — the request times out, the bridge rejects, or the
   * backend reports it could not classify the command — `failure` carries the
   * reason and `recommendPty` is false. Callers must surface `failure` to the
   * user rather than launching a PTY: defaulting to PTY on failure produced a
   * blank terminal with no error for an unknown command, an unreachable bridge,
   * and a dead backend alike.
   */
  /**
   * Ask the backend whether a command needs a PTY, and what it expands to.
   *
   * `sessionManagerId` matters: routing is decided by `Get-Command` inside a runspace, and
   * the answer is only right if that is the SAME runspace the command will execute in. The
   * session manager id is the key the server registry uses for execution; keying the lookup
   * on anything else resolves against a freshly-created runspace that holds none of the
   * user's profile aliases or functions, so every one of them answers "unknown".
   */
  async function resolveCommand(
    command: string,
    sessionId?: string,
    sessionManagerId?: string
  ): Promise<PtyResolveOutcome> {
    // Budget for SILENCE, not for the whole resolve: `pty:resolveCommand:progress` and the generic
    // `rpc:progress` both restart it. A fixed total-duration deadline could not tell a slow resolve
    // from a dead backend, and reported one as the other — a cold session build took ~10s and every
    // command issued in that window was failed here, which is what looked like `ls` doing nothing.
    const timeoutMs = sessionId ? 10_000 : 3_000;
    const fail = (reason: string): PtyResolveOutcome => {
      console.error(`[pty] resolveCommand("${command}"): ${reason}`);
      return { recommendPty: false, failure: reason };
    };

    // A failed resolve does not degrade the command, it cancels it — so every failure route
    // (silence, dropped link, backend error, store cleanup) has to reach the caller as `failure`
    // rather than as a rejection it might not be catching.
    const ask = () => tryRequest<PtyResolveCommandResultPayload>(
      'pty:resolveCommand',
      { command, sessionId, sessionManagerId },
      { timeoutMs, signal: lifetime.signal }
    );
    let outcome = await ask();
    // A resolve only asks; asking twice is harmless. A backend that was briefly unable to read
    // its socket (a reconnect holding its threads) used to cost the command outright — the
    // user's `ls` failed with "no reply" a moment before the backend would have answered.
    if (!outcome.ok && outcome.error.code === 'timeout' && !lifetime.signal.aborted) outcome = await ask();

    if (!outcome.ok) return fail(outcome.error.message);

    return {
      recommendPty: outcome.value.recommendPty,
      resolvedCommand: outcome.value.resolvedCommand ?? undefined
    };
  }

  /**
   * Connect to a workspace host. Sets status to 'connecting' and sends
   * the workspace:connect message. The backend responds with workspace:sessions
   * or workspace:error.
   */
  function connectWorkspace(host: string): void {
    workspaceConnections.set(host, { status: 'connecting', sessions: [] });
    workspaceConnections = new Map(workspaceConnections);
    send('workspace:connect', { host, ...userOpened() });
  }

  /**
   * Attach to an existing remote session on a workspace host.
   * The backend responds with pty:created (same shape as a local session).
   */
  function attachWorkspaceSession(host: string, sessionId: string, cols = 80, rows = 24): void {
    send('workspace:attach', { host, sessionId, cols, rows });
  }

  /**
   * Get the connection info for a workspace host.
   */
  function getWorkspaceConnection(host: string): WorkspaceConnection | undefined {
    return workspaceConnections.get(host);
  }

  /**
   * Disconnect from a workspace (local state only -- removes tracking).
   */
  function disconnectWorkspace(host: string): void {
    workspaceConnections.set(host, {
      status: 'disconnected',
      sessions: [],
    });
    workspaceConnections = new Map(workspaceConnections);
  }

  return {
    // Methods - lifecycle
    initialize,
    cleanup,

    // Methods - command analysis
    resolveCommand,

    // Methods - workspace management
    get workspaceConnections() {
      return workspaceConnections;
    },
    connectWorkspace,
    attachWorkspaceSession,
    getWorkspaceConnection,
    disconnectWorkspace
  };
}

export const ptyStore = createPtyStore();
