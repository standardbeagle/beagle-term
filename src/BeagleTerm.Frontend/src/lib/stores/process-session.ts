/**
 * Opening a PowerShell process's session — `createSession` (local) or `workspace:openTab`
 * (remote) — and what the answer does to the tab.
 *
 * Split out of `desktop.svelte.ts` (`.claude/rules/god-objects.md`) when the open became a
 * correlated request. It used to be a bare `send`, answered by a `session:created` /
 * `session:error` / `workspace:error` broadcast matched on `processId` alone — and a process id is
 * shared by every window on one instance, because the windows render the same layout. A second
 * window's restore sent `createSession` for the first window's processes, and the FIRST window
 * adopted the reply: it took the new session id and `closeSession`d the one it was using. A
 * second window's failed connect marked the first window's tab failed the same way.
 *
 * Now the open goes through `rpc.ts`: this window acts on the answers to the requests it made,
 * matched on their correlation id, and on nothing else. The bus handlers below remain only for a
 * reply that carries no correlation id at all — a backend that predates the echo — and they never
 * touch a reply that carries one, which is either this window's (already handled by its request)
 * or another window's (not ours to apply).
 */
import { flushSync } from 'svelte';
import { send, on } from '$lib/stores/messages';
import { correlationOf, tryRequest } from '$lib/stores/rpc';
import { remoteConnectionKey, processConnectionKey } from '$lib/stores/connection.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { terminalPlaces } from '$lib/stores/terminal-places.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import { connectionKindFromUri } from '$lib/utils/connection';
import { cliOf, consoleStore, type OtherMachine } from './console.svelte';
import type { DesktopContext } from './desktop-shared';

/**
 * Silence budget for one open. A slow connect is never mistaken for a dead one: the GUI ticks
 * `rpc:progress` for every correlated request while its handler runs (a cold SSH deploy included).
 */
export const OPEN_SESSION_SILENCE_MS = 30_000;

/** What a process's session is opened with. */
export interface OpenSessionRequest {
  sessionManagerId: string;
  /** The remote host URI (`workspace:openTab`), or null for a local session (`createSession`). */
  host: string | null;
  /** The local session's name. */
  name?: string;
}

export interface SessionCreatedPayload {
  sessionId: string;
  name?: string;
  host?: string;
  desktopId?: string;
  type?: string;
  cwd?: string;
  processId?: string;
  /**
   * An attach reply only (`connection:attach` for a PowerShell session): the key the daemon has
   * the adopted session manager published under — its canonical identity, the one a connect must
   * present to reach that manager rather than build a new one.
   */
  sessionKey?: string;
  /** An attach reply only: the adopted manager's id (for a remote session, also its sessionId). */
  sessionManagerId?: string;
}

export interface ProcessSessionDeps {
  ctx: DesktopContext;
  /** Reconnects one process under its own key (restore's rebind). */
  rebindProcess(processId: string, byUser?: boolean): Promise<string | null>;
}

type ConnectFailureKind = 'workspace' | 'session';

export function createProcessSessions(deps: ProcessSessionDeps) {
  const { ctx } = deps;

  /**
   * Processes THIS page added (`addProcess`), as opposed to ones the restore pipeline rendered
   * from the layout. A failed connect may remove only these — see `failPendingConnect`.
   */
  const createdThisPage = new Set<string>();
  /** Process id → the session id its failed connect was reported under, until it connects. */
  const failedConnects = new Map<string, string>();

  function locate(processId: string): { desktopId: string; proc: DesktopProcess } | undefined {
    for (const desktop of ctx.getDesktops()) {
      const proc = desktop.processes.find((p) => p.id === processId);
      if (proc) return { desktopId: desktop.id, proc };
    }
    return undefined;
  }

  /**
   * A tab's connect failed. What happens to the tab depends on what it is, and only one case may
   * delete it: a stub this page just created, that never got a session and holds no transcript,
   * is a request that did not happen — removing it is tidying up. Anything else is a restored or
   * previously connected tab, and its failed reconnect is "could not verify", not "gone": the
   * tab, its transcript and its layout record stay, it is marked failed, and the loss is reported
   * with a retry — the same treatment restore gives a connect it could not complete
   * (desktop-restore.ts `connectProcess`). Deleting it here is how a transport error used to take
   * a tab and its history with it.
   *
   * Returns which it was. A KEPT tab is reported here, through the interruption (which carries
   * the retry and the pane marker, and raises its own toast), so the caller must not raise a
   * second toast for the same event; a removed stub leaves nothing behind, and the caller's
   * toast is the only thing that says why the tab went.
   */
  function failPendingConnect(desktopId: string, processId: string, error: string): 'kept' | 'removed' | null {
    const proc = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc) return null;

    const isFreshStub = createdThisPage.has(processId)
      && !proc.sessionId
      && (ctx.getProcessState(processId)?.executions.length ?? 0) === 0;
    if (isFreshStub) {
      ctx.removeProcess(desktopId, processId);
      return 'removed';
    }

    // The id the casualty is reported under: the session the pane holds, or the process itself
    // when it never got one back (never blank — a blank id matches every other blank id).
    const reportedAs = proc.sessionId ?? processId;
    // Set now, not on surface: a quiet retry that binds is what clears it (`clearFailedConnect`).
    failedConnects.set(processId, reportedAs);
    const retry = (byUser?: boolean) => deps.rebindProcess(processId, byUser);
    // The tab's failed mark and the restore banner appear with the marker, after quiet recovery
    // has had its turn — until then the tab keeps saying it is connecting, which it is.
    const showFailure = () => {
      if (failedConnects.get(processId) !== reportedAs) return;
      // On the desktop it is on now: the tab may have been moved since the connect failed.
      const now = locate(processId)?.desktopId;
      if (!now) return;
      ctx.updateProcess(now, processId, (p) => ({ ...p, connectionStatus: `Connection failed: ${error}` }));
      restoreStatus.reportConnectFailure({ processId, desktopId: now, message: error, retry: (byUser) => { void retry(byUser); } });
    };
    interruptions.report({
      sessionManagerId: proc.sessionManagerId ?? '',
      // A failed connect has no session manager to name its host: the record's source does.
      connectionKey: processConnectionKey(proc),
      sessionIds: [reportedAs],
      reason: 'unverified',
      what: 'session',
      detail: error,
      ownerProcessId: processId,
      // No `retire`: nothing here proves the session is gone, so dismissing hides the marker
      // and leaves the record (same rule as pty-unverified.ts).
      retry,
      recoverQuietly: true,
      onSurface: showFailure
    });
    return 'kept';
  }

  /** The session came up after all: drop the failed-connect marks {@link failPendingConnect} set. */
  function clearFailedConnect(processId: string) {
    const reportedAs = failedConnects.get(processId);
    if (reportedAs === undefined) return;
    failedConnects.delete(processId);
    interruptions.clearSession(reportedAs);
    restoreStatus.clearConnectFailure(processId);
  }

  /**
   * Binds the session the backend created for `processId` — the answer to this window's own
   * request, never a broadcast.
   *
   * A reconnect rebind resends the open for a process that already has a session from before. A
   * daemon restart mints a new session id (remote: sessionId === sessionManagerId), so a reply
   * naming a different session is this process's own rebind, not a stale race — the new id is
   * adopted, and the superseded LOCAL GUI-side registration is closed (a remote id going stale means
   * its daemon already restarted, so there is nothing live left to close there).
   */
  function bindCreatedSession(processId: string, sessionId: string) {
    const found = locate(processId);
    // The process went while the open was out (killed). Nothing to bind.
    if (!found) return;
    const { desktopId, proc } = found;
    // The session is up, so a failed connect reported for this tab is over — before the
    // duplicate check, because a retried reattach comes back under the same id.
    clearFailedConnect(processId);
    const previousSessionId = proc.sessionId;
    if (previousSessionId === sessionId && proc.connectionStatus === undefined) return;
    // Sets sessionId (gates input readiness): mutate, then flush (flush-sync rule).
    // The open's own progress (`workspace:progress`) set a status after the connect cleared it: it ends here.
    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, sessionId, connectionStatus: undefined }));
    flushSync();
    if (previousSessionId === sessionId) return;
    // A local process carries no `source` at all (createPowerShellProcess), so "local" is the
    // absence of a remote source, not `source.kind === 'local'`.
    if (previousSessionId && (!proc.source || proc.source.kind === 'local')) {
      send('closeSession', { sessionId: previousSessionId });
    }
    // The repository the manager's connect reply named (B1), under the id the rest of the page
    // reads per-session info by. Seeded only when the connect carried one: without it the
    // repository stays unknown rather than borrowed from elsewhere.
    const manager = proc.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
    // Where the shell is (the daemon's place for its runspace location), under the tab's own id: its rail row reads it.
    terminalPlaces.noteShell(processId, manager?.place);
    if (manager?.repo && manager.cwd) {
      environmentStore.setCwd(sessionId, manager.cwd, { repo: manager.repo, repoSeq: manager.repoSeq });
      flushSync();
    }
    send('getEnvironment', { sessionId });
    send('getHistory', { sessionId });
  }

  /**
   * One failed open, reported once: the tab is kept (and reported through its interruption, which
   * raises its own toast) or removed (and this toast says why), or — when the failure names no tab
   * — the toast alone.
   */
  function reportConnectFailure(
    kind: ConnectFailureKind,
    target: { desktopId: string; processId: string } | undefined,
    host: string | undefined,
    error: string
  ) {
    const outcome = target ? failPendingConnect(target.desktopId, target.processId, error) : null;
    // Paint the removal or the failed mark now (flush-sync rule).
    flushSync();
    console.error(`[${kind}:error] ${host ? `${host}: ` : ''}${error}`);
    // One event, one toast. A kept tab was just reported as an interruption — that carries the
    // retry and the pane marker — and a second toast beside it said the same thing twice.
    if (outcome === 'kept') return;
    // A toast, never alert(): this can run inside a WS handler, and a modal alert stalls the bus's
    // synchronous handler fan-out — every later frame, PTY echo included — until it is dismissed.
    // Decide: the user has to choose whether to retry the connection.
    if (kind === 'workspace') {
      notificationStore.showToast(
        'Workspace connection failed', `${host ?? ''}: ${error}`, 'error',
        { demand: 'Decide', groupKey: 'workspace:error' });
    } else {
      notificationStore.showToast(
        'Session failed to start', error, 'error',
        { demand: 'Decide', groupKey: 'session:error' });
    }
  }

  /**
   * Opens `processId`'s session and applies the answer to THIS window's request only.
   *
   * Silence is a failure only for a process that has no session to fall back on: a rebind of a
   * tab that already has one keeps working (or fails loudly on its next command). A dropped link
   * is no verdict at all — the reconnect re-runs every process's connect.
   */
  function openSession(processId: string, request: OpenSessionRequest): void {
    const kind: ConnectFailureKind = request.host ? 'workspace' : 'session';
    const method = request.host ? 'workspace:openTab' : 'createSession';
    // sessionManagerId travels on the local branch too: it is what registers the session's
    // context under the id the rest of the app names it by; without it a local session resolves
    // to nothing, and anything asking where that session is (a SessionScope — /acp, git, a PTY's
    // start directory) fails or lands somewhere else.
    const payload = request.host
      ? { host: request.host, processId, sessionManagerId: request.sessionManagerId }
      : { name: request.name || 'PowerShell', processId, sessionManagerId: request.sessionManagerId };

    void tryRequest<SessionCreatedPayload>(method, payload, {
      resultTypes: ['session:created'],
      errorTypes: [request.host ? 'workspace:error' : 'session:error'],
      timeoutMs: OPEN_SESSION_SILENCE_MS
    }).then((outcome) => {
      const now = locate(processId)?.proc;
      if (now?.sessionManagerId && now.sessionManagerId !== request.sessionManagerId) {
        // The tab was connected again while this open was out, and that connect sent its own. This answer is about a
        // session manager the tab has left: binding it would put the tab's keystrokes there, and close the newer session.
        const late = outcome.ok ? outcome.value?.sessionId : undefined;
        if (late && late !== now.sessionId && !request.host) send('closeSession', { sessionId: late });
        return;
      }
      if (outcome.ok) {
        if (outcome.value?.sessionId) bindCreatedSession(processId, outcome.value.sessionId);
        return;
      }
      const code = outcome.error.code;
      if (code === 'disconnected' || code === 'aborted') return;
      const found = locate(processId);
      if (!found) return;
      if (code === 'timeout' && found.proc.sessionId) return;
      const error = code === 'timeout'
        ? 'The backend stopped answering while the session was being opened.'
        : outcome.error.message;
      reportConnectFailure(kind, { desktopId: found.desktopId, processId }, request.host ?? undefined, error);
    });
  }

  /**
   * The source of a session attached from another connection (`connection:attach` →
   * `session:created { desktopId, host }`).
   *
   * `host` there is the backend's CONNECTION KEY (`user@host:22`, a distro name), not a URI, so it
   * cannot be persisted as one or parsed for a scheme: stored as `source.uri` it named no host a
   * restore could reconnect to. The source is the session manager the backend reports under that
   * key — its own kind and URI. A key no connected manager answers to (nothing to reconnect with)
   * leaves the process without a source; a URI from an older backend is still read as one.
   */
  function attachedSource(host: string, cwd?: string): Pick<DesktopProcess, 'source'> {
    for (const [id, sm] of sessionManagerStore.sessionManagers) {
      if (sm.connectionKind === 'local' || !sm.connectionUri) continue;
      if (remoteConnectionKey(id) !== host) continue;
      return { source: { kind: sm.connectionKind, uri: sm.connectionUri, cwd } };
    }
    if (!host.includes('://')) return {};
    return { source: { kind: connectionKindFromUri(host), uri: host, cwd } };
  }

  /**
   * A PowerShell session attached from another connection becomes the console of the desktop the
   * attach named, or, where that desktop has its console, the console's shell on the session's machine.
   * A console that has a shell there already refuses it: neither shell may be ended to make room. Called by the window that asked (AttachSessionDialog, with its own request's
   * reply), never from the broadcast — every window would otherwise open the same tab.
   *
   * The tab is a NEW process on this desktop bound to the EXISTING session manager: it carries
   * the key the daemon published that manager under (`sessionKey`, from `sm.attach`), and every
   * connect for it — the one below, a reconnect, the next reload's restore — presents that key, so
   * the daemon reattaches the shell the user picked. It used to connect under the new process id,
   * and the daemon, which indexes managers by key, built a fresh runspace: a usable prompt with
   * none of the variables, functions or cwd the user attached for. A reply without the key (a
   * backend that predates `sm.attach`) opens nothing, for the same reason.
   */
  async function adoptAttachedSession(payload: SessionCreatedPayload): Promise<{ processId: string } | { refused: string }> {
    const unnamed = { refused: 'The host did not identify the session to attach.' };
    if (!payload.desktopId || !payload.host || !payload.sessionId || !payload.sessionKey) return unnamed;
    const targetDesktopId = payload.desktopId;
    const desktop = ctx.getDesktops().find((d) => d.id === targetDesktopId);
    if (!desktop) return unnamed;
    const source = attachedSource(payload.host, payload.cwd);
    // No connected manager answers to the host's key: nothing to connect the tab with.
    if (!source.source) return unnamed;
    const cli = cliOf(desktop);
    if (cli) {
      const { kind, uri } = source.source;
      const machine: OtherMachine = {
        kind: kind as OtherMachine['kind'], uri: uri ?? '', label: payload.name || 'Attached session', detail: '', sessionKey: payload.sessionKey
      };
      if (consoleStore.holdsMachine(cli, machine)) {
        return { refused: 'This desktop\'s console already has a shell on that machine. Attach the session on a new desktop.' };
      }
      const added = await consoleStore.addMachine(cli, machine);
      return 'message' in added ? { refused: added.message } : { processId: cli.id };
    }
    const processId = crypto.randomUUID();
    const process: DesktopProcess = {
      id: processId, type: 'powershell',
      name: payload.name || 'Attached Session',
      command: payload.name || 'Attached Session',
      state: 'running',
      sessionKey: payload.sessionKey,
      ...source,
      startedAt: new Date().toISOString()
    };
    // Persisted with its sessionKey (backendProcessPayload), which is what the restore reconnects by.
    ctx.addProcess(targetDesktopId, process);
    flushSync();
    // Connected exactly as a restored tab is (desktop-restore.ts connectProcess): the session
    // manager under the adopted key, then the session open, the transcript and the environment.
    void deps.rebindProcess(processId);
    return { processId };
  }

  /** The pending tabs a host's uncorrelated failure could belong to. */
  function pendingCandidates(matches: (sm: ReturnType<typeof sessionManagerStore.getSessionManager>) => boolean) {
    const candidates: { desktopId: string; processId: string }[] = [];
    for (const desktop of ctx.getDesktops()) {
      for (const p of desktop.processes) {
        if (p.type !== 'powershell' || p.state !== 'running' || p.sessionId) continue;
        const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
        if (matches(sm)) candidates.push({ desktopId: desktop.id, processId: p.id });
      }
    }
    return candidates;
  }

  /**
   * The bus side: replies that carry NO correlation id. A correlated reply is never applied here —
   * it answers a request, and the window that made the request applies it (see the module note).
   */
  function subscribe(): (() => void)[] {
    return [
      on<{ host: string; error: string; processId?: string }>('workspace:error', (payload) => {
        if (correlationOf(payload) !== null) return;
        let target: { desktopId: string; processId: string } | undefined;
        if (payload.processId) {
          // Never a bare removeProcess: this id is also what a restore or a reconnect rebind
          // sends with `workspace:openTab`, for a tab that has a transcript to lose.
          const found = locate(payload.processId);
          if (found) target = { desktopId: found.desktopId, processId: payload.processId };
        } else {
          // No processId: identify the failed tab by its HOST, and only act when exactly one
          // candidate matches. Deleting the user's tab is not something to do on a guess; with
          // several tabs connecting at once the guess is wrong as often as it is right, so an
          // ambiguous error is reported and nothing is removed.
          const candidates = pendingCandidates((sm) =>
            !!sm && sm.connectionKind !== 'local' && sm.connectionUri === payload.host);
          if (candidates.length === 1) target = candidates[0];
          else if (candidates.length > 1) {
            console.warn(
              `[workspace:error] ${payload.host}: ${candidates.length} tabs are connecting to ` +
              `this host and the error names none of them — leaving them in place`);
          }
        }
        reportConnectFailure('workspace', target, payload.host, payload.error);
      }),

      // No `session:created` subscription. Every backend sender answers with the request's ids
      // (ReplyAs), and every open this page sends is a correlated request (`openSession`,
      // AttachSessionDialog) that takes its own answer. An uncorrelated one is therefore some
      // other client's — another window restoring the same layout shares this page's process
      // ids — and binding it, by process id or by "the one pending tab on that host", gave this
      // window that client's session: every command typed in the tab then ran in a runspace the
      // user never opened here.

      on<{ error: string; processId?: string }>('session:error', (payload) => {
        if (correlationOf(payload) !== null) return;
        let target: { desktopId: string; processId: string } | undefined;
        if (payload.processId) {
          // Same rule as workspace:error: only a fresh stub is removed; a restored or
          // reconnecting local tab keeps its transcript and gets a retry.
          const found = locate(payload.processId);
          if (found) target = { desktopId: found.desktopId, processId: payload.processId };
        } else {
          // No processId: a LOCAL pending tab, and only when exactly one matches.
          const candidates = pendingCandidates((sm) => !sm || sm.connectionKind === 'local');
          if (candidates.length === 1) target = candidates[0];
          else if (candidates.length > 1) {
            console.warn(
              `[session:error] ${candidates.length} local tabs are connecting and the error ` +
              `names none of them — leaving them in place`);
          }
        }
        reportConnectFailure('session', target, undefined, payload.error);
      })
    ];
  }

  return {
    openSession,
    adoptAttachedSession,
    failPendingConnect,
    subscribe,
    /** A process this page created (addProcess) — the only kind a failed connect may remove. */
    noteCreatedThisPage(processId: string) { createdThisPage.add(processId); },
    /** The process is gone: nothing about its connect is remembered. */
    forgetProcess(processId: string) {
      createdThisPage.delete(processId);
      failedConnects.delete(processId);
    },
    reset() {
      createdThisPage.clear();
      failedConnects.clear();
    }
  };
}
