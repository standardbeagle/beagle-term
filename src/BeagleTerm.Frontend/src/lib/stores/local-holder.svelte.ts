/**
 * The local session server's socket is held by a daemon this window will not use (`connection:localHolder`).
 *
 * An install over ssh once started the web host add-on in session 0, elevated, and it started the local daemon there.
 * The window then could neither use it (every terminal would have run elevated, out of the user's session) nor replace
 * it, and sat at "Loading desktops…" while its log repeated "Lost the spawn race" every 13 seconds. The backend now
 * classifies the holder (LocalDaemonHolderPolicy) and says so once; this store holds what it said, and
 * `LocalHolderBar.svelte` shows it with the one way out — "Stop it and start fresh" (`connection:stopLocalHolder`): a
 * graceful `server.shutdown` over the socket, a kill if that fails, then the window's own daemon. A reload follows,
 * because the desktops the window could not restore are restored by a fresh start, not patched in.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';

export interface LocalHolder {
  pid: number | null;
  sessionId: number | null;
  elevated: 'yes' | 'no' | 'unknown';
  ownSessionId: number | null;
  ownElevated: boolean;
}

/** Parses the backend's payload; null for `held: false` or anything malformed. */
export function parseLocalHolder(raw: unknown): LocalHolder | null {
  if (!raw || typeof raw !== 'object') return null;
  const p = raw as Record<string, unknown>;
  if (p.held !== true) return null;
  const num = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) ? v : null);
  const elevated = p.elevated === 'yes' || p.elevated === 'no' ? p.elevated : 'unknown';
  return {
    pid: num(p.pid),
    sessionId: num(p.sessionId),
    elevated,
    ownSessionId: num(p.ownSessionId),
    ownElevated: p.ownElevated === true
  };
}

/** The banner's sentence: which process, where, and why this window will not use it. */
export function describeLocalHolder(h: LocalHolder): string {
  const who = h.pid !== null ? `pid ${h.pid}` : 'a process BeagleTerm cannot identify';
  const where =
    h.sessionId === null
      ? ''
      : h.sessionId === 0
        ? ', in session 0 (no desktop — started by a service, a scheduled task or an ssh login)'
        : h.ownSessionId !== null && h.sessionId !== h.ownSessionId
          ? `, in another Windows session (${h.sessionId})`
          : `, session ${h.sessionId}`;
  const why =
    h.elevated === 'yes'
      ? 'It runs as administrator, so this window will not use it.'
      : h.pid === null
        ? 'This window cannot reach it.'
        : 'It runs as administrator or as another user, so this window cannot use it.';
  return `Another BeagleTerm session server holds this computer's sessions (${who}${where}). ${why}`;
}

function createLocalHolderStore() {
  let holder = $state<LocalHolder | null>(null);
  let stopping = $state(false);
  let error = $state<string | null>(null);
  let unsubs: Array<() => void> = [];

  function set(next: LocalHolder | null) {
    holder = next;
    if (!next) error = null;
    flushSync();
  }

  async function load() {
    const r = await tryRequest<unknown>('connection:getLocalHolder', {});
    if (r.ok) set(parseLocalHolder(r.value));
  }

  return {
    initialize(): () => void {
      for (const u of unsubs) u();
      unsubs = [
        on<unknown>('connection:localHolder', (p) => set(parseLocalHolder(p))),
        onConnectionChange((change) => {
          if (change.status === 'connected' && change.reconnected) void load();
        })
      ];
      // The backend may have raised it before this page subscribed: ask.
      void load();
      return () => {
        for (const u of unsubs) u();
        unsubs = [];
      };
    },

    /** "Stop it and start fresh". Resolves true when the window now has its own session server. */
    async stopAndStartFresh(reload: () => void = () => location.reload()): Promise<boolean> {
      const h = holder;
      if (!h || stopping) return false;
      stopping = true;
      error = null;
      flushSync();
      const r = await tryRequest<{ stopped?: boolean; connected?: boolean; message?: string }>(
        'connection:stopLocalHolder',
        { pid: h.pid }
      );
      stopping = false;
      if (r.ok && r.value?.stopped && r.value?.connected) {
        holder = null;
        flushSync();
        // The desktops this window failed to restore come back through a fresh start of the page.
        reload();
        return true;
      }
      error = r.ok ? (r.value?.message ?? 'It did not stop.') : r.error.message;
      flushSync();
      return false;
    },

    get holder(): LocalHolder | null {
      return holder;
    },
    get stopping(): boolean {
      return stopping;
    },
    get error(): string | null {
      return error;
    },

    /** Tests only. */
    reset(): void {
      holder = null;
      stopping = false;
      error = null;
    }
  };
}

export const localHolder = createLocalHolderStore();
