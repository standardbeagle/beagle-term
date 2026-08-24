import { flushSync } from 'svelte';
import { on, send } from './messages';
import { themeStore } from '$lib/theme/theme.svelte';
import { typographyStore } from '$lib/theme/typography.svelte';
import {
  DEFAULT_TYPOGRAPHY, clampFontSize, clampLineHeight, type Typography
} from '$lib/theme/typography';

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

const KEY_APPEARANCE = 'settings.appearance.mode';
const KEY_UI_FAMILY = 'settings.font.uiFamily';
const KEY_MONO_FAMILY = 'settings.font.monoFamily';
const KEY_UI_SIZE = 'settings.font.uiSize';
const KEY_TERM_SIZE = 'settings.font.terminalSize';
const KEY_TERM_LINE_HEIGHT = 'settings.font.terminalLineHeight';

const KEY_INPUT_POSITION = 'settings.inputPosition';
const KEY_PSBASHRC_MODE = 'settings.psbashrc.mode';
const KEY_PSBASHRC_PATH = 'settings.psbashrc.path';

const ALL_KEYS = [
  KEY_INPUT_POSITION, KEY_PSBASHRC_MODE, KEY_PSBASHRC_PATH,
  KEY_APPEARANCE, KEY_UI_FAMILY, KEY_MONO_FAMILY,
  KEY_UI_SIZE, KEY_TERM_SIZE, KEY_TERM_LINE_HEIGHT
] as const;

/** Parse a stored numeric preference, falling back rather than letting NaN reach the UI. */
function num(value: string | null, fallback: number): number {
  const n = Number(value);
  return Number.isFinite(n) ? n : fallback;
}

function createSettingsStore() {
  let inputPosition = $state<InputPosition>('bottom');
  /**
   * Appearance and typography are STORED here and APPLIED by themeStore/typographyStore.
   * One owner of the `ui:pref:*` channel, one owner of the DOM side — so a settings screen can
   * preview a font by calling the applier directly without writing anything, and a stored value
   * can be replayed at startup without the appliers knowing persistence exists.
   */
  let appearanceMode = $state<string>('system');
  let typography = $state<Typography>({ ...DEFAULT_TYPOGRAPHY });
  let psbashrcMode = $state<PsbashrcMode>('none');
  let psbashrcPath = $state('');

  let initialized = false;
  let loaded = $state(false);
  let unsub: (() => void) | null = null;

  /**
   * Apply a stored typography value WITHOUT persisting it. The load path must never write back:
   * `persist` is gated on `loaded`, but a stored value echoing straight out again is a write
   * loop waiting for the gate to open, and it would also stamp defaults over values that had not
   * arrived yet.
   */
  function applyTypography(patch: Partial<Typography>) {
    typography = { ...typography, ...patch };
    typographyStore.apply(typography);
  }

  function persist(key: string, value: string) {
    // Only write after the initial load, so we don't clobber the stored value with a
    // default before it has arrived.
    if (!loaded) return;
    send('ui:pref:set', { key, value });
  }

  return {
    get inputPosition() { return inputPosition; },
    get appearanceMode() { return appearanceMode; },
    get typography() { return typography; },
    get psbashrcMode() { return psbashrcMode; },
    get psbashrcPath() { return psbashrcPath; },
    /** True once stored values have been loaded from the backend. */
    get loaded() { return loaded; },

    /** Pick the colour scheme: 'system' to follow the OS, or a theme id to pin it. */
    setAppearanceMode(value: string) {
      appearanceMode = value;
      themeStore.setMode(value);
      persist(KEY_APPEARANCE, value);
    },

    /**
     * Change one or more typography fields. Applied immediately and then persisted, so the
     * Settings screen needs no separate "preview" path — what you see is already what is saved.
     */
    setTypography(patch: Partial<Typography>) {
      const next: Typography = {
        ...typography,
        ...patch,
        ...(patch.uiSize !== undefined ? { uiSize: clampFontSize(patch.uiSize) } : {}),
        ...(patch.terminalSize !== undefined ? { terminalSize: clampFontSize(patch.terminalSize) } : {}),
        ...(patch.terminalLineHeight !== undefined
          ? { terminalLineHeight: clampLineHeight(patch.terminalLineHeight) } : {})
      };
      typography = next;
      typographyStore.apply(next);
      if (patch.uiFamily !== undefined) persist(KEY_UI_FAMILY, next.uiFamily);
      if (patch.monoFamily !== undefined) persist(KEY_MONO_FAMILY, next.monoFamily);
      if (patch.uiSize !== undefined) persist(KEY_UI_SIZE, String(next.uiSize));
      if (patch.terminalSize !== undefined) persist(KEY_TERM_SIZE, String(next.terminalSize));
      if (patch.terminalLineHeight !== undefined) {
        persist(KEY_TERM_LINE_HEIGHT, String(next.terminalLineHeight));
      }
    },

    /** Back to the shipped defaults, appearance included. */
    resetAppearance() {
      this.setAppearanceMode('system');
      this.setTypography({ ...DEFAULT_TYPOGRAPHY });
    },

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
            case KEY_APPEARANCE:
              if (p.value) { appearanceMode = p.value; themeStore.setMode(p.value); }
              break;
            case KEY_UI_FAMILY:
              if (p.value) applyTypography({ uiFamily: p.value });
              break;
            case KEY_MONO_FAMILY:
              if (p.value) applyTypography({ monoFamily: p.value });
              break;
            case KEY_UI_SIZE:
              applyTypography({ uiSize: clampFontSize(num(p.value, DEFAULT_TYPOGRAPHY.uiSize)) });
              break;
            case KEY_TERM_SIZE:
              applyTypography({ terminalSize: clampFontSize(num(p.value, DEFAULT_TYPOGRAPHY.terminalSize)) });
              break;
            case KEY_TERM_LINE_HEIGHT:
              applyTypography({
                terminalLineHeight: clampLineHeight(num(p.value, DEFAULT_TYPOGRAPHY.terminalLineHeight))
              });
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
