/**
 * Contributed preferences — the state half. See `$lib/preferences/schema.ts` for the model.
 *
 * A feature contributes a setting next to its own code and reads it through the returned handle:
 *
 *   export const defaultView = contributePreference({
 *     id: 'fileListing.defaultView', section: 'File listing (ls)', title: 'Default view',
 *     description: '…', type: 'enum', default: 'last', values: [{ value: 'last' }, …]
 *   });
 *   defaultView.value;            // typed, reactive, always valid for the schema
 *   defaultView.set('grid');      // validated, persisted
 *
 * Every contribution appears in Settings → "Commands & widgets" without further wiring.
 *
 * Persistence is the backend `ui:pref:*` key-value channel (never localStorage), one key per
 * setting: `pref.<id>`, JSON-encoded, `''` meaning "not set" (the channel has no delete). Only a
 * value that differs from the default is held; setting a value equal to the default is a reset,
 * so "modified" always means "differs from the default", as in VS Code.
 *
 * The load gate is per setting: nothing is written for a setting until its stored value has
 * answered (or failed), so a default can never overwrite a stored value whose reply is still in
 * flight. A change made before then wins over the stored value and is written when the gate opens.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { send } from '$lib/stores/messages';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import {
  decodePreference, encodePreference, validatePreference,
  type PreferenceSchema, type PreferenceValue, type PreferenceValueOf
} from '$lib/preferences/schema';

export const PREFERENCE_KEY_PREFIX = 'pref.';

export function preferenceStorageKey(id: string): string {
  return PREFERENCE_KEY_PREFIX + id;
}

/** A contributed setting, as its owner sees it. */
export interface Preference<T> {
  readonly id: string;
  readonly schema: PreferenceSchema;
  /** The current value: the user's, else the default. Reactive. */
  readonly value: T;
  /** Differs from the default. Reactive. */
  readonly modified: boolean;
  /** False (and nothing changes) when the value is not valid for the schema. */
  set(value: T): boolean;
  reset(): void;
}

type LoadState = 'loading' | 'loaded';

export function createPreferenceStore() {
  /** Every contribution, in contribution order — what the Settings screen lists. */
  let schemas = $state.raw<PreferenceSchema[]>([]);
  const byId = new Map<string, PreferenceSchema>();
  /** Only values that differ from the default. */
  const values = new SvelteMap<string, PreferenceValue>();
  const loads = new Map<string, LoadState>();
  /** Changed before the stored value answered: `undefined` is a reset. Written once loaded. */
  const pending = new Map<string, PreferenceValue | undefined>();
  /** Whose stored value did answer: a failed read is `loaded` too. */
  const read = new Set<string>();
  let lifetime: AbortController | null = null;

  function write(id: string, value: PreferenceValue | undefined): void {
    if (loads.get(id) !== 'loaded') {
      pending.set(id, value);
      return;
    }
    send('ui:pref:set', { key: preferenceStorageKey(id), value: value === undefined ? '' : encodePreference(value) });
  }

  function loadOne(id: string): void {
    if (!lifetime || loads.has(id)) return;
    loads.set(id, 'loading');
    const signal = lifetime.signal;
    void loadUiPrefs([preferenceStorageKey(id)], (_key, raw) => {
      const schema = byId.get(id);
      // The user changed it while the reply was in flight: theirs wins.
      if (!schema || pending.has(id)) return;
      const stored = decodePreference(schema, raw);
      if (stored === undefined || stored === schema.default) values.delete(id);
      else values.set(id, stored);
      flushSync();
    }, { signal, label: 'preferences' }).then((complete) => {
      if (signal.aborted) return;
      if (complete) read.add(id);
      // A failed read settles too, with the default: one lost reply must not silence every later
      // write for the rest of the session (settings.svelte.ts learned this the hard way).
      loads.set(id, 'loaded');
      if (pending.has(id)) {
        const value = pending.get(id);
        pending.delete(id);
        write(id, value);
      }
    });
  }

  function get(id: string): PreferenceValue | undefined {
    const schema = byId.get(id);
    if (!schema) return undefined;
    return values.has(id) ? values.get(id) : schema.default;
  }

  function reset(id: string): void {
    if (!byId.has(id)) return;
    values.delete(id);
    flushSync();
    write(id, undefined);
  }

  function set(id: string, value: unknown): boolean {
    const schema = byId.get(id);
    if (!schema) return false;
    const valid = validatePreference(schema, value);
    if (valid === undefined) {
      console.warn(`[preferences] ${id}: ${JSON.stringify(value)} is not a valid value`);
      return false;
    }
    if (valid === schema.default) {
      reset(id);
      return true;
    }
    values.set(id, valid);
    flushSync();
    write(id, valid);
    return true;
  }

  return {
    /** Every contributed setting. Reactive. */
    get schemas(): readonly PreferenceSchema[] { return schemas; },
    schema(id: string): PreferenceSchema | undefined { return byId.get(id); },

    /** Declare a setting. Idempotent per id (a re-contribution, e.g. HMR, replaces the schema). */
    contribute<const S extends PreferenceSchema>(schema: S): Preference<PreferenceValueOf<S>> {
      if (validatePreference(schema, schema.default) !== schema.default) {
        console.error(`[preferences] ${schema.id}: the default is not valid for its own schema`);
      }
      const id = schema.id;
      const had = byId.has(id);
      byId.set(id, schema);
      schemas = had ? schemas.map((s) => (s.id === id ? schema : s)) : [...schemas, schema];
      if (had && values.has(id) && validatePreference(schema, values.get(id)) !== values.get(id)) values.delete(id);
      loadOne(id);
      return {
        id,
        get schema() { return byId.get(id) ?? schema; },
        get value() { return get(id) as PreferenceValueOf<S>; },
        get modified() { return values.has(id); },
        set: (v) => set(id, v),
        reset: () => reset(id)
      };
    },

    get,
    set,
    reset,
    isModified(id: string): boolean { return values.has(id); },
    /** The stored value has answered (or failed): writes for it go straight out. */
    isLoaded(id: string): boolean { return loads.get(id) === 'loaded'; },
    /**
     * Whether a value edited as a whole (a list) may be written: only over one that was read, or it would delete what is
     * stored. When reading it failed this asks again, so a later try can succeed.
     */
    mayReplace(id: string): boolean {
      if (!lifetime || read.has(id)) return true;
      if (loads.get(id) === 'loaded') {
        loads.delete(id);
        loadOne(id);
      }
      return false;
    },

    /** Start reading stored values: every setting contributed so far, and each one contributed later. Idempotent. */
    ensureLoaded(): void {
      if (lifetime) return;
      lifetime = new AbortController();
      for (const s of byId.values()) loadOne(s.id);
    },

    /** Tests only: forget values and load state (contributions are kept, as module state is). */
    resetForTests(): void {
      lifetime?.abort();
      lifetime = null;
      values.clear();
      loads.clear();
      read.clear();
      pending.clear();
    }
  };
}

export type PreferenceStore = ReturnType<typeof createPreferenceStore>;

/** The app's one preference registry. */
export const preferences = createPreferenceStore();

/** Contribute a setting to the app's registry. Call at module level, next to the feature that reads it. */
export function contributePreference<const S extends PreferenceSchema>(schema: S): Preference<PreferenceValueOf<S>> {
  return preferences.contribute(schema);
}
