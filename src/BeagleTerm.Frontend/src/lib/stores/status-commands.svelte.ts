/**
 * The status-bar commands the user configures in Settings → Status bar (docs/features/status-items.md). Kept in the
 * settings the app already persists — the backend `ui:pref` channel, one key holding the JSON list — so they survive a
 * reload. The window only KEEPS them: each host's daemon runs its own (`status:configure`, sent by the status-items
 * store once the stored list has answered, so a reload never tells a host "none" for a moment).
 */
import { flushSync } from 'svelte';
import { send } from './messages';
import { loadUiPrefs } from './ui-prefs';
import { parseStatusCommands, type StatusCommandSetting } from '$lib/utils/status-items';

export const STATUS_COMMANDS_PREF_KEY = 'statusBar.commands';
/** The settings table holds short values; a list past this is refused, not cut. */
export const MAX_STATUS_COMMANDS_JSON = 16 * 1024;

function createStatusCommandsStore() {
  let list = $state<StatusCommandSetting[]>([]);
  let loading: Promise<void> | null = null;
  let loaded = $state(false);
  /** Changed before the stored list answered: that list wins over it. */
  let changedEarly = false;

  function load(): Promise<void> {
    if (loading) return loading;
    const controller = new AbortController();
    loading = loadUiPrefs([STATUS_COMMANDS_PREF_KEY], (_key, value) => {
      if (!changedEarly && value) list = parseStatusCommands(value);
    }, { signal: controller.signal, label: 'status-commands' }).then(() => {
      loaded = true;
      if (changedEarly) persist();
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
    /** The stored list has answered (or failed): until then nothing is sent to any host. Reactive. */
    get loaded(): boolean { void load(); return loaded; },
    /** Resolves once the stored list has answered. */
    whenLoaded: (): Promise<void> => load(),
    /** False (and nothing changes) when the list is too long to keep. */
    save(next: readonly StatusCommandSetting[]): boolean {
      void load();
      if (JSON.stringify(next).length > MAX_STATUS_COMMANDS_JSON) return false;
      list = [...next];
      if (loaded) persist();
      else changedEarly = true;
      flushSync();
      return true;
    },
    /** Tests: forget everything without persisting. */
    resetForTests(): void {
      list = [];
      loading = null;
      loaded = false;
      changedEarly = false;
    }
  };
}

export const statusCommands = createStatusCommandsStore();
