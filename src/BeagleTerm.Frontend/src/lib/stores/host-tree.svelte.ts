/**
 * Which machines the user opened or closed in the host tree, per place (`dock` / `panel`) — a UI preference,
 * persisted through the backend `ui:pref` channel (never localStorage) as ONE key holding a JSON map, since the
 * set of machines is open-ended. Only what the user chose is held; a machine nobody touched takes the place's
 * default (host-rows.ts `treeOpenByDefault`).
 *
 * Writes wait for the stored map to answer, so a default can never overwrite it; a choice made before then
 * is kept and merged over what arrives, then written.
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';

export const HOST_TREE_PREF_KEY = 'hostTree.open';
/** Machines remembered at most: the oldest choices go first. */
const MAX_REMEMBERED = 200;

export type HostTreePlace = 'dock' | 'panel';

function createHostTreeStore() {
  /** Insertion order is the order of choice, oldest first. Replaced whole on change, so readers re-run. */
  let chosen = $state<Record<string, boolean>>({});
  let loading: Promise<void> | null = null;
  let loaded = false;

  const keyOf = (place: HostTreePlace, machine: string) => `${place}:${machine}`;

  function load(): void {
    if (loading) return;
    const controller = new AbortController();
    loading = loadUiPrefs([HOST_TREE_PREF_KEY], (_key, value) => {
      try {
        const stored = value ? (JSON.parse(value) as Record<string, unknown>) : {};
        const merged: Record<string, boolean> = {};
        for (const [k, v] of Object.entries(stored)) if (typeof v === 'boolean' && !(k in chosen)) merged[k] = v;
        chosen = { ...merged, ...chosen };
      } catch { /* an unreadable stored map is the same as none */ }
    }, { signal: controller.signal, label: 'host-tree' }).then((complete) => {
      // Not answered: nothing is written over a map nobody read, and the next look asks again.
      loaded = complete;
      if (!complete) loading = null;
      flushSync();
    });
  }

  function persist(): void {
    if (!loaded) {
      void loading?.then(persist);
      return;
    }
    const entries = Object.entries(chosen).slice(-MAX_REMEMBERED);
    send('ui:pref:set', { key: HOST_TREE_PREF_KEY, value: JSON.stringify(Object.fromEntries(entries)) });
  }

  return {
    /** The user's choice for this machine here, or undefined when they never made one. Reactive. */
    choice(place: HostTreePlace, machine: string): boolean | undefined {
      load();
      return chosen[keyOf(place, machine)];
    },
    set(place: HostTreePlace, machine: string, open: boolean): void {
      load();
      const k = keyOf(place, machine);
      const rest = { ...chosen };
      delete rest[k]; // re-insert so it counts as the newest choice
      chosen = { ...rest, [k]: open };
      persist();
    },
    /** Tests: forget everything without persisting. */
    resetForTests(): void {
      chosen = {};
      loading = null;
      loaded = false;
    }
  };
}

export const hostTreeStore = createHostTreeStore();
