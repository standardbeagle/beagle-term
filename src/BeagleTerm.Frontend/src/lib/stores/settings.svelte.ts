import { flushSync } from 'svelte';
import { on, send } from './messages';

/**
 * Global user settings — the backing state for the Settings screen.
 *
 * Persisted through the existing `ui:pref:*` key-value channel (SessionStore on the
 * backend), NOT browser localStorage (per the no-local-storage rule). This store is a
 * singleton: settings are app-global, not per-desktop, so it survives desktop switches.
 *
 * Designed to grow: add a key constant + a typed field + a getter/setter and it shows up
 * for any consumer. The Settings screen is just one such consumer.
 */

export type InputPosition = 'top' | 'bottom';

/**
 * Where the default `~/.psbashrc` comes from when you open a session on a machine that
 * does not have its own:
 * - `none`: do nothing (only the target machine's own ~/.psbashrc is used, if present).
 * - `home`: use the GUI host's own ~/.psbashrc as the default to apply.
 * - `path`: use the file at {@link psbashrcPath} on the GUI host.
 */
export type PsbashrcMode = 'none' | 'home' | 'path';

const KEY_INPUT_POSITION = 'settings.inputPosition';
const KEY_PSBASHRC_MODE = 'settings.psbashrc.mode';
const KEY_PSBASHRC_PATH = 'settings.psbashrc.path';

const ALL_KEYS = [KEY_INPUT_POSITION, KEY_PSBASHRC_MODE, KEY_PSBASHRC_PATH] as const;

function createSettingsStore() {
  let inputPosition = $state<InputPosition>('bottom');
  let psbashrcMode = $state<PsbashrcMode>('none');
  let psbashrcPath = $state('');

  let initialized = false;
  let loaded = $state(false);
  let unsub: (() => void) | null = null;

  function persist(key: string, value: string) {
    // Only write after the initial load, so we don't clobber the stored value with a
    // default before it has arrived.
    if (!loaded) return;
    send('ui:pref:set', { key, value });
  }

  return {
    get inputPosition() { return inputPosition; },
    get psbashrcMode() { return psbashrcMode; },
    get psbashrcPath() { return psbashrcPath; },
    /** True once stored values have been loaded from the backend. */
    get loaded() { return loaded; },

    setInputPosition(value: InputPosition) {
      inputPosition = value;
      persist(KEY_INPUT_POSITION, value);
    },
    setPsbashrcMode(value: PsbashrcMode) {
      psbashrcMode = value;
      persist(KEY_PSBASHRC_MODE, value);
    },
    setPsbashrcPath(value: string) {
      psbashrcPath = value;
      persist(KEY_PSBASHRC_PATH, value);
    },

    /** Subscribe to stored values and request them. Idempotent; call once from App. */
    initialize() {
      if (initialized) return;
      initialized = true;

      const received = new Set<string>();
      // This fires from a WebSocket on() callback, outside Svelte's event context, so $state
      // mutations must be wrapped in flushSync or the DOM (and the `loaded` gate that unblocks
      // persist) won't update until the next unrelated event. See .claude/rules/flush-sync.md.
      unsub = on<{ key: string; value: string | null }>('ui:pref:value', (p) => {
        if (!ALL_KEYS.includes(p.key as (typeof ALL_KEYS)[number])) return; // not one of ours
        flushSync(() => {
          switch (p.key) {
            case KEY_INPUT_POSITION:
              if (p.value === 'top' || p.value === 'bottom') inputPosition = p.value;
              break;
            case KEY_PSBASHRC_MODE:
              if (p.value === 'none' || p.value === 'home' || p.value === 'path') psbashrcMode = p.value;
              break;
            case KEY_PSBASHRC_PATH:
              if (p.value != null) psbashrcPath = p.value;
              break;
          }
          // Count every reply for one of our keys (even a null/invalid value counts as "answered")
          // so `loaded` flips once the backend has responded to each get and persist stops
          // dropping writes.
          received.add(p.key);
          if (received.size >= ALL_KEYS.length) loaded = true;
        });
      });

      for (const key of ALL_KEYS) send('ui:pref:get', { key });
    },

    cleanup() {
      unsub?.();
      unsub = null;
      initialized = false;
    },
  };
}

export const settingsStore = createSettingsStore();
