import { SvelteMap } from 'svelte/reactivity';
import { on, send, onConnectionChange } from './messages';
import type {
  TerminalMode,
  TerminalModeReason,
  PtyModeChangedPayload,
  PtyRichOutputPayload,
  PtyAnalyzeCommandResultPayload,
  PtyResolveCommandResultPayload,
  CommandAnalysis,
  IframeRequestPayload,
  IframeReleasePayload,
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
}

/**
 * Cap on retained rich-output chunks per session. Bounds memory on long-lived sessions
 * (the buffer was previously pushed to without limit). Mirrors desktop store MAX_OUTPUTS.
 */
const MAX_RICH_OUTPUT_CHUNKS = 10000;

/**
 * Store for managing low-level PTY I/O: terminal mode tracking, rich output buffers, iframe state.
 * PTY session lifecycle (create, exit, background, foreground) is now managed by desktop store.
 * Uses Svelte 5 runes for reactive state management.
 */
function createPtyStore() {
  // Track terminal mode per session (sessionId -> mode state).
  // SvelteMap (not a $state-wrapped plain Map): Svelte 5 does NOT proxy Map/Set mutations, so
  // in-place .set/.delete/.clear on a plain $state Map never triggers derived/effect updates
  // (e.g. hasActiveIframe below would go stale). SvelteMap makes each mutation reactive.
  const sessionModes = new SvelteMap<string, { mode: TerminalMode; reason: TerminalModeReason }>();

  // Rich output buffer per session (for hybrid rendering)
  const richOutputBuffers = new SvelteMap<string, string[]>();

  // Iframe state per session (sessionId -> iframe request payload)
  const iframeStates = new SvelteMap<string, IframeRequestPayload>();

  // Callbacks for mode changes and rich output
  const modeChangeCallbacks: Array<(sessionId: string, mode: TerminalMode, reason: TerminalModeReason) => void> = [];
  const richOutputCallbacks: Array<(sessionId: string, data: string) => void> = [];

  // Track pending command analysis promises
  const pendingAnalyzes = new Map<
    string,
    {
      resolve: (result: CommandAnalysis) => void;
      reject: (error: Error) => void;
      timeoutId: ReturnType<typeof setTimeout>;
    }
  >();

  // Track pending command type resolution promises
  const pendingResolves = new Map<
    string,
    {
      resolve: (outcome: PtyResolveOutcome) => void;
      reject: (error: Error) => void;
      timeoutId: ReturnType<typeof setTimeout>;
    }
  >();

  // Workspace connection state (host -> connection info)
  let workspaceConnections = $state<Map<string, WorkspaceConnection>>(new Map());

  // Unsubscribe functions for cleanup
  let unsubscribes: (() => void)[] = [];

  // Derived state
  const hasActiveIframe = $derived(iframeStates.size > 0);

  /**
   * Initialize the store by subscribing to PTY I/O events from the backend.
   * Should be called once on component mount.
   */
  function initialize() {
    // Clean up any existing subscriptions
    cleanup();

    // Subscribe to pty:modeChanged events (terminal mode transitions)
    unsubscribes.push(
      on<PtyModeChangedPayload>('pty:modeChanged', (payload) => {
        const { sessionId, mode, reason } = payload;

        // Update mode tracking
        sessionModes.set(sessionId, { mode, reason });

        // Notify callbacks
        modeChangeCallbacks.forEach((cb) => cb(sessionId, mode, reason));
      })
    );

    // Subscribe to pty:richOutput events (stripped ANSI output for rich mode)
    unsubscribes.push(
      on<PtyRichOutputPayload>('pty:richOutput', (payload) => {
        const { sessionId, data } = payload;

        // Buffer the rich output, bounding it so a long-lived session can't grow without limit.
        const buffer = richOutputBuffers.get(sessionId) ?? [];
        buffer.push(data);
        if (buffer.length > MAX_RICH_OUTPUT_CHUNKS)
          buffer.splice(0, buffer.length - MAX_RICH_OUTPUT_CHUNKS);
        richOutputBuffers.set(sessionId, buffer);

        // Notify callbacks
        richOutputCallbacks.forEach((cb) => cb(sessionId, data));
      })
    );

    // Subscribe to command analysis results
    unsubscribes.push(
      on<PtyAnalyzeCommandResultPayload>('pty:analyzeCommand:result', (payload) => {
        const pending = pendingAnalyzes.get(payload.requestId);
        if (pending) {
          clearTimeout(pending.timeoutId);
          pendingAnalyzes.delete(payload.requestId);

          if (payload.error) {
            pending.reject(new Error(payload.error));
          } else {
            pending.resolve({
              requiresInteraction: payload.requiresInteraction,
              recommendPty: payload.recommendPty,
              reason: payload.reason,
              commandName: payload.commandName,
              missingParameters: payload.missingParameters,
              canBypassWithConfirm: payload.canBypassWithConfirm
            });
          }
        }
      })
    );

    // Subscribe to command type resolution results
    unsubscribes.push(
      on<PtyResolveCommandResultPayload>('pty:resolveCommand:result', (payload) => {
        const pending = pendingResolves.get(payload.requestId);
        if (pending) {
          clearTimeout(pending.timeoutId);
          pendingResolves.delete(payload.requestId);
          // The backend attaches `error` only when it could not determine the
          // command type. Report it as a failure so the caller can show it —
          // launching a PTY here renders an empty terminal with no explanation.
          if (payload.error) {
            console.error(
              `[pty] resolveCommand("${payload.command}") backend error: ${payload.error}`
            );
            pending.resolve({ recommendPty: false, failure: payload.error });
          } else {
            pending.resolve({ recommendPty: payload.recommendPty });
          }
        }
      })
    );

    // Subscribe to iframe request/release events
    unsubscribes.push(
      on<IframeRequestPayload>('pty:iframe:request', (payload) => {
        iframeStates.set(payload.sessionId, payload);
      })
    );

    unsubscribes.push(
      on<IframeReleasePayload>('pty:iframe:release', (payload) => {
        iframeStates.delete(payload.sessionId);
      })
    );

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
        if (changed) workspaceConnections = new Map(workspaceConnections);
      })
    );

    // Fail-fast pending command-type resolutions when the backend link drops. Otherwise each
    // await hangs the full 10s timeout during a blip before failing, freezing command entry.
    // Resolving now reports the same failure outcome as the timeout, but without the stall.
    unsubscribes.push(
      onConnectionChange((change) => {
        if (change.status !== 'disconnected') return;
        const reason = 'The backend connection was lost before the command type was resolved.';
        pendingResolves.forEach((pending) => {
          clearTimeout(pending.timeoutId);
          console.error(`[pty] resolveCommand: ${reason}`);
          pending.resolve({ recommendPty: false, failure: reason }); // same contract as the timeout path
        });
        pendingResolves.clear();
        pendingAnalyzes.forEach((pending) => {
          clearTimeout(pending.timeoutId);
          pending.reject(new Error('Backend connection lost'));
        });
        pendingAnalyzes.clear();
      })
    );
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

    // Clear mode, buffer, iframe, and workspace state
    sessionModes.clear();
    richOutputBuffers.clear();
    iframeStates.clear();
    workspaceConnections.clear();

    // Clear pending analyzes
    pendingAnalyzes.forEach((pending) => {
      clearTimeout(pending.timeoutId);
      pending.reject(new Error('Store cleanup'));
    });
    pendingAnalyzes.clear();

    // Clear pending resolves
    pendingResolves.forEach((pending) => {
      clearTimeout(pending.timeoutId);
      pending.reject(new Error('Store cleanup'));
    });
    pendingResolves.clear();
  }

  /**
   * Get the current mode for a session.
   */
  function getSessionMode(sessionId: string): TerminalMode {
    return sessionModes.get(sessionId)?.mode ?? 'rich';
  }

  /**
   * Get the rich output buffer for a session.
   */
  function getRichOutputBuffer(sessionId: string): string[] {
    return richOutputBuffers.get(sessionId) ?? [];
  }

  /**
   * Clear the rich output buffer for a session.
   */
  function clearRichOutputBuffer(sessionId: string): void {
    richOutputBuffers.set(sessionId, []);
  }

  /**
   * Subscribe to mode changes for a session.
   * Returns an unsubscribe function.
   */
  function onModeChange(
    callback: (sessionId: string, mode: TerminalMode, reason: TerminalModeReason) => void
  ): () => void {
    modeChangeCallbacks.push(callback);
    return () => {
      const index = modeChangeCallbacks.indexOf(callback);
      if (index !== -1) {
        modeChangeCallbacks.splice(index, 1);
      }
    };
  }

  /**
   * Subscribe to rich output for a session.
   * Returns an unsubscribe function.
   */
  function onRichOutput(callback: (sessionId: string, data: string) => void): () => void {
    richOutputCallbacks.push(callback);
    return () => {
      const index = richOutputCallbacks.indexOf(callback);
      if (index !== -1) {
        richOutputCallbacks.splice(index, 1);
      }
    };
  }

  /**
   * Analyze a command to determine if it needs PTY mode.
   * Returns a promise with the analysis result.
   */
  function analyzeCommand(command: string): Promise<CommandAnalysis> {
    return new Promise((resolve, reject) => {
      const requestId = crypto.randomUUID();

      const timeoutId = setTimeout(() => {
        pendingAnalyzes.delete(requestId);
        reject(new Error('Command analysis timed out'));
      }, 5000);

      pendingAnalyzes.set(requestId, { resolve, reject, timeoutId });

      send('pty:analyzeCommand', { command, requestId });
    });
  }

  /**
   * Get the iframe state for a session.
   */
  function getIframeState(sessionId: string): IframeRequestPayload | undefined {
    return iframeStates.get(sessionId);
  }

  /**
   * Get the first active iframe state (for overlay rendering).
   */
  function getFirstActiveIframe(): IframeRequestPayload | undefined {
    const entries = iframeStates.entries();
    const first = entries.next();
    return first.done ? undefined : first.value[1];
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
  function resolveCommand(command: string, sessionId?: string): Promise<PtyResolveOutcome> {
    return new Promise((resolve) => {
      const requestId = crypto.randomUUID();

      const timeoutMs = sessionId ? 10_000 : 3_000;
      const fail = (reason: string): PtyResolveOutcome => {
        console.error(`[pty] resolveCommand("${command}"): ${reason}`);
        return { recommendPty: false, failure: reason };
      };

      const timeoutId = setTimeout(() => {
        pendingResolves.delete(requestId);
        resolve(
          fail(
            `Timed out after ${timeoutMs}ms (sessionId=${sessionId ?? 'local'}). ` +
              `The session bridge may be slow, disconnected, or unavailable.`
          )
        );
      }, timeoutMs);

      pendingResolves.set(requestId, {
        resolve,
        reject: () => resolve(fail('The session bridge rejected the request.')),
        timeoutId
      });

      send('pty:resolveCommand', { command, requestId, sessionId });
    });
  }

  /**
   * Connect to a workspace host. Sets status to 'connecting' and sends
   * the workspace:connect message. The backend responds with workspace:sessions
   * or workspace:error.
   */
  function connectWorkspace(host: string): void {
    workspaceConnections.set(host, { status: 'connecting', sessions: [] });
    workspaceConnections = new Map(workspaceConnections);
    send('workspace:connect', { host });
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
    // Derived state
    get hasActiveIframe() {
      return hasActiveIframe;
    },

    // Methods - lifecycle
    initialize,
    cleanup,

    // Methods - mode management
    getSessionMode,
    getRichOutputBuffer,
    clearRichOutputBuffer,
    onModeChange,
    onRichOutput,

    // Methods - command analysis
    analyzeCommand,
    resolveCommand,

    // Methods - iframe management
    getIframeState,
    getFirstActiveIframe,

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
