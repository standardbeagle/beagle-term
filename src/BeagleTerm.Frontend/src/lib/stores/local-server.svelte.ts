/**
 * Whether this computer's session server answers (`connection:localServer`). A server that hangs keeps its socket open, so
 * nothing else in the window notices: every terminal and command just stops. The backend asks it every few seconds and
 * says after about 30 s without an answer; `LocalServerBar.svelte` shows that, with "Restart it". Never restarted without
 * the press: a computer short of memory looks the same, and a restart ends PowerShell sessions and agents.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';

interface LocalServerWire {
  notAnswering?: boolean;
  keepsTerminals?: boolean;
}

function createLocalServerStore() {
  let notAnswering = $state(false);
  let keepsTerminals = $state(false);
  let restarting = $state(false);
  let error = $state<string | null>(null);

  function set(p: LocalServerWire | undefined) {
    notAnswering = p?.notAnswering === true;
    keepsTerminals = p?.keepsTerminals === true;
    if (!notAnswering) error = null;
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
      return () => unsubs.forEach((u) => u());
    },

    async restart(): Promise<void> {
      if (restarting) return;
      restarting = true;
      error = null;
      flushSync();
      const r = await tryRequest<{ restarted?: boolean; message?: string | null }>('connection:restartLocalServer', {});
      restarting = false;
      // Restarted: the bar goes when the backend says so, and connection state says the rest.
      error = !r.ok ? r.error.message : r.value?.restarted ? null : (r.value?.message ?? null);
      flushSync();
    },

    get notAnswering() { return notAnswering; },
    get keepsTerminals() { return keepsTerminals; },
    get restarting() { return restarting; },
    get error() { return error; }
  };
}

export const localServer = createLocalServerStore();
