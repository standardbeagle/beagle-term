/**
 * This computer's session server while it is being started (`connection:localServer`): for how long, and "Restart it". The
 * window never ends a slow one by itself, because it may hold the terminals of one that crashed; `LocalServerBar.svelte`
 * shows how long it has taken and leaves the decision to the user.
 *
 * And while it is there and does not answer: a server that hangs keeps its socket open, so nothing else in the window
 * notices and every terminal and command just stops. The backend asks it every few seconds and says so after about 30 s.
 * Never restarted without the press: a computer short of memory looks the same, and a restart ends PowerShell sessions
 * and agents.
 *
 * And what stops it from starting, in the server's own words (`problem`), which the user can clear.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';

interface LocalServerWire {
  startingMs?: number | null;
  notAnswering?: boolean;
  keepsTerminals?: boolean;
  /** What stops it, a sentence for the user (its database is held, its folder or disk refuses writes). */
  problem?: string | null;
}

function createLocalServerStore() {
  let startedAt = $state<number | null>(null);
  let now = $state(0);
  let notAnswering = $state(false);
  let keepsTerminals = $state(false);
  let problem = $state<string | null>(null);
  let restarting = $state(false);
  let error = $state<string | null>(null);
  let clock: ReturnType<typeof setInterval> | undefined;

  function set(p: LocalServerWire | undefined) {
    now = Date.now();
    startedAt = typeof p?.startingMs === 'number' ? now - p.startingMs : null;
    keepsTerminals = p?.keepsTerminals === true;
    notAnswering = p?.notAnswering === true;
    problem = p?.problem || null;
    if (startedAt === null && !notAnswering) error = null;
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
    get notAnswering() { return notAnswering; },
    /** What stops it. While `startingMs` is set it goes on by itself once that is cleared. */
    get problem() { return problem; },
    get keepsTerminals() { return keepsTerminals; },
    get restarting() { return restarting; },
    get error() { return error; }
  };
}

export const localServer = createLocalServerStore();
