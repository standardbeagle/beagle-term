/**
 * Asks the user cleared that only this window holds: a chat's prompt, a password dialog, a replace question, a wait the
 * window itself put on a terminal. No daemon knows them (each is answered in this window), so the window keeps what was
 * cleared, for as long as it lives: a page reload keeps it, a new window starts clean. Also what a daemon lists and has no
 * way to put away (a question in a plan, a terminal on no open desktop: `waitKey`); it stays open there. A terminal's own
 * ask is never here: its daemon decides that for every window (`ask-clear.ts`).
 *
 * A key names ONE ask (its request id, or a counter no other ask shares), so a new ask is never hidden by an old clear.
 */
import { SvelteSet } from 'svelte/reactivity';

const STORAGE = 'beagleterm-cleared-asks';
/** Oldest first out: a key this far back is an ask answered long ago. */
export const MAX_CLEARED_ASKS = 200;

function load(): string[] {
  try {
    const raw: unknown = JSON.parse(sessionStorage.getItem(STORAGE) ?? '[]');
    return Array.isArray(raw) ? raw.filter((k): k is string => typeof k === 'string').slice(-MAX_CLEARED_ASKS) : [];
  } catch {
    return [];
  }
}

function createClearedAsks() {
  const keys = new SvelteSet<string>(load());
  const save = () => {
    try {
      sessionStorage.setItem(STORAGE, JSON.stringify([...keys]));
    } catch {
      // No storage here: it stays as it is until the page goes.
    }
  };

  return {
    has(key: string): boolean {
      return keys.has(key);
    },
    clear(key: string) {
      if (keys.has(key)) return;
      keys.add(key);
      while (keys.size > MAX_CLEARED_ASKS) keys.delete(keys.values().next().value!);
      save();
    },
    /** Shows these again. */
    restore(these: readonly string[]) {
      for (const key of these) keys.delete(key);
      save();
    },
    /** Test reset. */
    reset() {
      keys.clear();
      try { sessionStorage.removeItem(STORAGE); } catch { /* none to clear */ }
    }
  };
}

export const clearedAsks = createClearedAsks();
