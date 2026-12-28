/**
 * The status-bar commands the user configures in Settings → Add-ons (docs/features/status-items.md). Kept in the
 * settings the app already persists — the backend `ui:pref` channel, one key holding the JSON list — so they survive a
 * reload. The window only KEEPS them: each host's daemon runs its own (`status:configure`, sent by the status-items
 * store once the stored list has answered, so a reload never tells a host "none" for a moment).
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { LIST_NOT_LOADED, loadUiPrefs } from './ui-prefs';
import { parseStatusCommands, type StatusCommandSetting } from '$lib/utils/status-items';

export const STATUS_COMMANDS_PREF_KEY = 'statusBar.commands';
/** The settings table holds short values; a list past this is refused, not cut. */
export const MAX_STATUS_COMMANDS_JSON = 16 * 1024;

function createStatusCommandsStore() {
  let list = $state<StatusCommandSetting[]>([]);
  let loading: Promise<void> | null = null;
  let loaded = $state(false);
  let tellAnswered = () => {};
  let answered = new Promise<void>((resolve) => { tellAnswered = resolve; });

  function load(): Promise<void> {
    if (loading) return loading;
    const controller = new AbortController();
    loading = loadUiPrefs([STATUS_COMMANDS_PREF_KEY], (_key, value) => {
      if (value) list = parseStatusCommands(value);
    }, { signal: controller.signal, label: 'status-commands' }).then((complete) => {
      // Not answered: the list on screen is no list, so nothing is saved or sent from it, and the next look asks again.
      loaded = complete;
      if (complete) tellAnswered();
      else loading = null;
      flushSync();
    });
    return loading;
  }

  function persist(): void {
    send('ui:pref:set', { key: STATUS_COMMANDS_PREF_KEY, value: JSON.stringify(list) });
  }

  return {
    /** The configured commands. Reactive. */
    get list(): StatusCommandSetting[] { void load(); return list; },
    /** The stored list has answered: until then nothing is sent to any host, and nothing can be saved. Reactive. */
    get loaded(): boolean { void load(); return loaded; },
    /** Resolves once the stored list has answered, however many tries that takes. */
    whenLoaded: (): Promise<void> => { void load(); return answered; },
    /**
     * Saves the whole list. Why it was not (and nothing changed), or null: too long to keep, or the stored list has not
     * answered, so that `next` was made without it and would replace it.
     */
    save(next: readonly StatusCommandSetting[]): string | null {
      void load();
      if (!loaded) return LIST_NOT_LOADED;
      if (JSON.stringify(next).length > MAX_STATUS_COMMANDS_JSON) return 'The list is too long to save.';
      list = [...next];
      persist();
      flushSync();
      return null;
    },
    /** Tests: forget everything without persisting. */
    resetForTests(): void {
      list = [];
      loading = null;
      loaded = false;
      answered = new Promise<void>((resolve) => { tellAnswered = resolve; });
    }
  };
}

export const statusCommands = createStatusCommandsStore();
