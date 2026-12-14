/**
 * This computer's session server while it is being started (`connection:localServer`): for how long, and "Restart it". The
 * window never ends a slow one by itself, because it may hold the terminals of one that crashed; `LocalServerBar.svelte`
 * shows how long it has taken and leaves the decision to the user.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';

interface LocalServerWire {
  startingMs?: number | null;
  keepsTerminals?: boolean;
}

function createLocalServerStore() {
  let startedAt = $state<number | null>(null);
  let now = $state(0);
  let keepsTerminals = $state(false);
  let restarting = $state(false);
  let error = $state<string | null>(null);
  let clock: ReturnType<typeof setInterval> | undefined;

  function set(p: LocalServerWire | undefined) {
    now = Date.now();
    startedAt = typeof p?.startingMs === 'number' ? now - p.startingMs : null;
    keepsTerminals = p?.keepsTerminals === true;
    if (startedAt === null) error = null;
    clearInterval(clock);
    if (startedAt !== null) clock = setInterval(() => { now = Date.now(); flushSync(); }, 1_000);
    flushSync();
  }

  async function load() {
    const r = await tryRequest<LocalServerWire>('connection:getLocalServer', {});
    if (r.ok) set(r.value);
  }

  return {
    initialize(): () => void {
      const unsubs = [
        on<LocalServerWire>('connection:localServer', set),
        onConnectionChange((change) => {
          if (change.status === 'connected' && change.reconnected) void load();
        })
      ];
      // It may have been said before this page subscribed: ask.
      void load();
      return () => {
        clearInterval(clock);
        unsubs.forEach((u) => u());
      };
    },

    async restart(): Promise<void> {
      if (restarting) return;
      restarting = true;
      error = null;
      flushSync();
      const r = await tryRequest<{ restarted?: boolean; message?: string | null }>('connection:restartLocalServer', {});
      restarting = false;
      // Restarted: the next start is announced as this one was.
      error = !r.ok ? r.error.message : r.value?.restarted ? null : (r.value?.message ?? null);
      flushSync();
    },

    /** How long the server has been starting, or null when none is. */
    get startingMs() { return startedAt === null ? null : Math.max(0, now - startedAt); },
    get keepsTerminals() { return keepsTerminals; },
    get restarting() { return restarting; },
    get error() { return error; }
  };
}

export const localServer = createLocalServerStore();
