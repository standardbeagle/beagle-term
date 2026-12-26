import { flushSync } from 'svelte';
import { userOpened } from './user-open';
import { request, tryRequest, RpcError } from '$lib/stores/rpc';
import { on, onConnectionChange } from '$lib/stores/messages';
import { onSessionManagerGone } from '$lib/stores/session-manager-gone';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { ConnectionKind, SessionManagerState, SessionManagerModel, RemoteIdleLimit } from '$lib/types/session-models';
import type { DesktopProcess } from '$lib/types/desktop';
import type { RepoIdentity } from '$lib/types';
import type { PlaceDelivery } from '$lib/types/session-models';
import { parseCommandFailure, type CommandFailure } from '$lib/types/session-models';
import { learnConnectionKey, managerConnectionKey } from '$lib/utils/connection';
import type { EndingProcess } from '$lib/stores/desktop-shared';
import { recordDiagnostic } from '$lib/utils/client-diagnostics';
import { hostIdentity } from '$lib/stores/host-identity.svelte';

/** A state that says how a session's connection is; a retired one has none. */
type LinkState = Exclude<SessionManagerState, 'retired'>;

/**
 * Severity ranking for session manager states (higher = worse).
 */
const stateSeverity: Record<LinkState, number> = {
  connected: 0,
  reconnecting: 1,
  disconnected: 2,
  failed: 3
};

interface SmConnectedPayload {
  correlationId: string;
  sessionManagerId: string;
  cwd: string;
  env: Record<string, string>;
  shell: string;
  connectionKey?: string;
  hostLabel?: string;
  /** The computer the connection reaches, as the backend named it (`TransportConfig.ComputerNameFor`). */
  computerName?: string;
  warning?: string;
  /** The daemon process serving this session manager; changes on every daemon restart. */
  daemonInstanceId?: string;
  /** Whether the host's daemon got the user's shell environment (rc-file PATH). */
  shellEnvironment?: { status: 'ready' | 'pending' | 'failed' | 'not-applicable'; shell?: string; failure?: string | null };
  /** Which .psbashrc the session sourced, and why a configured default was withheld. */
  psBashRc?: { source: 'host' | 'default' | 'none'; skippedDefault?: string | null };
  /** The repository `cwd` is in (B1); absent from an older daemon. */
  repo?: RepoIdentity;
  /** The session's command sequence `repo` rides on. */
  repoSeq?: number;
  /** Where `cwd` is as a project · branch, else a folder (the daemon's rule); absent from an older daemon. */
  place?: PlaceDelivery;
  /** A `psremote://` session: what the daemon says about the far side. */
  psRemote?: { lost?: string | null; idleLimit?: RemoteIdleLimit | null };
}

interface SmStateChangedPayload {
  sessionManagerId: string;
  state: SessionManagerState;
  attempt?: number;
}

interface SmCompletePayload {
  // Backend sends sessionId (= sessionManagerId) via DESIGN-1a CorrelationTuple injection.
  sessionId: string;
  executionId: string;
  exitCode: number;
  cwd?: string;
  repo?: RepoIdentity;
  repoSeq?: number;
  /** `{ kind, exitCode, command?, cwd? }` when the command failed (the daemon's CommandFailureVerdict); null otherwise. */
  commandFailure?: unknown;
}

/** Hosts already told about each setup gap in this page, so a desktop per connect is not a toast per connect. */
const toldSetupGaps = new Set<string>();

/** Test seam: forget which hosts were told. */
export function resetSessionSetupReportsForTest() {
  toldSetupGaps.clear();
}

/**
 * Says what a new session did NOT get from the host's shell setup, once per host per page (a
 * shell-environment failure again once the host has since reported successfully).
 * Both are silent otherwise, and both change what a terminal can run: without the shell
 * environment the daemon's children have the bare non-interactive PATH (tools installed from
 * ~/.bashrc are "not found"); a withheld default .psbashrc means its aliases are absent there.
 */
export function reportSessionSetup(
  payload: Pick<SmConnectedPayload, 'shellEnvironment' | 'psBashRc'> & { sessionManagerId?: string },
  hostKey: string
) {
  // Points the toast at the tab that connected, so it can be gone to (notification-target.ts).
  const origin = payload.sessionManagerId ? { sessionManagerId: payload.sessionManagerId } : undefined;
  const env = payload.shellEnvironment;
  if (env?.status === 'ready') toldSetupGaps.delete(`shell-env:${hostKey}`);
  if (env?.status === 'failed' && !toldSetupGaps.has(`shell-env:${hostKey}`)) {
    toldSetupGaps.add(`shell-env:${hostKey}`);
    notificationStore.showToast(
      'Shell profile not loaded',
      `${env.shell ?? 'The login shell'} did not report its environment (${env.failure ?? 'no answer'}), ` +
        'so programs started here use the host\'s default PATH. Tools added to PATH in ~/.bashrc may not be found. ' +
        'The host asks again on a later session.',
      'warning',
      { groupKey: `shell-env:${hostKey}`, origin }
    );
  }
  const skipped = payload.psBashRc?.skippedDefault;
  if (skipped && !toldSetupGaps.has(`psbashrc-skipped:${hostKey}`)) {
    toldSetupGaps.add(`psbashrc-skipped:${hostKey}`);
    notificationStore.showToast('Default .psbashrc not applied', skipped, 'info', {
      groupKey: `psbashrc-skipped:${hostKey}`,
      origin
    });
  }
}

/**
 * What a PowerShell remoting session came up WITHOUT, or won't keep. Both read as an ordinary "connected"
 * otherwise: a replaced session has lost the user's variables and running command, and a host that keeps
 * sessions for less time than asked ends them while the user is away. Lost is said every time; the limit once
 * per host in this page.
 */
export function reportRemoteSession(
  psRemote: SmConnectedPayload['psRemote'], hostKey: string, sessionManagerId?: string
) {
  const origin = sessionManagerId ? { sessionManagerId } : undefined;
  if (psRemote?.lost) reportRemoteLoss(psRemote.lost, hostKey, sessionManagerId);
  const limit = psRemote?.idleLimit;
  if (limit?.capped && !toldSetupGaps.has(`ps-idle:${hostKey}`)) {
    toldSetupGaps.add(`ps-idle:${hostKey}`);
    notificationStore.showToast('Remote session limit',
      `${limit.sentence} What its administrator can change is on this connection's page in Connections.`, 'info',
      { groupKey: `ps-idle:${hostKey}`, origin });
  }
}

function reportRemoteLoss(loss: string, hostKey: string, sessionManagerId?: string) {
  notificationStore.showToast('Remote session was replaced', loss.charAt(0).toUpperCase() + loss.slice(1) + '.', 'warning',
    { dedupeKey: `ps-lost:${sessionManagerId ?? hostKey}`, ...(sessionManagerId ? { origin: { sessionManagerId } } : {}) });
}

export interface CreateSessionManagerResult {
  sessionManagerId: string;
  warning?: string;
}

/**
 * Silence budget for a connect. Generous because connecting is legitimately slow — an SSH
 * connect alone allows 120s, and a cold local daemon spends seconds building its first
 * PowerShell host — but it is still a budget on *silence*: the backend heartbeats `rpc:progress`
 * for the whole dispatch and `sm:connecting` at every stage, and either restarts it. Before this,
 * the create Promise had no rejection path at all, so a lost reply left the caller awaiting a
 * session that would never arrive, with nothing on screen to say so.
 */
const CONNECT_SILENCE_MS = 45_000;

/**
 * Asks for a session nothing will ever reattach to — a one-off connect with no identity worth
 * persisting. Spelled out rather than expressed as a missing argument: "no key" used to mean
 * BOTH "give me a throwaway" and "join whatever is already on this host", and those differ by
 * whether another tab's cwd starts moving under you.
 */
export const EPHEMERAL_SESSION = Symbol('ephemeral-session');

function createSessionManagerStore() {
  let managers = $state<Map<string, SessionManagerModel>>(new Map());
  /** The executions started on each session, oldest first (bounded): which completion is the latest command's. */
  const startedOrder = new Map<string, string[]>();
  const STARTED_KEPT = 32;

  /**
   * Connect progress text, SCOPED — never one global string.
   *
   * It used to be one: every `sm:connecting` from every host overwrote it, and the only consumer
   * renders it as the status of whichever tab is in front. Two tabs connecting to different hosts
   * therefore each showed the other's stage message.
   *
   * Two maps because a connect has two identities at different times. Before the reply there is
   * no session manager id at all, only the request's correlation id; after it, the manager id is
   * what the rest of the app names the session by. An id-less message is answered only when
   * exactly ONE connect is in flight — with two, we cannot say which tab it belongs to, and
   * guessing is what produced the bug.
   */
  let connectingByManager = $state<Map<string, string>>(new Map());
  let connectingByCorrelation = $state<Map<string, string>>(new Map());
  let unsubscribes: (() => void)[] = [];

  /**
   * The working directory of a session. THE one place a cwd is read from.
   *
   * A session owns its cwd: the daemon's runspace is the only thing that executes `cd`, it
   * reports the result on `sm:connected` and after every command on `sm:complete`, and this
   * store holds that value. Anything that needs "where is this session" asks here.
   *
   * There used to be a second source — the legacy per-session environment context — and four
   * call sites that disagreed about which won. Two of them (the agent overlay and the desktop
   * sidebar) preferred the environment context for LOCAL sessions specifically, and that context
   * is a DIFFERENT runspace which never sees a `cd`. So on a local session the prompt showed one
   * directory while `/acp` started the agent in another, which is precisely the bug: an agent
   * confidently answering about the wrong project.
   *
   * A process's own start directory is a separate concept and stays separate — it is a snapshot
   * taken from this value at spawn and does not follow the session afterwards. So is an explicit
   * override (a widget panel's repo path, a derived side-session). This is only the session's.
   */
  function getCwd(sessionManagerId: string | null | undefined): string | undefined {
    if (!sessionManagerId) return undefined;
    return managers.get(sessionManagerId)?.cwd || undefined;
  }

  function getSessionManager(id: string): SessionManagerModel | undefined {
    return managers.get(id);
  }

  async function createSessionManager(
    kind: ConnectionKind,
    uri: string | null,
    requestedCwd: string | undefined,
    // Required, not optional: the compiler is a better place to catch "which runspace does this
    // land in?" than a user noticing their other tab's prompt moved. The runtime guard below
    // stays for callers TypeScript does not see.
    sessionKey: string | typeof EPHEMERAL_SESSION,
    /**
     * `profileId`: the saved connection this session is opened from. The backend then connects
     * through the PROFILE (its auth method, identity files, alias) and the URI is only display.
     * Without it the backend reparses the URI, which carries none of that — a key-file or
     * password-only profile connected as an agent connect.
     *
     * `byUser`: the user pressed something that opens this on the host, so a host they had disconnected is connected
     * again (user-open.ts). Left out for everything the window does by itself.
     */
    opts: { profileId?: string; byUser?: boolean } = {}
  ): Promise<CreateSessionManagerResult> {
    // The key decides which runspace this connect lands in, so it is REQUIRED — either a stable
    // id to own and return to, or EPHEMERAL_SESSION to say "a fresh one, deliberately".
    //
    // It used to be optional, and the two meanings of "absent" were the bug. The daemon
    // reattaches by connectionUri when no key arrives, so omitting one silently joined whatever
    // session already existed on that host: a second WSL tab inherited the first's runspace, and
    // a `cd` in one moved the other's prompt. Local callers passed a key and were fine; remote
    // callers omitted it and were not, and nothing in the signature said which they were doing.
    //
    // Inferring an identity from a missing argument is the failure mode this signature now
    // refuses. A caller that has an id passes it; a caller that genuinely wants a throwaway says
    // so, and gets isolation without reattach.
    if (sessionKey === undefined) {
      throw new Error(
        'createSessionManager requires a sessionKey: pass a stable id (a desktop process id) to ' +
        'own a runspace across reloads, or EPHEMERAL_SESSION for a deliberately throwaway one.');
    }
    const key = sessionKey === EPHEMERAL_SESSION ? crypto.randomUUID() : sessionKey;

    try {
      const payload = await request<SmConnectedPayload>(
        'sm:connect',
        {
          connectionKind: kind,
          connectionUri: uri,
          requestedCwd,
          sessionKey: key,
          ...(opts.profileId ? { profileId: opts.profileId } : {}),
          ...(opts.byUser ? userOpened() : {})
        },
        {
          resultTypes: ['sm:connected'],
          errorTypes: ['sm:error'],
          // Each stage the backend reports is also proof of life for the deadline.
          progressTypes: ['sm:connecting'],
          timeoutMs: CONNECT_SILENCE_MS
        }
      );

      // The connection kind and URI are known only here — the reply does not echo them — which is
      // why registration lives at the call site rather than in a broadcast subscription.
      learnConnectionKey(uri, payload.connectionKey);
      const model: SessionManagerModel = {
        id: payload.sessionManagerId,
        connectionKind: kind,
        connectionUri: uri,
        connectionKey: payload.connectionKey,
        hostLabel: payload.hostLabel,
        ...(payload.computerName ? { computerName: payload.computerName } : {}),
        connectedAt: Date.now(),
        cwd: payload.cwd,
        env: payload.env,
        shellPath: payload.shell,
        state: 'connected',
        daemonInstanceId: payload.daemonInstanceId,
        ...(opts.profileId ? { profileId: opts.profileId } : {}),
        ...(payload.repo ? { repo: payload.repo } : {}),
        ...(typeof payload.repoSeq === 'number' ? { repoSeq: payload.repoSeq } : {}),
        ...(payload.place ? { place: payload.place } : {}),
        ...(payload.psRemote?.idleLimit ? { remoteIdleLimit: payload.psRemote.idleLimit } : {})
      };

      clearConnecting(payload.correlationId, payload.sessionManagerId);
      hostIdentity.learn(payload.connectionKey, payload.computerName);
      hostIdentity.learnLabel(payload.connectionKey, payload.hostLabel);
      const next = new Map(managers);
      next.set(payload.sessionManagerId, model);
      managers = next;
      // The manager is connected whatever the page then fails to draw. A flush runs the window's
      // effects, and one that throws is rethrown here; letting it out turned a connected manager
      // into a failed connect, and the caller never opened the session it had just been given
      // (see connectProcess). Recorded — it reaches the GUI's debug log — not propagated.
      try {
        flushSync();
      } catch (err) {
        recordDiagnostic('error', '[session-manager] the connected manager failed to draw:', err);
      }

      // The shell is up, but not where the caller asked: say so rather than let the next relative
      // path land somewhere unexpected. Callers get the text too, for their own placement.
      if (payload.warning) {
        notificationStore.showToast('Working directory not restored', payload.warning, 'warning',
          { origin: { sessionManagerId: payload.sessionManagerId } });
      }
      reportSessionSetup(payload, model.connectionKey ?? uri ?? 'local');
      reportRemoteSession(payload.psRemote, model.connectionKey ?? uri ?? 'local', payload.sessionManagerId);

      return { sessionManagerId: payload.sessionManagerId, warning: payload.warning };
    } catch (error) {
      // `RpcError` carries the correlation id `request` minted for this call, so a failed connect
      // can name its own progress entry and clear only that one. Wiping the whole map here used
      // to blank the progress text for every OTHER in-flight connect the instant any one of them
      // failed — two tabs connecting to different hosts, one fails, the other's "Connecting..."
      // vanishes with nothing to replace it.
      flushSync(() => {
        clearConnecting(error instanceof RpcError ? error.correlationId : undefined);
      });
      throw error instanceof Error ? error : new Error(String(error));
    }
  }

  /** Asks for the session again: a Cancel still waiting to be confirmed no longer ends it (reconnect-after-cancel). */
  async function reconnect(sessionManagerId: string): Promise<{ ok: true } | { ok: false; message: string }> {
    clearCancelTimer(sessionManagerId);
    const r = await tryRequest<{ state?: string; error?: string | null }>('sm:reconnect', { sessionManagerId });
    if (!r.ok) return { ok: false, message: r.error.message };
    // The host refused the credentials before, and nothing is tried.
    if (r.value?.state === 'failed') return { ok: false, message: r.value.error ?? 'It could not be reconnected' };
    return { ok: true };
  }

  /**
   * The user's way out of a reconnect. The banner is driven only by `sm:state-changed`, and the
   * backend does not always publish one: a cancelled handler-level reconnect is swallowed as
   * "nothing to report", and a host or bridge that has stopped answering reports nothing at all.
   * So a Cancel the backend has not confirmed within {@link CANCEL_CONFIRM_MS} — or that fails
   * outright — ends the reconnect here, the way `connectionStore.cancelConnect` ends a badge.
   */
  function cancelReconnect(sessionManagerId: string): void {
    clearCancelTimer(sessionManagerId);
    const timer = setTimeout(() => {
      cancelTimers.delete(sessionManagerId);
      settleReconnecting(sessionManagerId);
    }, CANCEL_CONFIRM_MS);
    cancelTimers.set(sessionManagerId, timer);

    void tryRequest('sm:cancel-reconnect', { sessionManagerId }).then((outcome) => {
      // A reply proves only that the cancel was received; the state still comes from the
      // backend, or from the timer above. A cancel that failed to arrive has nothing to wait for.
      if (outcome.ok || cancelTimers.get(sessionManagerId) !== timer) return;
      clearCancelTimer(sessionManagerId);
      settleReconnecting(sessionManagerId);
    });
  }

  /** How long a Cancel waits for the backend to settle a reconnect before ending it locally. */
  const CANCEL_CONFIRM_MS = 10_000;
  const cancelTimers = new Map<string, ReturnType<typeof setTimeout>>();

  function clearCancelTimer(sessionManagerId: string): void {
    const timer = cancelTimers.get(sessionManagerId);
    if (timer === undefined) return;
    clearTimeout(timer);
    cancelTimers.delete(sessionManagerId);
  }

  /**
   * Ends a `reconnecting` manager locally (`sessionManagerId`, or every one when null) as
   * `disconnected` — which the banner renders as "Connection lost" with its Reconnect button.
   * Only ever moves reconnecting to ended: a state the backend has already settled is left
   * alone, and a later `sm:state-changed` still wins.
   */
  function settleReconnecting(sessionManagerId: string | null): void {
    let next: Map<string, SessionManagerModel> | null = null;
    for (const [id, model] of managers) {
      if (sessionManagerId !== null && id !== sessionManagerId) continue;
      if (model.state !== 'reconnecting') continue;
      next ??= new Map(managers);
      next.set(id, { ...model, state: 'disconnected' });
      clearConnecting(undefined, id);
    }
    if (!next) return;
    managers = next;
    flushSync();
  }

  /**
   * The user's end of `ending` (a process or tile) in a session manager. The page says only WHICH
   * process it is ending (desktop-shared `endingOf`); the GUI backend reads what that names from the
   * layout record (`DesktopStopNames`), and the daemon decides what it means for the manager
   * (SessionManagerStopRule): it keeps whatever else lives in it — terminals other desktops or
   * windows show, a shell nobody named — and then answers `retained: true`. With no `ending` nothing
   * is named. Resolves `retained` false only when the daemon confirmed the manager is gone; an error
   * or a lost reply is not proof, so it counts as retained. A closed tile's own terminal ends with it,
   * whichever session runs it; `terminalKept` says why it may still run: its host refused, did not
   * confirm it, or was never asked. `terminalUnasked`: the terminal's id, when nothing here knows this session
   * any more, so the caller asks the terminal's own host. `keepTerminal` is Detach: the session is let go and nothing more.
   */
  async function disconnect(
    sessionManagerId: string, ending?: EndingProcess, opts: { keepTerminal?: boolean } = {}
  ): Promise<{ retained: boolean; terminalKept?: string; terminalUnasked?: string }> {
    const outcome = await tryRequest<{ retained?: boolean; terminalKept?: string; terminalUnasked?: string }>('sm:disconnect',
      ending ? { sessionManagerId, ending, ...(opts.keepTerminal ? { keepTerminal: true } : {}) } : { sessionManagerId },
      { resultTypes: ['sm:disconnected'], errorTypes: ['sm:error'] });
    const endsTerminal = ending?.type === 'pty' && !opts.keepTerminal
      && !!(ending.daemonProcessId || ending.shownDaemonProcessIds?.length);
    const terminalKept = outcome.ok ? outcome.value?.terminalKept : endsTerminal ? outcome.error.message : undefined;
    return { retained: !outcome.ok || outcome.value?.retained === true, ...(terminalKept ? { terminalKept } : {}),
      ...(outcome.ok && outcome.value?.terminalUnasked ? { terminalUnasked: outcome.value.terminalUnasked } : {}) };
  }

  function initialize(): void {
    cleanup();

    // Progress text only. Routing a connect to its caller is `createSessionManager`'s job now;
    // an unrouted `sm:error` no longer needs a special case here because the RPC layer already
    // refuses to match a reply that carries no correlation id.
    unsubscribes.push(
      on<{ correlationId?: string; sessionManagerId?: string; stage: string; message: string; connectionKey?: string; connectionUri?: string; hostLabel?: string }>(
        'sm:connecting',
        (payload) => {
          // The backend's key for the URI being connected: a tile that has no session manager yet
          // is keyed by that URI, and only the backend can say what it resolves to.
          learnConnectionKey(payload.connectionUri, payload.connectionKey);
          // And its label: a host whose connect never succeeds is named by nothing else.
          hostIdentity.learnLabel(payload.connectionKey, payload.hostLabel);
          flushSync(() => {
            if (payload.sessionManagerId) {
              const next = new Map(connectingByManager);
              next.set(payload.sessionManagerId, payload.message);
              connectingByManager = next;
              return;
            }
            if (!payload.correlationId) return;
            const next = new Map(connectingByCorrelation);
            next.set(payload.correlationId, payload.message);
            connectingByCorrelation = next;
          });
        }
      )
    );

    // A connect that FAILED names its key too — the failed tile is the one that most needs to be
    // found by the connection state reported under it.
    unsubscribes.push(
      on<{ connectionKey?: string; connectionUri?: string; hostLabel?: string }>('sm:error', (payload) => {
        learnConnectionKey(payload?.connectionUri, payload?.connectionKey);
        hostIdentity.learnLabel(payload?.connectionKey, payload?.hostLabel);
      })
    );

    const applyState = (sessionManagerId: string, state: SessionManagerState) => {
      const existing = managers.get(sessionManagerId);
      // A late word about a retired manager's old connection does not bring it back.
      if (!existing || existing.state === 'retired') return;

      // The backend settled it: a pending Cancel has nothing left to end.
      if (state !== 'reconnecting') clearCancelTimer(sessionManagerId);

      flushSync(() => {
        if (state !== 'reconnecting') clearConnecting(undefined, sessionManagerId);
        const next = new Map(managers);
        next.set(sessionManagerId, { ...existing, state });
        managers = next;
      });
    };

    // One session's own link to its host (the daemon's sm.connectionState; only those name a session): its state, and
    // that it came back with a NEW session behind it.
    unsubscribes.push(
      on<{ connectionKey?: string; sessionId?: string; state?: string; loss?: string | null }>('connection:stateChanged', (payload) => {
        if (payload?.loss) reportRemoteLoss(payload.loss, payload.connectionKey ?? '', payload.sessionId);
        const state = payload?.state;
        if (payload?.sessionId && (state === 'connected' || state === 'reconnecting' || state === 'failed')) {
          applyState(payload.sessionId, state);
        }
      })
    );

    unsubscribes.push(
      on<SmStateChangedPayload>('sm:state-changed', (payload) => applyState(payload.sessionManagerId, payload.state))
    );

    // Nothing reports on a reconnect to this page once the link to the backend is down, so a
    // "Reconnecting..." banner would spin until a state change that may never come.
    unsubscribes.push(
      onConnectionChange((change) => {
        if (change.status !== 'disconnected') return;
        for (const id of [...cancelTimers.keys()]) clearCancelTimer(id);
        settleReconnecting(null);
      })
    );

    // Its daemon was replaced: the id reaches nothing, whatever the new daemon runs. Kept by id, for the tabs that
    // still name their host from it, but no longer connected nor a session on its host (`managersOn`).
    unsubscribes.push(
      on<{ sessionManagerId?: string }>('sm:retired', (payload) => {
        if (payload?.sessionManagerId) applyState(payload.sessionManagerId, 'retired');
      })
    );

    // A disconnected manager is closed on its host: its id will never be valid again. Keeping
    // the model listed (as `connected`, no less) is what let other stores go on treating it as
    // live — the port-forward watch re-armed itself for a session that no longer existed.
    unsubscribes.push(
      onSessionManagerGone((id) => {
        if (!managers.has(id)) return;

        const next = new Map(managers);
        next.delete(id);
        managers = next;
        startedOrder.delete(id);
        clearConnecting(undefined, id);
        clearCancelTimer(id);
        flushSync();
      })
    );

    unsubscribes.push(
      on<SmCompletePayload>('sm:complete', (payload) => {
        const existing = managers.get(payload.sessionId);
        if (!existing) return;
        // The bar's failed state first: it does not depend on the cwd or its sequence below.
        noteCompletion(payload.sessionId, payload.executionId, payload.commandFailure);
        if (payload.cwd === undefined) return;
        const current = managers.get(payload.sessionId)!;
        // Overtaken (B1): a later completion or connect reply already said where the session is.
        const seq = typeof payload.repoSeq === 'number' ? payload.repoSeq : undefined;
        if (seq !== undefined && current.repoSeq !== undefined && seq < current.repoSeq) return;

        // The identity describes THIS cwd, so it is replaced along with it — and dropped when
        // the message carries none, rather than left describing the directory before.
        const { repo: _repo, repoSeq: _seq, ...rest } = current;
        const keptSeq = seq ?? current.repoSeq;
        const next = new Map(managers);
        next.set(payload.sessionId, {
          ...rest,
          cwd: payload.cwd,
          ...(payload.repo ? { repo: payload.repo } : {}),
          ...(keptSeq !== undefined ? { repoSeq: keptSeq } : {})
        });
        managers = next;
        flushSync();
      })
    );

    // A command starting on a session ends the previous command's failed state: the state belongs to the most recent
    // command run from the bar. A command routed to a terminal (`claude`) is a start too; it has no daemon execution.
    unsubscribes.push(
      on<{ sessionId?: string; executionId?: string }>('sm:exec:started', (payload) => {
        if (payload.sessionId && payload.executionId) noteStarted(payload.sessionId, payload.executionId);
      }),
      on<{ sessionId?: string }>('sm:exec:routed', (payload) => {
        if (payload.sessionId) noteStarted(payload.sessionId, null);
      })
    );

  }

  function setLastFailure(sessionManagerId: string, failure: CommandFailure | undefined) {
    const existing = managers.get(sessionManagerId);
    if (!existing || existing.lastFailure === failure) return;
    // The same command reported again is not a new error: one the user cleared stays cleared.
    if (failure && existing.lastFailure?.executionId === failure.executionId && existing.lastFailureCleared) return;
    const { lastFailure: _old, lastFailureCleared: _cleared, ...rest } = existing;
    const next = new Map(managers);
    next.set(sessionManagerId, failure ? { ...rest, lastFailure: failure } : rest);
    managers = next;
    flushSync();
  }

  /** The user cleared the bar's error. False when there is none showing. */
  function clearFailureMessage(sessionManagerId: string): boolean {
    const existing = managers.get(sessionManagerId);
    if (!existing?.lastFailure || existing.lastFailureCleared) return false;
    const next = new Map(managers);
    next.set(sessionManagerId, { ...existing, lastFailureCleared: true });
    managers = next;
    return true;
  }

  function remember(sessionManagerId: string, executionId: string) {
    const order = startedOrder.get(sessionManagerId) ?? [];
    if (!order.includes(executionId)) {
      order.push(executionId);
      if (order.length > STARTED_KEPT) order.splice(0, order.length - STARTED_KEPT);
    }
    startedOrder.set(sessionManagerId, order);
  }

  /**
   * A command started (`executionId` null: one routed to a terminal, which the daemon does not run). Clears the
   * failed state unless it is THIS command's — a completion can reach the page before its own `sm:exec:started`
   * (early-execution-events), and that start must not wipe the failure it just reported.
   */
  function noteStarted(sessionManagerId: string, executionId: string | null) {
    if (executionId) remember(sessionManagerId, executionId);
    const failure = managers.get(sessionManagerId)?.lastFailure;
    if (failure && failure.executionId !== executionId) setLastFailure(sessionManagerId, undefined);
  }

  /**
   * A command completed with the daemon's verdict. Applied only when it is the session's latest command: a command
   * typed while another ran is started (and acknowledged) first, so the earlier one's late failure is not the bar's.
   * An execution never seen starting is taken as the latest (its start is still on the way).
   */
  function noteCompletion(sessionManagerId: string, executionId: string, raw: unknown) {
    const order = startedOrder.get(sessionManagerId);
    const known = order?.includes(executionId) ?? false;
    if (known && order!.at(-1) !== executionId) return;
    if (!known) remember(sessionManagerId, executionId);
    setLastFailure(sessionManagerId, parseCommandFailure(raw, executionId));
  }

  /**
   * Adopt a session manager that already exists in the backend registry.
   * Used during restore to pre-populate known remote sessions without a full
   * sm:connect round-trip, so the sidebar shows correct connection info immediately.
   */
  function adoptSessionManager(model: SessionManagerModel): void {
    hostIdentity.learn(model.connectionKey, model.computerName);
    hostIdentity.learnLabel(model.connectionKey, model.hostLabel);
    flushSync(() => {
      const next = new Map(managers);
      next.set(model.id, model);
      managers = next;
    });
  }

  function cleanup(): void {
    for (const unsub of unsubscribes) {
      unsub();
    }
    unsubscribes = [];
    for (const id of [...cancelTimers.keys()]) clearCancelTimer(id);
    managers = new Map();
    startedOrder.clear();
    connectingByManager = new Map();
    connectingByCorrelation = new Map();
  }

  /** Drops the progress entries a settled connect owned, under either identity. */
  function clearConnecting(correlationId?: string, sessionManagerId?: string): void {
    if (correlationId && connectingByCorrelation.has(correlationId)) {
      const next = new Map(connectingByCorrelation);
      next.delete(correlationId);
      connectingByCorrelation = next;
    }
    if (sessionManagerId && connectingByManager.has(sessionManagerId)) {
      const next = new Map(connectingByManager);
      next.delete(sessionManagerId);
      connectingByManager = next;
    }
  }

  /**
   * The progress text for ONE session, or for the single connect in flight when the caller has
   * no id yet. Null when it cannot be said which connect a message belongs to — an ambiguous
   * answer here is a tab reporting another tab's host.
   */
  function connectingMessageFor(sessionManagerId?: string | null): string | null {
    if (sessionManagerId) {
      const scoped = connectingByManager.get(sessionManagerId);
      if (scoped) return scoped;
    }
    if (connectingByCorrelation.size !== 1) return null;
    return [...connectingByCorrelation.values()][0];
  }

  /**
   * Get the session manager state for a process via its sessionManagerId.
   * Returns undefined for processes without a sessionManagerId (local, not yet migrated).
   */
  function getStateForProcess(process: DesktopProcess): SessionManagerState | undefined {
    if (!process.sessionManagerId) return undefined;
    return managers.get(process.sessionManagerId)?.state;
  }

  /**
   * Get the worst session manager state across all processes.
   * Returns undefined if no process has a tracked session manager.
   * Processes without a sessionManagerId are treated as connected; a retired manager says nothing about the host.
   */
  function getWorstStateForProcesses(processes: DesktopProcess[]): LinkState | undefined {
    let worst: LinkState | undefined;
    const seen = new Set<string>();

    for (const proc of processes) {
      const smId = proc.sessionManagerId;
      if (!smId || seen.has(smId)) continue;
      seen.add(smId);

      const sm = managers.get(smId);
      if (!sm || sm.state === 'retired') continue;

      if (!worst || stateSeverity[sm.state] > stateSeverity[worst]) {
        worst = sm.state;
      }
    }
    return worst;
  }

  /**
   * Check whether a process has a session manager with a remote connection kind.
   */
  function isRemoteProcess(process: DesktopProcess): boolean {
    if (!process.sessionManagerId) return false;
    const sm = managers.get(process.sessionManagerId);
    if (!sm) return false;
    return sm.connectionKind !== 'local';
  }

  /**
   * Check whether any process in the list is remote (has a non-local session manager).
   */
  function hasRemoteProcesses(processes: DesktopProcess[]): boolean {
    return processes.some((p) => isRemoteProcess(p));
  }

  /**
   * The session managers on one connection, keyed by the backend-sent `connectionKey` (the URI only
   * for a manager adopted from an older backend), in the order this page learned of them. A local
   * manager is on `local`. A retired one is on none: its id reaches nothing. Ordering by desktop is the caller's: this store does not know desktops.
   */
  function managersOn(connectionKey: string): SessionManagerModel[] {
    const out: SessionManagerModel[] = [];
    for (const sm of managers.values()) {
      if (sm.state !== 'retired' && managerConnectionKey(sm) === connectionKey) out.push(sm);
    }
    return out;
  }

  /**
   * Get all session manager IDs that are currently in a 'connected' state.
   */
  function getConnectedSessionManagerIds(): string[] {
    const ids: string[] = [];
    for (const [id, sm] of managers) {
      if (sm.state === 'connected') ids.push(id);
    }
    return ids;
  }

  return {
    get sessionManagers() {
      return managers;
    },
    /** Unscoped progress text: only ever answered when exactly one connect is in flight. */
    get connectingMessage() {
      return connectingMessageFor(null);
    },
    connectingMessageFor,
    getSessionManager,
    getCwd,
    createSessionManager,
    adoptSessionManager,
    reconnect,
    askedAgain: clearCancelTimer,
    cancelReconnect,
    disconnect,
    getStateForProcess,
    getWorstStateForProcesses,
    isRemoteProcess,
    hasRemoteProcesses,
    getConnectedSessionManagerIds,
    managersOn,
    /** A launch that is not a command line (`/claude`, `/x`) started: it ends the failed state as any start does. */
    noteLaunched: (sessionManagerId: string) => noteStarted(sessionManagerId, null),
    clearFailureMessage,
    initialize,
    cleanup
  };
}

export const sessionManagerStore = createSessionManagerStore();
