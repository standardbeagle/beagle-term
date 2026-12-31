import { flushSync } from 'svelte';
import { send, on } from '$lib/stores/messages';
import { onSessionManagerGone } from '$lib/stores/session-manager-gone';
import { notificationStore } from '$lib/stores/notifications.svelte';

export type ForwardPolicy = 'ask' | 'always' | 'never';

export interface ForwardEntry {
  sessionManagerId: string;
  host: string;
  remotePort: number;
  localPort?: number;
  protocol: string;
  processName?: string;
  serviceName?: string;
  policy: ForwardPolicy;
  active: boolean;
  remapped: boolean;
}

export interface ForwardPrompt {
  key: string;
  sessionManagerId: string;
  host: string;
  remotePort: number;
  serviceName?: string;
  processName?: string;
}

interface DetectedPayload {
  sessionManagerId: string;
  host: string;
  remotePort: number;
  protocol: string;
  processName?: string;
  serviceName?: string;
  policy: ForwardPolicy;
  active: boolean;
}

interface StartedPayload {
  sessionManagerId: string;
  host: string;
  remotePort: number;
  localPort: number;
  remapped: boolean;
  serviceName?: string;
}

interface ListResultPayload {
  sessionManagerId: string;
  host: string;
  forwards: Array<{
    remotePort: number;
    localPort?: number;
    protocol: string;
    processName?: string;
    serviceName?: string;
    policy: ForwardPolicy;
    active: boolean;
  }>;
}

// The well-known services a browser can open. A port with no well-known service is most often a dev
// server (3000, 5173), so it gets the "open in browser" affordance too.
const WEB_SERVICES = new Set(['HTTP', 'HTTP-Alt', 'HTTPS', 'HTTPS-Alt']);

function entryKey(sessionManagerId: string, remotePort: number): string {
  return `${sessionManagerId}:${remotePort}`;
}

function createPortForwardStore() {
  let entries = $state<Map<string, ForwardEntry>>(new Map());
  let prompts = $state<ForwardPrompt[]>([]);
  let unsubscribes: (() => void)[] = [];
  const watched = new Set<string>();

  function mutate(fn: () => void) {
    // on() callbacks fire outside Svelte's event loop; flush so the panel/toasts update now.
    flushSync(fn);
  }

  function upsert(next: Map<string, ForwardEntry>, e: ForwardEntry) {
    next.set(entryKey(e.sessionManagerId, e.remotePort), e);
  }

  function initialize(): void {
    cleanup();

    unsubscribes.push(
      on<DetectedPayload>('forward:detected', (p) => {
        mutate(() => {
          const next = new Map(entries);
          const key = entryKey(p.sessionManagerId, p.remotePort);
          const existing = next.get(key);
          upsert(next, {
            sessionManagerId: p.sessionManagerId,
            host: p.host,
            remotePort: p.remotePort,
            localPort: existing?.localPort,
            protocol: p.protocol,
            processName: p.processName,
            serviceName: p.serviceName,
            policy: p.policy,
            active: p.active || (existing?.active ?? false),
            remapped: existing?.remapped ?? false
          });
          entries = next;

          // Only prompt when there's no remembered decision. Always/Never are silent.
          if (p.policy === 'ask' && !prompts.some((q) => q.key === key)) {
            prompts = [
              ...prompts,
              {
                key,
                sessionManagerId: p.sessionManagerId,
                host: p.host,
                remotePort: p.remotePort,
                serviceName: p.serviceName,
                processName: p.processName
              }
            ];
          }
        });
      })
    );

    unsubscribes.push(
      on<{ sessionManagerId: string; remotePort: number }>('forward:removed', (p) => {
        mutate(() => {
          const key = entryKey(p.sessionManagerId, p.remotePort);
          const next = new Map(entries);
          next.delete(key);
          entries = next;
          prompts = prompts.filter((q) => q.key !== key);
        });
      })
    );

    unsubscribes.push(
      on<StartedPayload>('forward:started', (p) => {
        mutate(() => {
          const key = entryKey(p.sessionManagerId, p.remotePort);
          const next = new Map(entries);
          const existing = next.get(key);
          upsert(next, {
            sessionManagerId: p.sessionManagerId,
            host: p.host,
            remotePort: p.remotePort,
            localPort: p.localPort,
            protocol: existing?.protocol ?? 'tcp',
            processName: existing?.processName,
            serviceName: p.serviceName ?? existing?.serviceName,
            policy: existing?.policy ?? 'ask',
            active: true,
            remapped: p.remapped
          });
          entries = next;
          prompts = prompts.filter((q) => q.key !== key);
        });
      })
    );

    unsubscribes.push(
      on<{ sessionManagerId: string; remotePort: number }>('forward:stopped', (p) => {
        mutate(() => {
          const key = entryKey(p.sessionManagerId, p.remotePort);
          const next = new Map(entries);
          const existing = next.get(key);
          if (existing) {
            upsert(next, { ...existing, active: false, localPort: undefined, remapped: false });
            entries = next;
          }
        });
      })
    );

    unsubscribes.push(
      on<ListResultPayload>('forward:list:result', (p) => {
        mutate(() => {
          const next = new Map(entries);
          // Drop stale entries for this session, then repopulate from the snapshot.
          for (const key of [...next.keys()]) {
            if (next.get(key)?.sessionManagerId === p.sessionManagerId) next.delete(key);
          }
          for (const f of p.forwards) {
            upsert(next, {
              sessionManagerId: p.sessionManagerId,
              host: p.host,
              remotePort: f.remotePort,
              localPort: f.localPort,
              protocol: f.protocol,
              processName: f.processName,
              serviceName: f.serviceName,
              policy: f.policy,
              active: f.active,
              remapped: f.localPort !== undefined && f.localPort !== f.remotePort
            });
          }
          entries = next;
        });
      })
    );

    unsubscribes.push(
      // A refused forward (the local port would not bind, the connection cannot forward) used to
      // reach the console only, so the user saw a port they had allowed simply never open.
      on<{ sessionManagerId: string; remotePort?: number; error: string }>('forward:error', (p) => {
        const what = p.remotePort !== undefined ? `Port ${p.remotePort} could not be forwarded` : 'Port forwarding is unavailable';
        notificationStore.showToast('Port forward refused', `${what}: ${p.error}`, 'warning', {
          groupKey: `forward:error:${p.sessionManagerId}:${p.remotePort ?? ''}`,
          origin: { sessionManagerId: p.sessionManagerId }
        });
      })
    );

    // New connections start watching automatically; the backend ignores non-SSH ones.
    unsubscribes.push(
      on<{ sessionManagerId: string }>('sm:connected', (p) => {
        if (p.sessionManagerId) ensureWatching(p.sessionManagerId);
      })
    );

    // ...and a closed one stops. Its ports are on a host this session no longer reaches.
    unsubscribes.push(
      onSessionManagerGone(stopWatching),
      // A replaced daemon's session is as gone: the new one is watched under its own id.
      on<{ sessionManagerId?: string }>('sm:retired', (p) => {
        if (p?.sessionManagerId) stopWatching(p.sessionManagerId);
      })
    );
  }

  /**
   * Ends the watch for a session manager that has gone and forgets what it reported. Without
   * this a watch lasted until the app closed: every session ever connected stayed in `watched`,
   * its ports and prompts stayed listed under an id nothing could act on, and the backend kept
   * addressing notifications to it.
   */
  function stopWatching(sessionManagerId: string): void {
    if (watched.delete(sessionManagerId)) send('forward:unwatch', { sessionManagerId });
    // Mutate, then flush bare: flushSync(fn) does not call fn under vitest (flush-sync rule).
    const next = new Map(entries);
    for (const [key, entry] of next) {
      if (entry.sessionManagerId === sessionManagerId) next.delete(key);
    }
    entries = next;
    prompts = prompts.filter((q) => q.sessionManagerId !== sessionManagerId);
    flushSync();
  }

  /** Idempotently asks the backend to watch a session's remote listeners. */
  function ensureWatching(sessionManagerId: string): void {
    if (watched.has(sessionManagerId)) return;
    watched.add(sessionManagerId);
    send('forward:watch', { sessionManagerId });
  }

  function startForward(sessionManagerId: string, remotePort: number): void {
    send('forward:start', { sessionManagerId, remotePort });
    dismissPrompt(entryKey(sessionManagerId, remotePort));
  }

  function stopForward(sessionManagerId: string, remotePort: number): void {
    send('forward:stop', { sessionManagerId, remotePort });
  }

  function setPolicy(sessionManagerId: string, remotePort: number, policy: ForwardPolicy): void {
    send('forward:policy:set', { sessionManagerId, remotePort, policy });
    mutate(() => {
      const key = entryKey(sessionManagerId, remotePort);
      const existing = entries.get(key);
      if (existing) {
        const next = new Map(entries);
        next.set(key, { ...existing, policy });
        entries = next;
      }
      prompts = prompts.filter((q) => q.key !== key);
    });
  }

  function dismissPrompt(key: string): void {
    mutate(() => {
      prompts = prompts.filter((q) => q.key !== key);
    });
  }

  function refresh(sessionManagerId: string): void {
    ensureWatching(sessionManagerId);
    send('forward:list', { sessionManagerId });
  }

  function cleanup(): void {
    for (const unsub of unsubscribes) unsub();
    unsubscribes = [];
    entries = new Map();
    prompts = [];
    watched.clear();
  }

  function localUrl(entry: ForwardEntry): string | null {
    if (entry.localPort === undefined) return null;
    const scheme = entry.serviceName === 'HTTPS' || entry.serviceName === 'HTTPS-Alt' ? 'https' : 'http';
    return `${scheme}://localhost:${entry.localPort}`;
  }

  function isWeb(entry: ForwardEntry): boolean {
    return !entry.serviceName || WEB_SERVICES.has(entry.serviceName);
  }

  return {
    get forwards(): ForwardEntry[] {
      return [...entries.values()].sort((a, b) => a.remotePort - b.remotePort);
    },
    get prompts() {
      return prompts;
    },
    get activeCount(): number {
      let n = 0;
      for (const e of entries.values()) if (e.active) n++;
      return n;
    },
    forwardsForSession(sessionManagerId: string): ForwardEntry[] {
      return [...entries.values()]
        .filter((e) => e.sessionManagerId === sessionManagerId)
        .sort((a, b) => a.remotePort - b.remotePort);
    },
    /**
     * Undecided detections for one session. Ports belong to the session that opened them, so the
     * drawer that offers to forward one must be the drawer of that session's desktop — a prompt
     * answered from another desktop would forward a port the user cannot see.
     */
    promptsForSession(sessionManagerId: string): ForwardPrompt[] {
      return prompts
        .filter((p) => p.sessionManagerId === sessionManagerId)
        .sort((a, b) => a.remotePort - b.remotePort);
    },
    activeCountForSession(sessionManagerId: string): number {
      let n = 0;
      for (const e of entries.values()) if (e.sessionManagerId === sessionManagerId && e.active) n++;
      return n;
    },
    /** Undecided detections belonging to any OTHER session — drives the "elsewhere" hint. */
    promptCountExcept(sessionManagerId: string | undefined): number {
      return prompts.filter((p) => p.sessionManagerId !== sessionManagerId).length;
    },
    initialize,
    cleanup,
    ensureWatching,
    stopWatching,
    refresh,
    startForward,
    stopForward,
    setPolicy,
    dismissPrompt,
    localUrl,
    isWeb
  };
}

export const portForwardStore = createPortForwardStore();
