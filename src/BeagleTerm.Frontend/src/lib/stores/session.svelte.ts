import { on } from '$lib/stores/messages';
import { tryRequest, RpcError } from '$lib/stores/rpc';
import { flushSync } from 'svelte';
import { hostAliases } from '$lib/stores/host-aliases.svelte';
import { pinnedHosts } from '$lib/stores/pinned-hosts.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type {
  ConnectionProfile,
  ConnectionHistoryEntry,
  ProfileListResultPayload,
  ProfileCreatedPayload,
  ProfileUpdatedPayload,
  ProfileDeletedPayload,
  ProfileConnectingPayload,
  ProfileWslResultPayload,
  ProfileDockerResultPayload,
  HistoryRecentResultPayload
} from '$lib/types';

/**
 * Every profile request replies on its own result type and, on failure, on the shared
 * `profile:error`. Both now echo the request correlationId (see `ProfileMessageHandler`), which is
 * what lets these go through the generic RPC layer instead of the "first matching broadcast wins"
 * listeners they used to be: two concurrent detects no longer answer each other, and a failed
 * delete no longer rolls back because some unrelated profile operation errored.
 */
const PROFILE_ERROR = ['profile:error'] as const;

/** Background reads (list, history, detection) log; a user's own act returns its outcome. */
function reportFailure(what: string, error: RpcError): void {
  console.error(`[profiles] ${what} failed (${error.code}): ${error.message}`);
}

/**
 * What a user-initiated profile operation came to. Save, delete and connect used to resolve
 * `void` whatever happened, so the editor showed "Saved" and cleared its dirty fields for a
 * request the backend had refused — the user's edits were discarded and the error went to the
 * console. Callers branch on this instead; `error.code === 'aborted'` is the caller's own cancel
 * (the form closed) and is not news to anyone.
 */
export type ProfileOpOutcome<T = void> = { ok: true; value: T } | { ok: false; error: RpcError };

export interface ProfileOpOptions {
  /** The caller's lifetime: an editor that closes abandons its pending save. */
  signal?: AbortSignal;
}

/** Why a connect failed, in the words a toast can carry. */
function connectFailureMessage(name: string | undefined, error: RpcError): string {
  const label = name ? `'${name}'` : 'The saved connection';
  switch (error.code) {
    case 'timeout':
      return `${label} did not answer in time. Try again from the connection picker.`;
    case 'disconnected':
      return `${label} could not be opened: the app lost its backend connection. Try again once it reconnects.`;
    default:
      return error.message;
  }
}

function createSessionStore() {
  let profiles = $state<ConnectionProfile[]>([]);
  // The names profiles give their hosts feed the one host-name rule (host-name.ts).
  hostAliases.source(() => profiles);
  // The profiles the user pinned: their hosts are always in the rail, in profile order.
  pinnedHosts.register('profiles', () => profiles
    .filter((p) => p.alwaysShow && p.connectionKey && p.uri)
    .map((p) => ({ uri: p.uri!, key: p.connectionKey!, label: p.name })), { rank: 0 });
  let recentConnections = $state<ConnectionHistoryEntry[]>([]);
  let unsubscribes: (() => void)[] = [];

  const profilesByKind = $derived(
    profiles.reduce<Record<string, ConnectionProfile[]>>((acc, p) => {
      const key = p.transportKind;
      if (!acc[key]) acc[key] = [];
      acc[key].push(p);
      return acc;
    }, {})
  );

  async function loadProfiles(): Promise<void> {
    const outcome = await tryRequest<ProfileListResultPayload>('profile:list', {}, {
      resultTypes: ['profile:list:result'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) return reportFailure('profile:list', outcome.error);
    profiles = outcome.value.profiles;
    flushSync();
  }

  /**
   * Resolves when the backend confirms the create. The list itself is maintained by the
   * `profile:created` subscription below — one writer, so an awaited create and a create made
   * elsewhere both land exactly once.
   */
  async function createProfile(
    profile: Partial<ConnectionProfile>,
    opts: ProfileOpOptions = {}
  ): Promise<ProfileOpOutcome<ConnectionProfile>> {
    const outcome = await tryRequest<ProfileCreatedPayload>('profile:create', { profile }, {
      resultTypes: ['profile:created'],
      errorTypes: PROFILE_ERROR,
      signal: opts.signal
    });
    if (!outcome.ok) return outcome;
    return { ok: true, value: outcome.value.profile };
  }

  async function updateProfile(
    id: string,
    profile: Partial<ConnectionProfile>,
    opts: ProfileOpOptions = {}
  ): Promise<ProfileOpOutcome<ConnectionProfile>> {
    const outcome = await tryRequest<ProfileUpdatedPayload>('profile:update', { id, profile }, {
      resultTypes: ['profile:updated'],
      errorTypes: PROFILE_ERROR,
      signal: opts.signal
    });
    if (!outcome.ok) return outcome;
    return { ok: true, value: outcome.value.profile };
  }

  /**
   * Pins (or unpins) a profile's host in the rail. Its own request because an imported profile
   * refuses `profile:update`; the list is updated by the `profile:updated` subscription.
   */
  async function setAlwaysShow(id: string, alwaysShow: boolean, opts: ProfileOpOptions = {}): Promise<ProfileOpOutcome<ConnectionProfile>> {
    const outcome = await tryRequest<ProfileUpdatedPayload>('profile:pin', { id, alwaysShow }, {
      resultTypes: ['profile:updated'],
      errorTypes: PROFILE_ERROR,
      signal: opts.signal
    });
    if (!outcome.ok) return outcome;
    return { ok: true, value: outcome.value.profile };
  }

  /**
   * Optimistic removal with a rollback tied to THIS delete. The previous version subscribed to
   * `profile:error` for five seconds and rolled back on anything that arrived — so an unrelated
   * failure resurrected a profile the user had deleted, and a delete that failed after the window
   * closed left the UI claiming success.
   */
  async function deleteProfile(id: string, opts: ProfileOpOptions = {}): Promise<ProfileOpOutcome> {
    const previous = profiles;
    profiles = profiles.filter((p) => p.id !== id);
    flushSync();

    const outcome = await tryRequest('profile:delete', { id }, {
      resultTypes: ['profile:deleted'],
      errorTypes: PROFILE_ERROR,
      signal: opts.signal
    });
    if (outcome.ok) return { ok: true, value: undefined };

    // Rolled back even on the caller's own abort: the request may or may not have landed, and
    // if it did the `profile:deleted` broadcast removes the profile again.
    profiles = previous;
    flushSync();
    return outcome;
  }

  async function importSshConfig(): Promise<void> {
    const outcome = await tryRequest<ProfileListResultPayload>('profile:import-ssh', {}, {
      resultTypes: ['profile:list:result'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) return reportFailure('profile:import-ssh', outcome.error);
    profiles = outcome.value.profiles;
    flushSync();
  }

  /**
   * WSL enumeration shells out on the host and is routinely slow on a cold distro, which is why
   * this leans on the deadline-on-silence budget rather than a fixed one.
   */
  async function detectWsl(): Promise<{ distros: string[]; message: string | null }> {
    const outcome = await tryRequest<ProfileWslResultPayload>('profile:detect-wsl', {}, {
      resultTypes: ['profile:wsl:result'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) {
      reportFailure('profile:detect-wsl', outcome.error);
      return { distros: [], message: null };
    }
    return { distros: outcome.value.distros, message: outcome.value.wslMessage ?? null };
  }

  async function detectWslDistros(): Promise<string[]> {
    return (await detectWsl()).distros;
  }

  async function detectDockerContainers(): Promise<string[]> {
    const outcome = await tryRequest<ProfileDockerResultPayload>('profile:detect-docker', {}, {
      resultTypes: ['profile:docker:result'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) {
      reportFailure('profile:detect-docker', outcome.error);
      return [];
    }
    return outcome.value.containers;
  }

  /**
   * The reply (`profile:connecting`) is what actually starts the session, and it is handled by the
   * subscription below rather than here: a connect can also be initiated from elsewhere (the
   * control socket, a restored desktop) and must take the same path.
   */
  async function connectProfile(id: string, desktopId?: string): Promise<ProfileOpOutcome> {
    const targetDesktopId = desktopId ?? desktopStore.activeDesktopId;
    const outcome = await tryRequest('profile:connect', { id, desktopId: targetDesktopId }, {
      resultTypes: ['profile:connecting'],
      errorTypes: PROFILE_ERROR
    });
    if (outcome.ok) return { ok: true, value: undefined };

    // Refused before any tab existed — a profile deleted elsewhere, a store that cannot be
    // read — so there is no tab to carry a retry marker. The toast does not fade (Decide), and
    // says where to try again. A connect the backend accepted and the transport then refused
    // (an unreachable host, a container profile) lands on its tab instead, with a Retry
    // (createAndConnectProcess below).
    const name = profiles.find((p) => p.id === id)?.name;
    notificationStore.showToast('Connection failed', connectFailureMessage(name, outcome.error), 'error',
      { demand: 'Decide', groupKey: 'connection:failed' });
    return outcome;
  }

  /**
   * Connects a saved profile INTO the current desktop's console (docs/features/cli.md, Decision 7): the backend
   * validates it, records it under Recent and answers its URI exactly as for a tab, but the reply says `into:
   * console`, so the subscription below opens no tab — the caller adds the machine to the console instead. Null
   * when it was refused (the toast says why, as for a tab).
   */
  async function connectProfileIntoConsole(id: string): Promise<ProfileConnectingPayload | null> {
    const outcome = await tryRequest<ProfileConnectingPayload>('profile:connect', { id, into: 'console' }, {
      resultTypes: ['profile:connecting'],
      errorTypes: PROFILE_ERROR
    });
    if (outcome.ok) return outcome.value;
    const name = profiles.find((p) => p.id === id)?.name;
    notificationStore.showToast('Connection failed', connectFailureMessage(name, outcome.error), 'error',
      { demand: 'Decide', groupKey: 'connection:failed' });
    return null;
  }

  async function loadRecentConnections(limit?: number): Promise<void> {
    const outcome = await tryRequest<HistoryRecentResultPayload>(
      'history:recent',
      { limit: limit ?? 50 },
      { resultTypes: ['history:recent:result'], errorTypes: PROFILE_ERROR }
    );
    if (!outcome.ok) return reportFailure('history:recent', outcome.error);
    recentConnections = outcome.value.entries;
    flushSync();
  }

  /**
   * A host typed into the picker's Host box connected: record it so it comes back under Recent,
   * where it can be connected again or saved by name. Best effort — a failure loses a suggestion,
   * never a connection — so it is logged, not raised.
   */
  async function recordTypedHost(sourceUri: string): Promise<void> {
    const outcome = await tryRequest('history:add', { sourceUri }, {
      resultTypes: ['history:added'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) {
      console.warn('[session] history:add failed:', outcome.error.message);
      return;
    }
    await loadRecentConnections();
  }

  async function clearHistory(): Promise<void> {
    const previous = recentConnections;
    recentConnections = [];
    flushSync();
    const outcome = await tryRequest('history:clear', {}, {
      resultTypes: ['history:cleared'],
      errorTypes: PROFILE_ERROR
    });
    if (outcome.ok) return;
    reportFailure('history:clear', outcome.error);
    recentConnections = previous;
    flushSync();
  }

  function initialize(): void {
    cleanup();

    // The list is maintained here and only here, so a profile created/updated/deleted by any
    // actor — this window own request, the control socket, another view — lands exactly once.
    unsubscribes.push(
      on<ProfileCreatedPayload>('profile:created', (payload) => {
        profiles = profiles.some((p) => p.id === payload.profile.id)
          ? profiles
          : [...profiles, payload.profile];
        flushSync();
      })
    );

    unsubscribes.push(
      on<ProfileUpdatedPayload>('profile:updated', (payload) => {
        profiles = profiles.map((p) => (p.id === payload.profile.id ? payload.profile : p));
        flushSync();
      })
    );

    unsubscribes.push(
      on<ProfileDeletedPayload>('profile:deleted', (payload) => {
        profiles = profiles.filter((p) => p.id !== payload.id);
        flushSync();
      })
    );

    unsubscribes.push(
      on<ProfileConnectingPayload>('profile:connecting', (payload) => {
        // A connect into the console: its caller adds the machine to the console (connectProfileIntoConsole).
        if (payload.into === 'console') return;
        const targetDesktopId = payload.desktopId ?? desktopStore.activeDesktopId;
        if (!targetDesktopId) return;

        // The tab is the same thing /ssh and /wsl open: a "Connecting..." stub whose process id
        // is its own session key (a second tab on one host gets its own runspace, and a reload
        // reattaches to it). What makes it a PROFILE tab is the id it carries: the connect is
        // served from the profile — its auth method, identity files and alias — not from
        // `host`, which is only a summary. The id is recorded on the process, so a restore and
        // a Retry connect through the profile too. A connect that fails keeps the tab with the
        // reason and a Retry; it used to log to the console and leave an empty desktop.
        desktopStore.createAndConnectProcess(
          targetDesktopId,
          payload.transportKind,
          payload.host,
          payload.name,
          { profileId: payload.profileId, byUser: true }
        );
      })
    );

    // Load initial data. Failures are reported by the calls themselves.
    void loadProfiles();
    void loadRecentConnections();
  }

  function cleanup(): void {
    for (const unsub of unsubscribes) {
      unsub();
    }
    unsubscribes = [];
    profiles = [];
    recentConnections = [];
  }

  return {
    get profiles() {
      return profiles;
    },
    get profilesByKind() {
      return profilesByKind;
    },
    get recentConnections() {
      return recentConnections;
    },

    loadProfiles,
    createProfile,
    updateProfile,
    setAlwaysShow,
    deleteProfile,
    importSshConfig,
    detectWslDistros,
    detectWsl,
    detectDockerContainers,
    connectProfile,
    connectProfileIntoConsole,
    recordTypedHost,
    loadRecentConnections,
    clearHistory,
    initialize,
    cleanup
  };
}

export const sessionStore = createSessionStore();
