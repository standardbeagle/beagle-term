import { tryRequest } from '$lib/stores/rpc';

/**
 * Reads a set of UI preferences, one correlated `ui:pref:get` per key (the backend answers each
 * with `ui:pref:value` / `ui:pref:error`, echoing the request's ids).
 *
 * `onValue` is called as each key answers. Resolves `true` only when EVERY key answered: a caller
 * that persists on change must not start persisting until then, or the defaults it still holds
 * overwrite stored values whose replies never arrived. A failed or silent key resolves `false`
 * (and is logged) instead of leaving the caller waiting forever; an abort resolves `false` and
 * calls nothing.
 */
export async function loadUiPrefs(
  keys: readonly string[],
  onValue: (key: string, value: string | null) => void,
  options: { signal: AbortSignal; label: string }
): Promise<boolean> {
  const { signal, label } = options;
  const answered = await Promise.all(keys.map(async (key) => {
    const outcome = await tryRequest<{ key: string; value: string | null }>(
      'ui:pref:get', { key },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
    );
    if (signal.aborted) return false;
    if (!outcome.ok) {
      console.warn(`[${label}] could not load ${key}, keeping the default: ${outcome.error.message}`);
      return false;
    }
    onValue(key, outcome.value.value ?? null);
    return true;
  }));
  return !signal.aborted && answered.every(Boolean);
}
