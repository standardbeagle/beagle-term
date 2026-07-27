import { flushSync } from 'svelte';
import { send, on } from '$lib/stores/messages';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type {
  ConnectionProfile,
  ConnectionHistoryEntry,
  ProfileListResultPayload,
  ProfileCreatedPayload,
  ProfileUpdatedPayload,
  ProfileDeletedPayload,
  ProfileErrorPayload,
  ProfileConnectingPayload,
  ProfileWslResultPayload,
  ProfileDockerResultPayload,
  HistoryRecentResultPayload
} from '$lib/types';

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

  function loadProfiles(): void {
    send('profile:list', {});
  }

  function createProfile(profile: Partial<ConnectionProfile>): void {
    send('profile:create', { profile });
  }

  function updateProfile(id: string, profile: Partial<ConnectionProfile>): void {
    send('profile:update', { id, profile });
  }

  function deleteProfile(id: string): void {
    // Optimistic removal
    const previous = profiles;
    flushSync(() => {
      profiles = profiles.filter((p) => p.id !== id);
    });

    send('profile:delete', { id });

    // Rollback handler registered once per delete; if error arrives we restore.
    const unsub = on<ProfileErrorPayload>('profile:error', () => {
      unsub();
      flushSync(() => {
        profiles = previous;
      });
    });

    // Auto-cleanup the rollback listener after 5 seconds (success path)
    setTimeout(() => unsub(), 5000);
  }

  function importSshConfig(): void {
    send('profile:import-ssh', {});
  }

  function detectWslDistros(): Promise<string[]> {
    return new Promise((resolve) => {
      const unsub = on<ProfileWslResultPayload>('profile:wsl:result', (payload) => {
        unsub();
        resolve(payload.distros);
      });
      send('profile:detect-wsl', {});
    });
  }

  function detectDockerContainers(): Promise<string[]> {
    return new Promise((resolve) => {
      const unsub = on<ProfileDockerResultPayload>('profile:docker:result', (payload) => {
        unsub();
        resolve(payload.containers);
      });
      send('profile:detect-docker', {});
    });
  }

  function connectProfile(id: string, desktopId?: string): void {
    const targetDesktopId = desktopId ?? desktopStore.activeDesktopId;
    send('profile:connect', { id, desktopId: targetDesktopId });
  }

  function loadRecentConnections(limit?: number): void {
    send('history:recent', { limit: limit ?? 50 });
  }

  function clearHistory(): void {
    flushSync(() => {
      recentConnections = [];
    });
    send('history:clear', {});
  }

  function initialize(): void {
    cleanup();

    unsubscribes.push(
      on<ProfileListResultPayload>('profile:list:result', (payload) => {
        flushSync(() => {
          profiles = payload.profiles;
        });
      })
    );

    unsubscribes.push(
      on<ProfileCreatedPayload>('profile:created', (payload) => {
        flushSync(() => {
          profiles = [...profiles, payload.profile];
        });
      })
    );

    unsubscribes.push(
      on<ProfileUpdatedPayload>('profile:updated', (payload) => {
        flushSync(() => {
          profiles = profiles.map((p) =>
            p.id === payload.profile.id ? payload.profile : p
          );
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

        sessionManagerStore.createSessionManager(payload.transportKind, payload.host).then((result) => {
          desktopStore.createPowerShellProcess(targetDesktopId, result.sessionManagerId);
        });
      })
    );

    unsubscribes.push(
      on<HistoryRecentResultPayload>('history:recent:result', (payload) => {
        flushSync(() => {
          recentConnections = payload.entries;
        });
      })
    );

    // Load initial data
    loadProfiles();
    loadRecentConnections();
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
