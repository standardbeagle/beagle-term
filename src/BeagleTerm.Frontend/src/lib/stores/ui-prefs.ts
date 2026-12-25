import { getConnectionStatus, onConnectionChange } from '$lib/stores/messages';
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';

/** Why a value edited as a whole (a list) is not saved: it would replace a stored one nobody has read. */
export const LIST_NOT_LOADED = 'What you saved before has not loaded yet. Try again in a moment.';

type PrefReply = { key: string; value: string | null };

/** Resolves true when the link is up again, false when the caller gave up first. */
function linkBack(signal: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    let off = () => {};
    const end = (back: boolean) => {
      off();
      signal.removeEventListener('abort', onAbort);
      resolve(back);
    };
    const onAbort = () => end(false);
    if (signal.aborted) return resolve(false);
    signal.addEventListener('abort', onAbort);
    off = onConnectionChange((change) => {
      if (change.status === 'connected') end(true);
    });
  });
}

/**
 * One key's stored value. A link that was down for any of the wait is no answer: asked again when it is up. That is a
 * drop (`disconnected`), and also a request made while the link was down already, which ends as a plain timeout.
 */
async function readPref(key: string, signal: AbortSignal): Promise<RpcOutcome<PrefReply>> {
  for (;;) {
    let linkMoved = false;
    const off = onConnectionChange(() => { linkMoved = true; });
    const outcome = await tryRequest<PrefReply>(
      'ui:pref:get', { key },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
    );
    off();
    if (outcome.ok) return outcome;
    const { code } = outcome.error;
    if (code !== 'disconnected' && code !== 'timeout') return outcome;
    if (getConnectionStatus() === 'connected') {
      if (!linkMoved) return outcome;
    } else if (!(await linkBack(signal))) return outcome;
  }
}

/**
 * Reads a set of UI preferences, one correlated `ui:pref:get` per key (the backend answers each
 * with `ui:pref:value` / `ui:pref:error`, echoing the request's ids).
 *
 * `onValue` is called as each key answers. Resolves `true` only when EVERY key answered: a caller
 * that persists on change must not start persisting until then, or the defaults it still holds
 * overwrite stored values whose replies never arrived. A failed or silent key resolves `false`
 * (and is logged) instead of leaving the caller waiting forever; an abort resolves `false` and
 * calls nothing. A link that drops during the load is waited out: most callers ask once per page, so giving up there
 * left them on their defaults, saving nothing (or saving over what is stored), until the next reload.
 */
export async function loadUiPrefs(
  keys: readonly string[],
  onValue: (key: string, value: string | null) => void,
  options: { signal: AbortSignal; label: string }
): Promise<boolean> {
  const { signal, label } = options;
  const answered = await Promise.all(keys.map(async (key) => {
    const outcome = await readPref(key, signal);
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
