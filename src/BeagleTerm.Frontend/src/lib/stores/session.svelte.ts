import { on } from '$lib/stores/messages';
import { tryRequest, RpcError } from '$lib/stores/rpc';
import { flushSync } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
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

/** Fire-and-forget call sites stay fire-and-forget; the failure surfaces here instead of nowhere. */
function reportFailure(what: string, error: RpcError): void {
  console.error(`[profiles] ${what} failed (${error.code}): ${error.message}`);
}

function createSessionStore() {
  let profiles = $state<ConnectionProfile[]>([]);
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
    flushSync(() => {
      profiles = outcome.value.profiles;
    });
  }

  /**
   * Resolves when the backend confirms the create. The list itself is maintained by the
   * `profile:created` subscription below — one writer, so an awaited create and a create made
   * elsewhere both land exactly once.
   */
  async function createProfile(profile: Partial<ConnectionProfile>): Promise<void> {
    const outcome = await tryRequest('profile:create', { profile }, {
      resultTypes: ['profile:created'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) reportFailure('profile:create', outcome.error);
  }

  async function updateProfile(id: string, profile: Partial<ConnectionProfile>): Promise<void> {
    const outcome = await tryRequest('profile:update', { id, profile }, {
      resultTypes: ['profile:updated'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) reportFailure('profile:update', outcome.error);
  }

  /**
   * Optimistic removal with a rollback tied to THIS delete. The previous version subscribed to
   * `profile:error` for five seconds and rolled back on anything that arrived — so an unrelated
   * failure resurrected a profile the user had deleted, and a delete that failed after the window
   * closed left the UI claiming success.
   */
  async function deleteProfile(id: string): Promise<void> {
    const previous = profiles;
    flushSync(() => {
      profiles = profiles.filter((p) => p.id !== id);
    });

    const outcome = await tryRequest('profile:delete', { id }, {
      resultTypes: ['profile:deleted'],
      errorTypes: PROFILE_ERROR
    });
    if (outcome.ok) return;

    reportFailure('profile:delete', outcome.error);
    flushSync(() => {
      profiles = previous;
    });
  }

  async function importSshConfig(): Promise<void> {
    const outcome = await tryRequest<ProfileListResultPayload>('profile:import-ssh', {}, {
      resultTypes: ['profile:list:result'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) return reportFailure('profile:import-ssh', outcome.error);
    flushSync(() => {
      profiles = outcome.value.profiles;
    });
  }

  /**
   * WSL enumeration shells out on the host and is routinely slow on a cold distro, which is why
   * this leans on the deadline-on-silence budget rather than a fixed one.
   */
  async function detectWslDistros(): Promise<string[]> {
    const outcome = await tryRequest<ProfileWslResultPayload>('profile:detect-wsl', {}, {
      resultTypes: ['profile:wsl:result'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) {
      reportFailure('profile:detect-wsl', outcome.error);
      return [];
    }
    return outcome.value.distros;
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
  async function connectProfile(id: string, desktopId?: string): Promise<void> {
    const targetDesktopId = desktopId ?? desktopStore.activeDesktopId;
    const outcome = await tryRequest('profile:connect', { id, desktopId: targetDesktopId }, {
      resultTypes: ['profile:connecting'],
      errorTypes: PROFILE_ERROR
    });
    if (!outcome.ok) reportFailure('profile:connect', outcome.error);
  }

  async function loadRecentConnections(limit?: number): Promise<void> {
    const outcome = await tryRequest<HistoryRecentResultPayload>(
      'history:recent',
      { limit: limit ?? 50 },
      { resultTypes: ['history:recent:result'], errorTypes: PROFILE_ERROR }
    );
    if (!outcome.ok) return reportFailure('history:recent', outcome.error);
    flushSync(() => {
      recentConnections = outcome.value.entries;
    });
  }

  async function clearHistory(): Promise<void> {
    const previous = recentConnections;
    flushSync(() => {
      recentConnections = [];
    });
    const outcome = await tryRequest('history:clear', {}, {
      resultTypes: ['history:cleared'],
      errorTypes: PROFILE_ERROR
    });
    if (outcome.ok) return;
    reportFailure('history:clear', outcome.error);
    flushSync(() => {
      recentConnections = previous;
    });
  }

  function initialize(): void {
    cleanup();

    // The list is maintained here and only here, so a profile created/updated/deleted by any
    // actor — this window own request, the control socket, another view — lands exactly once.
    unsubscribes.push(
      on<ProfileCreatedPayload>('profile:created', (payload) => {
        flushSync(() => {
          profiles = profiles.some((p) => p.id === payload.profile.id)
            ? profiles
            : [...profiles, payload.profile];
        });
      })
    );

    unsubscribes.push(
      on<ProfileUpdatedPayload>('profile:updated', (payload) => {
        flushSync(() => {
          profiles = profiles.map((p) => (p.id === payload.profile.id ? payload.profile : p));
        });
      })
    );

    unsubscribes.push(
      on<ProfileDeletedPayload>('profile:deleted', (payload) => {
        flushSync(() => {
          profiles = profiles.filter((p) => p.id !== payload.id);
        });
      })
    );

    unsubscribes.push(
      on<ProfileConnectingPayload>('profile:connecting', (payload) => {
        const targetDesktopId = payload.desktopId ?? desktopStore.activeDesktopId;
        if (!targetDesktopId) return;

        // The path the connection picker takes, and the one that produced the reported bug:
        // connecting a saved profile with no session key joined whatever runspace already
        // existed on that host, so a second tab on the same distro shared the first's cwd.
        // The process id is minted here so it can be both the session key and the process's
        // own id — the tab owns its runspace and reattaches to it after a reload.
        const profilePid = crypto.randomUUID();
        sessionManagerStore
          .createSessionManager(payload.transportKind, payload.host, undefined, profilePid)
          .then((result) => {
            desktopStore.createPowerShellProcess(targetDesktopId, result.sessionManagerId, profilePid);
          })
          .catch((error: unknown) => {
            console.error(
              `[profiles] session for '${payload.name}' could not be created:`,
              error instanceof Error ? error.message : error
            );
          });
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
    deleteProfile,
    importSshConfig,
    detectWslDistros,
    detectDockerContainers,
    connectProfile,
    loadRecentConnections,
    clearHistory,
    initialize,
    cleanup
  };
}

export const sessionStore = createSessionStore();
