import { flushSync } from 'svelte';
import { heardDisconnect } from './user-open';
import {
  send,
  on,
  onConnectionChange,
  getConnectionStatus,
  type BridgeConnectionStatus
} from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import {
  appendStage,
  closeStages,
  type ConnectionStageEntry
} from '$lib/utils/connection-stages';
import { readEarlyBuild, type EarlyBuild } from '$lib/utils/early-build';
import { connectionKeyFromUri, managerConnectionKey } from '$lib/utils/connection';
import {
  isInFlight, onOlderServerAgain, onReplaceReply, onReplaceStarted, onReplaceState, onReplaceTimeout, parseReplacePreview,
  startReplace, REPLACE_ANSWER_CAP_MS, type ReplaceItem, type ReplacePreview, type ReplaceWhen
} from '$lib/utils/server-replacement';

export type ConnectionStateName =
  | 'connected'
  | 'connecting'
  | 'reconnecting'
  | 'disconnected'
  | 'failed';

/**
 * Specific failure reason for state === 'failed'. Mirrors
 * BeagleTerm.Pty.Transport.ConnectionFailureReason (lowercased by the backend).
 */
export type ConnectionFailureReason =
  | 'unknown'
  | 'timeout'
  | 'cancelled'
  | 'authfailed'
  | 'hostunreachable'
  | 'bootstrapfailed'
  | 'probefailed'
  | 'uploadfailed'
  | 'deployfailed'
  | 'daemonstartfailed'
  | 'bridgefailed'
  | 'disconnected'
  /** The local SSH config uses something this client cannot apply — retrying will not help. */
  | 'configinvalid'
  /** The host's session data is from a newer BeagleTerm — update this app; Replace cannot help. */
  | 'serverdatanewer'
  /** The session server can't open its file there now (held, not writable, disk full); it is tried again. */
  | 'serverdataunavailable'
  /** The user disconnected the host; connects are refused until they press Reconnect. */
  | 'detachedbyuser'
  /** WSL on this computer: not installed, hung, a service error code, or no such distro (WslHealth). */
  | 'wslnotinstalled'
  | 'wslnotresponding'
  | 'wslserviceerror'
  | 'wsldistromissing'
  /** SSH: the port refused, the name did not resolve, the host key is not trusted. */
  | 'connectionrefused'
  | 'hostnotfound'
  | 'hostkeynottrusted'
  /** The host answers and lacks something the session server needs; `setup` says what. */
  | 'hostsetupneeded'
  /** The host is there and no session server runs on it; a probe nobody asked for never starts one. */
  | 'daemonnotrunning';

/** What a host lacks and the way out (HostSetupProblem, composed by the backend; never host output). */
export interface HostSetup {
  kind: string;
  /** A phrase with no host in it: "libstdc++ is not installed". */
  reason: string;
  /** The exact command for that distribution, when a package fixes it. */
  command?: string | null;
  advice?: string | null;
  /** The argv of a terminal on this computer that runs `command` on the host (`ssh -t …`, `wsl.exe …`). */
  terminal?: string[] | null;
  /** Where `command` runs, when not on the host itself (PowerShell remoting: "this computer, …"). */
  runOn?: string | null;
  /** What `command` opens up, when it widens who may connect or what is trusted. */
  opens?: string | null;
  /** With kind `windowshost`: the same computer over PowerShell remoting; `terminal` is then plain `ssh` to it. */
  psRemoteUri?: string | null;
  /** For Mosh: the same host over SSH, which needs nothing more there. */
  sshUri?: string | null;
  /** With kind `firstinstall`: the megabytes a yes would send there. `terminal` is then plain `ssh` to it too. */
  sizeMb?: number | null;
}

export interface ConnectionState {
  state: ConnectionStateName;
  attempt?: number;
  maxAttempts?: number | null;
  error?: string;
  failureReason?: ConnectionFailureReason;
  /** With `hostsetupneeded`: what the host lacks. */
  setup?: HostSetup | null;
  /** Wall-clock ms when the state entered its current value; set for Connecting. */
  since?: number;
  /**
   * With `reconnecting`: the host has been absent past the backend's reconnect ramp. It is probed
   * quietly, minutes apart, for as long as something here needs it (RemoteConnectionManagerBase.Away).
   */
  away?: boolean;
  /** With `away`: when its link was last up, epoch ms. */
  lastSeen?: number | null;
  /** Current bootstrap stage identifier (e.g. "bootstrap:upload"). */
  stage?: string;
  /** Human-readable progress message for the current stage. */
  stageMessage?: string;
  /**
   * Every stage this connect attempt has been through, oldest first, with durations.
   *
   * `stage`/`stageMessage` answer "what is it doing"; this answers "what has it done, and where
   * did the time go" — the question a user staring at a throbber for forty seconds is actually
   * asking, and the one a bug report needs. Reset when a new attempt starts, so it always
   * describes the connect in front of you rather than accumulating across retries.
   *
   * Optional: a state can legitimately exist without one — a connection that failed before any
   * stage was reported, or a caller constructing a state to ask about its failure reason.
   */
  stages?: ConnectionStageEntry[];
}

/**
 * A connection that came up on a session server OLDER than this app's build, because nobody
 * approved replacing it (`connection:olderServerAttached`). `unanswered`: the replace question timed
 * out or could not be shown — the user never chose this, which is why it is said out loud and a
 * replace is offered. `declined`: the user chose to keep it.
 */
export interface OlderServerNotice {
  localVersion?: string | null;
  remoteVersion?: string | null;
  /**
   * `upgrade-failed`: the replacement was approved (or needed nothing approved) but the upgrade
   * failed on the host — no room to stage it, a payload that did not unpack or run, a swap that
   * was rolled back — and the previous server was kept running. `detail` says which.
   */
  reason: 'unanswered' | 'declined' | 'upgrade-failed';
  detail?: string | null;
}

interface OlderServerAttachedPayload extends Partial<OlderServerNotice> {
  connectionKey?: string;
}

/**
 * One line for the banner: what is running, what this app ships, and why it was kept.
 *
 * The two versions are payload hashes, which say only that the builds DIFFER — not which is
 * newer. The banner used to call the running server "older", and a host running a newer build
 * (one that had already moved the session database past what this app reads) got told to
 * replace it: the replace then failed, having ended that server's terminals. So it names the
 * difference, and warns about the newer case, rather than claim an age it cannot know.
 */
export function describeOlderServer(connectionKey: string, notice: OlderServerNotice): string {
  const short = (v?: string | null) => (v ? v.slice(0, 8) : 'unknown');
  if (notice.reason === 'upgrade-failed') {
    return (
      `${connectionKey} kept its previous session server (${short(notice.remoteVersion)}) because upgrading it to ` +
      `${short(notice.localVersion)} failed${notice.detail ? `: ${notice.detail}` : ''}. ` +
      'Replacing it retries the upgrade and ends the terminals and agent chats it holds.'
    );
  }
  const why =
    notice.reason === 'unanswered'
      ? 'nobody answered whether to replace it'
      : 'you chose to keep it';
  return (
    `${connectionKey} is running a different session server build (${short(notice.remoteVersion)}; ` +
    `this app is ${short(notice.localVersion)}) — ${why}. Replacing it ends the terminals and agent chats it holds, ` +
    `and fails if that build is newer than this app — update BeagleTerm instead.`
  );
}

interface ConnectionStateChangedPayload {
  connectionKey: string;
  state: ConnectionStateName;
  attempt?: number;
  maxAttempts?: number | null;
  error?: string;
  failureReason?: ConnectionFailureReason;
  setup?: HostSetup | null;
  stage?: string;
  stageMessage?: string;
  away?: boolean;
  lastSeen?: number | null;
  /** With `disconnected`: the user's disconnect that holds the host (user-open.ts). */
  disconnectId?: string | null;
}

export { connectionKeyFromUri };

/**
 * The connection key of a REMOTE session manager, or undefined for a local one (or none).
 *
 * The backend's own key when it sent one (`sm:connected` / `sm:active-list`); the URI is only the
 * fallback for a manager adopted from an older backend. The URI cannot be the source: it omits
 * what the backend fills in, so `workspace://host` never equalled the `user@host:22` its state
 * is reported under.
 */
export function remoteConnectionKey(sessionManagerId?: string | null): string | undefined {
  if (!sessionManagerId) return undefined;
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  if (!sm || sm.connectionKind === 'local') return undefined;
  return managerConnectionKey(sm);
}

/**
 * The connection key a process's sessions live on. `local` is a key like any other.
 *
 * The backend now reports `connection:stateChanged` for the LOCAL bridge too — the local daemon
 * can die and be respawned exactly as a remote one can. Deriving the key from the URI alone
 * answered `undefined` for every local process, so a local failure matched no process and no
 * desktop: the tabs showed nothing, and the one transport whose death is invisible from a status
 * bar stayed invisible.
 */
export const LOCAL_CONNECTION_KEY = 'local';

export function processConnectionKey(proc: {
  sessionManagerId?: string;
  source?: { kind?: string; uri?: string };
}): string {
  // The session manager's own key when the process has one. A process that has not connected
  // yet (or whose connect failed) has none, and is keyed by the host it was recorded against:
  // calling it local would hand a remote tile the local daemon's state and events.
  const live = remoteConnectionKey(proc.sessionManagerId);
  if (live) return live;
  const source = proc.source;
  if (!source || source.kind === 'local' || !source.uri) return LOCAL_CONNECTION_KEY;
  return connectionKeyFromUri(source.uri) ?? LOCAL_CONNECTION_KEY;
}

/** A desktop that has processes on one connection, as a question about that connection names it. */
export interface DesktopOnConnection {
  id: string;
  name: string;
  processCount: number;
}

/**
 * The desktops with processes on `connectionKey`, in tab order. Answers "what will this end?" for
 * a question that is about a connection, not about a tab — keyed the same way connection events
 * are matched to processes (processConnectionKey).
 */
export function desktopsOnConnection(
  desktops: readonly { id: string; name: string; processes: readonly Parameters<typeof processConnectionKey>[0][] }[],
  connectionKey: string
): DesktopOnConnection[] {
  if (!connectionKey) return [];
  const found: DesktopOnConnection[] = [];
  for (const d of desktops) {
    const processCount = d.processes.filter((p) => processConnectionKey(p) === connectionKey).length;
    if (processCount > 0) found.push({ id: d.id, name: d.name, processCount });
  }
  return found;
}

function createConnectionStore() {
  let connectionStates = $state<Map<string, ConnectionState>>(new Map());
  // Connections attached to an older session server, by key. Shown until the key's next state
  // change: the backend reports it right AFTER `connected`, so any other state means a new attempt
  // (which reports again if it keeps an older server) or a connection that is gone.
  let olderServers = $state<Map<string, OlderServerNotice>>(new Map());
  // Connected hosts that keep an early build for now, by key. Reported right after `connected`, so any other state ends it.
  let earlyBuilds = $state<Map<string, EarlyBuild>>(new Map());
  // Replaces this page started, by key, until each lands (dropped once nothing is in flight) or
  // fails (kept, with Retry, until retried or dismissed). The header's progress reads it.
  let replacements = $state<Map<string, ReplaceItem>>(new Map());
  const replaceTimers = new Map<string, ReturnType<typeof setTimeout>>();
  // Status of the GUI↔backend transport link itself (distinct from per-host remote state above).
  // This is the single subscribe point for "did the backend link drop?" — the UI reads it for a
  // disconnected indicator, and it seeds from the bridge's current status at construction.
  let bridgeStatus = $state<BridgeConnectionStatus>(getConnectionStatus());
  let unsubscribes: (() => void)[] = [];

  /**
   * Get connection state for a given connectionKey.
   */
  function getConnectionState(connectionKey: string): ConnectionState | undefined {
    return connectionStates.get(connectionKey);
  }

  /**
   * Look up the connection state for a profile, by the `connectionKey` the backend sent with it
   * (`ProfileWire`: the connect's own factory). Nothing is derived here: a page-side copy could not
   * know the account a user-less SSH profile connects as, so it matched any user's connection to the
   * same host. Returns the key with the state so callers can wire a cancel button to it.
   */
  function findConnectionStateForProfile(profile: {
    connectionKey?: string;
  }): { connectionKey: string; state: ConnectionState } | undefined {
    const key = profile.connectionKey;
    if (!key) return undefined;
    const state = connectionStates.get(key);
    return state ? { connectionKey: key, state } : undefined;
  }

  /**
   * Get connection state for a process by looking up its session manager's URI.
   */
  function getProcessConnectionState(processId: string): ConnectionState | undefined {
    for (const desktop of desktopStore.desktops) {
      const proc = desktop.processes.find((p) => p.id === processId);
      if (proc) {
        return connectionStates.get(processConnectionKey(proc));
      }
    }
    return undefined;
  }

  /**
   * Get connection state for the active desktop's foreground process.
   */
  function getActiveDesktopConnectionState(): ConnectionState | undefined {
    const proc = desktopStore.activeForegroundProcess;
    if (!proc) return undefined;
    return connectionStates.get(processConnectionKey(proc));
  }

  /**
   * Get all processIds affected by a given connectionKey.
   */
  function getAffectedProcessIds(connectionKey: string): string[] {
    const ids: string[] = [];
    for (const desktop of desktopStore.desktops) {
      for (const proc of desktop.processes) {
        if (processConnectionKey(proc) === connectionKey) {
          ids.push(proc.id);
        }
      }
    }
    return ids;
  }

  /**
   * Get all desktopIds that have at least one process affected by a given connectionKey.
   */
  function getAffectedDesktopIds(connectionKey: string): string[] {
    const ids: string[] = [];
    for (const desktop of desktopStore.desktops) {
      const hasAffected = desktop.processes.some(
        (p) => processConnectionKey(p) === connectionKey
      );
      if (hasAffected) {
        ids.push(desktop.id);
      }
    }
    return ids;
  }

  /**
   * Request a manual reconnect for a connectionKey. Answers whether the backend had anything to retry.
   */
  async function reconnect(connectionKey: string): Promise<boolean> {
    askedAgain(connectionKey);
    const r = await tryRequest<{ triggered?: boolean }>('connection:reconnect', { connectionKey });
    return r.ok && r.value?.triggered === true;
  }

  /** The host is asked for again: a Cancel still waiting to be confirmed no longer ends it (reconnect-after-cancel). */
  function askedAgain(connectionKey: string): void {
    clearCancelTimer(connectionKey);
  }

  /** The older-server notice for a key, if its connection kept one. */
  function getOlderServer(connectionKey: string): OlderServerNotice | undefined {
    return olderServers.get(connectionKey);
  }

  function forgetOlderServer(connectionKey: string): void {
    if (!olderServers.has(connectionKey)) return;
    const next = new Map(olderServers);
    next.delete(connectionKey);
    olderServers = next;
  }

  /** The early build a connected host keeps for now, if it does. */
  function getEarlyBuild(connectionKey: string | null | undefined): EarlyBuild | undefined {
    return connectionKey ? earlyBuilds.get(connectionKey) : undefined;
  }

  function forgetEarlyBuild(connectionKey: string): void {
    if (!earlyBuilds.has(connectionKey)) return;
    const next = new Map(earlyBuilds);
    next.delete(connectionKey);
    earlyBuilds = next;
  }

  /** The answer cap for a replace that is in flight: one that never reports is shown as failed, with Retry. */
  function armReplaceCap(connectionKey: string): void {
    const prior = replaceTimers.get(connectionKey);
    if (prior) clearTimeout(prior);
    replaceTimers.set(connectionKey, setTimeout(() => {
      replaceTimers.delete(connectionKey);
      updateReplacement(connectionKey, onReplaceTimeout);
    }, REPLACE_ANSWER_CAP_MS));
  }

  /**
   * Replace a host's older server. `when` is the user's choice and the daemon's to carry out: `idle` (the default) —
   * the daemon replaces it once no terminal on it is working or waiting for input, however long that takes; `now` —
   * the daemon warns every terminal and proceeds after its grace. The click is the approval of the version question
   * for that one connect. The outcome arrives as ordinary connection state.
   */
  function replaceOlderServer(connectionKey: string, when: ReplaceWhen = 'idle'): void {
    if (!connectionKey) return;
    // Asked for: what the replace ends restarts on its own, without a toast for each part of it. A waiting replace
    // is expected only once it starts (`connection:replaceStarted`) — it may be hours away.
    if (when === 'now') interruptions.expectReplacement([connectionKey]);
    forgetOlderServer(connectionKey);
    setReplacement(connectionKey, startReplace(connectionKey, Date.now(), when));
    if (when === 'now') armReplaceCap(connectionKey);
    flushSync();
    void tryRequest<{ started?: boolean }>('connection:replaceServer', { connectionKey, when }).then((r) => {
      updateReplacement(connectionKey, (item) =>
        onReplaceReply(item, r.ok ? { ok: true, started: r.value?.started !== false } : { ok: false, error: r.error.message }));
    });
  }

  /**
   * Replace all: THE way several hosts' older servers are replaced — the choice dialog's buttons end here, each host
   * with its own `when` (the same choice, except that a host with nothing running is replaced at once).
   */
  function replaceOlderServers(plans: readonly ({ key: string; when: ReplaceWhen } | string)[]): void {
    const seen = new Set<string>();
    for (const p of plans) {
      const { key, when } = typeof p === 'string' ? { key: p, when: 'idle' as ReplaceWhen } : p;
      if (!key || seen.has(key)) continue;
      seen.add(key);
      replaceOlderServer(key, when);
    }
  }

  /**
   * The connect-time question was answered with a replace (`when-idle` / `after-warning`): the backend attaches first
   * and starts the replace itself, so this only shows it — no request is sent.
   */
  function noteReplaceChosen(connectionKey: string, when: ReplaceWhen): void {
    if (!connectionKey) return;
    if (when === 'now') interruptions.expectReplacement([connectionKey]);
    setReplacement(connectionKey, startReplace(connectionKey, Date.now(), when));
    if (when === 'now') armReplaceCap(connectionKey);
    flushSync();
  }

  /** "Keep older server" on a replace that waits for idle: the daemon's plan is cancelled and the host is offered again. */
  function cancelPendingReplace(connectionKey: string): void {
    if (!connectionKey) return;
    if (replacements.get(connectionKey)?.phase === 'waiting') {
      setReplacement(connectionKey, null);
      flushSync();
    }
    void tryRequest('connection:cancelReplace', { connectionKey });
  }

  /**
   * The host's drain is over without this page's replace having started (the backend's flow continued, was cancelled or
   * failed; or the host came back on another daemon — replaced by the installer, `tman stop-daemon`, a crash). A
   * `waiting` item has nothing left to wait for, so it goes; an item already in flight reports through connection state.
   */
  function endWaitingReplace(connectionKey: string): void {
    if (replacements.get(connectionKey)?.phase !== 'waiting') return;
    setReplacement(connectionKey, null);
    flushSync();
  }

  /** What replacing a host's server would stop, from its daemon. Null when it could not be asked. */
  async function previewReplace(connectionKey: string): Promise<{ preview: ReplacePreview | null; error?: string }> {
    const r = await tryRequest<Record<string, unknown>>('connection:replacePreview', { connectionKey }, { timeoutMs: 15_000 });
    if (!r.ok) return { preview: null, error: r.error.message };
    const preview = parseReplacePreview(r.value);
    return preview ? { preview } : { preview: null, error: 'The host did not say what is running there.' };
  }

  function setReplacement(key: string, item: ReplaceItem | null): void {
    const next = new Map(replacements);
    if (item) next.set(key, item);
    else next.delete(key);
    if (!item || !isInFlight(item)) {
      const timer = replaceTimers.get(key);
      if (timer) { clearTimeout(timer); replaceTimers.delete(key); }
    }
    // A batch is over once nothing is in flight: what landed has nothing more to say; what failed
    // stays, with Retry.
    if (![...next.values()].some(isInFlight)) {
      for (const [k, v] of next) if (v.phase === 'done') next.delete(k);
    }
    replacements = next;
  }

  function updateReplacement(key: string, fn: (item: ReplaceItem) => ReplaceItem | null): void {
    const item = replacements.get(key);
    if (!item) return;
    const next = fn(item);
    if (next === item) return;
    setReplacement(key, next);
    flushSync();
  }

  /** Hides a failed replace (the host's older-server notice, if it kept one, stays). */
  function dismissReplaceFailure(connectionKey: string): void {
    if (replacements.get(connectionKey)?.phase !== 'failed') return;
    setReplacement(connectionKey, null);
    flushSync();
  }

  /** Hide the notice without replacing anything (it comes back on the next connect that keeps one). */
  function dismissOlderServer(connectionKey: string): void {
    forgetOlderServer(connectionKey);
    flushSync();
  }

  /**
   * A deliberate disconnect of the host (spec v11 §4.2): `connection:detach`, never `sm:disconnect`.
   * The backend cancels any connect or reconnect on the key, drops the connection and reports
   * `disconnected`; the daemon's sessions keep running and come back on Reconnect. Resolves with
   * whether the backend accepted it; the host's state still arrives as ordinary connection state.
   */
  async function disconnect(connectionKey: string): Promise<boolean> {
    // Named here, so whatever the user opens next can say it came after this press (user-open.ts).
    const disconnectId = crypto.randomUUID();
    heardDisconnect(connectionKey, disconnectId);
    const r = await tryRequest('connection:detach', { connectionKey, disconnectId });
    return r.ok;
  }

  /**
   * Hosts already disconnected when this page came to hear of them (it was reloaded, or its link was down): shown as
   * disconnected, with Reconnect, and what the user opens on one connects it.
   */
  async function readDisconnects(): Promise<void> {
    const earlyBefore = earlyBuilds;
    const r = await tryRequest<{ held?: { connectionKey?: unknown; disconnectId?: unknown }[]; earlyBuilds?: unknown[] }>('connection:disconnects', {});
    if (!r.ok || !Array.isArray(r.value?.held)) return;
    const next = new Map(connectionStates);
    for (const { connectionKey, disconnectId } of r.value.held) {
      if (typeof connectionKey !== 'string' || typeof disconnectId !== 'string') continue;
      heardDisconnect(connectionKey, disconnectId);
      if (next.get(connectionKey)?.state !== 'disconnected') {
        next.set(connectionKey, { state: 'disconnected', since: Date.now(), stages: [] });
      }
    }
    connectionStates = next;
    // The answer is the whole list: a host that is not in it has ended its early build while this page could not hear it.
    // Only what was heard while the answer was on its way is newer.
    const early = new Map([...earlyBuilds].filter(([key, build]) => earlyBefore.get(key) !== build));
    for (const raw of Array.isArray(r.value.earlyBuilds) ? r.value.earlyBuilds : []) {
      const report = readEarlyBuild(raw);
      // A state heard while this was on its way is newer than the answer.
      if (report && !early.has(report.key) && (next.get(report.key)?.state ?? 'connected') === 'connected') early.set(report.key, report.early);
    }
    earlyBuilds = early;
    flushSync();
  }

  /**
   * Request cancellation of an in-progress reconnect.
   */
  function cancelReconnect(connectionKey: string): void {
    send('connection:cancelReconnect', { connectionKey });
  }

  /**
   * Request cancellation of an in-progress initial bootstrap (Connecting state).
   * The backend interrupts the bootstrap CTS and emits Failed(Cancelled).
   */
  function cancelConnect(connectionKey: string): void {
    send('workspace:cancel', { connectionKey });
    // The badge is driven only by the backend's stateChanged. If the cancel is never confirmed
    // (the host or the bridge has stopped answering), the user's Cancel must still end it here.
    clearCancelTimer(connectionKey);
    cancelTimers.set(connectionKey, setTimeout(() => {
      cancelTimers.delete(connectionKey);
      settleInProgress(connectionKey, 'cancelled', 'Cancelled — the host did not confirm.');
    }, CANCEL_CONFIRM_MS));
  }

  /** Hosts the user agreed to put the session server on, while that connect runs: what the tab says it is sending. */
  let installing = $state<ReadonlySet<string>>(new Set());

  function setInstalling(connectionKey: string, on: boolean): void {
    if (installing.has(connectionKey) === on) return;
    const next = new Set(installing);
    if (on) next.add(connectionKey);
    else next.delete(connectionKey);
    installing = next;
  }

  /** The user's yes to the first install on a host. It connects nothing: the caller retries once this says true. */
  async function allowInstall(connectionKey: string): Promise<boolean> {
    const r = await tryRequest<{ allowed?: boolean }>('connection:allowInstall', { connectionKey });
    const allowed = r.ok && r.value?.allowed === true;
    // Connected by now (another window's yes): the retry just gets that connection.
    if (allowed && getConnectionState(connectionKey)?.state !== 'connected') setInstalling(connectionKey, true);
    return allowed;
  }

  /** Plain SSH instead: ends a connect in flight and takes a yes back. The argv of the user's own `ssh`, or null. */
  async function plainSsh(connectionKey: string): Promise<string[] | null> {
    const r = await tryRequest<{ terminal?: string[] | null }>('connection:plainSsh', { connectionKey });
    setInstalling(connectionKey, false);
    return r.ok && r.value?.terminal?.length ? r.value.terminal : null;
  }

  /** How long a Cancel waits for the backend's Failed(cancelled) before settling the badge itself. */
  const CANCEL_CONFIRM_MS = 10_000;
  const cancelTimers = new Map<string, ReturnType<typeof setTimeout>>();

  function clearCancelTimer(connectionKey: string): void {
    clearTimeout(cancelTimers.get(connectionKey));
    cancelTimers.delete(connectionKey);
  }

  /**
   * Ends an in-progress (connecting / reconnecting) badge locally, for `connectionKey` or for all.
   * Only ever moves Connecting/Reconnecting to Failed: a state the backend has already settled is
   * left alone, and a later stateChanged still wins.
   */
  function settleInProgress(connectionKey: string | null, failureReason: ConnectionFailureReason, error: string): void {
    let next: Map<string, ConnectionState> | null = null;
    for (const [key, entry] of connectionStates) {
      if (connectionKey !== null && key !== connectionKey) continue;
      if (entry.state !== 'connecting' && entry.state !== 'reconnecting') continue;
      next ??= new Map(connectionStates);
      next.set(key, { ...entry, state: 'failed', failureReason, error, since: Date.now() });
    }
    if (!next) return;
    connectionStates = next;
    flushSync();
  }

  /**
   * Initialize the store by subscribing to backend messages.
   */
  function initialize(): void {
    cleanup();
    void readDisconnects();

    // Track the transport-link status so the UI has one authoritative place to read it.
    unsubscribes.push(
      onConnectionChange((change) => {
        flushSync(() => {
          bridgeStatus = change.status;
        });
        // Nothing reports on a connect to this page once the link is down: a "Connecting..."
        // badge would otherwise spin until the next stateChanged, which may never come.
        if (change.status === 'disconnected') {
          for (const key of [...cancelTimers.keys()]) clearCancelTimer(key);
          settleInProgress(null, 'disconnected', 'The link to the backend dropped during the connect.');
        }
        if (change.status === 'connected' && change.reconnected) void readDisconnects();
      })
    );

    unsubscribes.push(
      on<ConnectionStateChangedPayload>('connection:stateChanged', (payload) => {
        if (payload.disconnectId) heardDisconnect(payload.connectionKey, payload.disconnectId);
        // The attempt a Cancel was about is over: the timer would end the next one.
        if (payload.state !== 'connecting' && payload.state !== 'reconnecting') clearCancelTimer(payload.connectionKey);
        flushSync(() => {
          const now = Date.now();
          const newStates = new Map(connectionStates);
          const prev = newStates.get(payload.connectionKey);
          // Preserve `since` across re-emissions of the same state (no reset on
          // every Reconnecting attempt); reset on a distinct state transition.
          const sameState = prev?.state === payload.state;
          const since = sameState ? prev!.since : now;

          // The trail belongs to ONE attempt. STARTING an attempt — entering connecting or
          // reconnecting from a state that was neither — begins a fresh one, or a retry would
          // read as a single impossibly long connect whose early stages belong to an attempt
          // that already failed. Every other transition carries the trail forward, including
          // the terminal one: "it connected, and here is where the 40s went" is worth as much
          // after the fact as during.
          const inProgress = payload.state === 'connecting' || payload.state === 'reconnecting';
          const wasInProgress = prev?.state === 'connecting' || prev?.state === 'reconnecting';
          const priorTrail = inProgress && !wasInProgress ? [] : (prev?.stages ?? []);

          let stages: ConnectionStageEntry[];
          if (inProgress) {
            stages = payload.stage
              ? appendStage(priorTrail, payload.stage, payload.stageMessage ?? '', now)
              : priorTrail.slice();
          } else {
            // Connected, failed or dropped: nothing further will be reported for this attempt,
            // so close the open stage and freeze its duration.
            stages = closeStages(priorTrail, now);
          }

          newStates.set(payload.connectionKey, {
            state: payload.state,
            attempt: payload.attempt,
            maxAttempts: payload.maxAttempts,
            error: payload.error,
            failureReason: payload.failureReason,
            ...(payload.setup ? { setup: payload.setup } : {}),
            ...(payload.away ? { away: true, lastSeen: payload.lastSeen ?? null } : {}),
            since,
            stage: payload.stage,
            stageMessage: payload.stageMessage,
            stages
          });
          connectionStates = newStates;
          if (!inProgress) setInstalling(payload.connectionKey, false);
          if (payload.state !== 'connected') {
            forgetOlderServer(payload.connectionKey);
            forgetEarlyBuild(payload.connectionKey);
          }
          const replacing = replacements.get(payload.connectionKey);
          if (replacing) {
            const next = onReplaceState(replacing, payload.state, payload.error);
            if (next !== replacing) setReplacement(payload.connectionKey, next);
          }
        });
      })
    );

    unsubscribes.push(
      on<OlderServerAttachedPayload>('connection:olderServerAttached', (payload) => {
        const key = payload?.connectionKey;
        if (!key) return;
        const next = new Map(olderServers);
        next.set(key, {
          localVersion: payload.localVersion ?? null,
          remoteVersion: payload.remoteVersion ?? null,
          reason:
            payload.reason === 'declined' || payload.reason === 'upgrade-failed'
              ? payload.reason
              : 'unanswered',
          ...(typeof payload.detail === 'string' ? { detail: payload.detail } : {})
        });
        // Mutate, then flush (see .claude/rules/flush-sync: the wrapped form never runs under vitest).
        olderServers = next;
        // A host being replaced that comes back on the older server: the upgrade failed there (or, for a replace that
        // was waiting for idle, the user kept the older server).
        const replacing = replacements.get(key);
        if (replacing) setReplacement(key, onOlderServerAgain(replacing, payload.detail));
        flushSync();
      }),
      on<unknown>('connection:earlyBuildAttached', (payload) => {
        const report = readEarlyBuild(payload);
        if (!report) return;
        earlyBuilds = new Map(earlyBuilds).set(report.key, report.early);
        flushSync();
      }),
      // The host answers from a different daemon now: a replace that was waiting on the old one has nothing to wait for.
      on<{ connectionKey?: string }>('connection:daemonRestarted', (payload) => {
        if (payload?.connectionKey) endWaitingReplace(payload.connectionKey);
      }),
      // ...and so does a live upgrade: the old daemon is gone either way, its terminals now the successor's.
      on<{ connectionKey?: string }>('connection:daemonUpgraded', (payload) => {
        if (payload?.connectionKey) endWaitingReplace(payload.connectionKey);
      }),
      // A waiting replace got the daemon's go-ahead: it is in flight now, with the answer cap.
      on<{ connectionKey?: string }>('connection:replaceStarted', (payload) => {
        const key = payload?.connectionKey;
        if (!key) return;
        forgetOlderServer(key);
        const item = replacements.get(key);
        if (item?.phase !== 'waiting') return;
        interruptions.expectReplacement([key]);
        setReplacement(key, onReplaceStarted(item, Date.now()));
        armReplaceCap(key);
        flushSync();
      })
    );
  }

  /**
   * Cleanup subscriptions and reset state.
   */
  function cleanup(): void {
    for (const unsub of unsubscribes) {
      unsub();
    }
    unsubscribes = [];
    for (const timer of cancelTimers.values()) clearTimeout(timer);
    cancelTimers.clear();
    connectionStates = new Map();
    olderServers = new Map();
    earlyBuilds = new Map();
    for (const timer of replaceTimers.values()) clearTimeout(timer);
    replaceTimers.clear();
    replacements = new Map();
  }

  /**
   * Severity ranking for connection states (higher = worse).
   */
  const stateSeverity: Record<ConnectionStateName, number> = {
    connected: 0,
    connecting: 1,
    reconnecting: 2,
    disconnected: 3,
    failed: 4
  };

  /**
   * Get the worst connection state across all remote processes in a desktop.
   * Returns undefined if the desktop has no remote processes.
   */
  function getDesktopWorstState(desktopId: string): ConnectionState | undefined {
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    if (!desktop) return undefined;

    let worst: ConnectionState | undefined;
    const seenKeys = new Set<string>();

    for (const proc of desktop.processes) {
      const key = remoteConnectionKey(proc.sessionManagerId);
      if (!key || seenKeys.has(key)) continue;
      seenKeys.add(key);

      const cs = connectionStates.get(key);
      if (!cs) continue;

      if (!worst || stateSeverity[cs.state] > stateSeverity[worst.state]) {
        worst = cs;
      }
    }
    return worst;
  }

  /**
   * Check whether a desktop has any remote processes (with a connection key).
   */
  function desktopHasRemoteProcesses(desktopId: string): boolean {
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    if (!desktop) return false;
    return desktop.processes.some((p) => !!remoteConnectionKey(p.sessionManagerId));
  }

  return {
    get activeDesktopConnectionState() {
      return getActiveDesktopConnectionState();
    },
    get connectionStates() {
      return connectionStates;
    },
    /** Status of the GUI↔backend transport link ('connecting' | 'connected' | 'disconnected'). */
    get bridgeStatus() {
      return bridgeStatus;
    },

    getConnectionState,
    getOlderServer,
    getEarlyBuild,
    replaceOlderServer,
    replaceOlderServers,
    noteReplaceChosen,
    cancelPendingReplace,
    endWaitingReplace,
    previewReplace,
    dismissOlderServer,
    dismissReplaceFailure,
    /** Every host this page knows is on an older server, by key. */
    get olderServers(): ReadonlyMap<string, OlderServerNotice> {
      return olderServers;
    },
    /** Replaces this page started that are in flight or failed. */
    get replacements(): ReadonlyMap<string, ReplaceItem> {
      return replacements;
    },
    findConnectionStateForProfile,
    getProcessConnectionState,
    getAffectedProcessIds,
    getAffectedDesktopIds,
    getDesktopWorstState,
    desktopHasRemoteProcesses,
    reconnect,
    askedAgain,
    disconnect,
    cancelReconnect,
    cancelConnect,
    allowInstall,
    plainSsh,
    /** Plain SSH can still be had instead: once the host puts the helper in place, it is installed. */
    canStopInstall: (connectionKey: string): boolean => getConnectionState(connectionKey)?.stage !== 'bootstrap:start',
    /** The helper is on its way there: a yes was given and that connect runs. */
    isInstalling: (connectionKey: string): boolean =>
      installing.has(connectionKey) && ['connecting', 'reconnecting'].includes(getConnectionState(connectionKey)?.state ?? ''),
    initialize,
    cleanup
  };
}

export const connectionStore = createConnectionStore();

/**
 * Return a user-facing message for a Failed connection state. Falls back to
 * the backend-provided `error` text, and finally to a generic default.
 */
export function formatFailureReason(state: ConnectionState): string {
  const err = state.error?.trim();
  switch (state.failureReason) {
    case 'timeout':
      return err || 'Connection timed out';
    case 'authfailed':
      return err || 'Authentication failed';
    case 'hostunreachable':
      return err || 'Host unreachable';
    case 'bootstrapfailed':
      return err || 'Remote bootstrap failed';
    case 'probefailed':
      return err || 'Remote environment probe failed';
    case 'uploadfailed':
      return err || 'Session server upload failed';
    case 'deployfailed':
      return err || 'Session server deployment failed';
    case 'daemonstartfailed':
      return err || 'Remote daemon did not start';
    case 'bridgefailed':
      return err || 'Session bridge failed';
    case 'cancelled':
      return 'Cancelled';
    case 'disconnected':
      return err || 'Disconnected';
    case 'configinvalid':
      return err || 'The SSH config for this host could not be applied';
    case 'serverdatanewer':
      return err || 'This host has session data from a newer BeagleTerm — update this app to connect';
    case 'serverdataunavailable':
      return err || 'BeagleTerm can\'t open the file with your desktops on this host';
    case 'detachedbyuser':
      return err || 'You disconnected this host — reconnect it to use it again';
    case 'wslnotinstalled':
      return err || "WSL is not installed — install it with 'wsl --install', then restart Windows";
    case 'wslnotresponding':
      return err || "WSL isn't responding — restart the WSL service (Restart-Service LxssManager) or reboot";
    case 'wslserviceerror':
      return err || "WSL reported a service error — run 'wsl --status' to see it";
    case 'wsldistromissing':
      return err || 'That WSL distro is not installed';
    case 'connectionrefused':
      return err || 'The host refused the connection — check the port, or that sshd is running';
    case 'hostnotfound':
      return err || 'The host name could not be resolved — check the name, DNS or VPN';
    case 'hostkeynottrusted':
      return err || "The host's key is not trusted — verify it, then update known_hosts";
    case 'daemonnotrunning':
      return err || 'No session server is running on the host';
    case 'hostsetupneeded':
      return err || 'The host needs setup before the session server can run there';
    case 'unknown':
    default:
      return err || 'Connection failed';
  }
}
