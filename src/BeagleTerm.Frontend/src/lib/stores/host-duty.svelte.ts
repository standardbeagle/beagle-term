/**
 * How a duty of each connected host's session server stands, for the views that show it. Asked when the first viewer starts and
 * every {@link HOST_DUTY_POLL_MS} while one is open and the window is visible, and after each change. A failed ask keeps the last
 * answer. The duty's own store names the messages.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';

export const HOST_DUTY_POLL_MS = 30_000;
const LIST_TIMEOUT_MS = 20_000;
/** Longer than a host may take to do what it is asked. */
const ACT_TIMEOUT_MS = 60_000;

/** @param listType The message that asks every host: answered `{hosts: [...]}`. */
export function createHostDutyStore<Host>(listType: string) {
  let hosts = $state<Host[]>([]);
  let viewers = 0;
  let stopPoll: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;

  async function askNow() {
    const outcome = await tryRequest<{ hosts: Host[] }>(listType, {}, { timeoutMs: LIST_TIMEOUT_MS });
    if (outcome.ok && Array.isArray(outcome.value?.hosts)) hosts = outcome.value.hosts;
    flushSync();
  }

  function refresh(): Promise<void> {
    inFlight ??= askNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  /** After something changed: an ask that was on its way already may have the state from before. */
  async function refreshChanged(): Promise<void> {
    if (inFlight) await inFlight;
    await refresh();
  }

  /** Asks one host for something, then all of them how it stands. The refusal, or null. */
  async function act(type: string, hostKey: string, fields: Record<string, unknown> = {}): Promise<string | null> {
    const outcome = await tryRequest(type, { hostKey, ...fields }, { timeoutMs: ACT_TIMEOUT_MS });
    await refreshChanged();
    return outcome.ok ? null : outcome.error.message;
  }

  function start(): () => void {
    if (viewers++ === 0) {
      void refresh();
      stopPoll = whileInUse(() => { if (pageVisibility.isVisible()) void refresh(); }, HOST_DUTY_POLL_MS);
    }
    let stopped = false;
    return () => {
      if (stopped) return;
      stopped = true;
      if (--viewers === 0) {
        stopPoll?.();
        stopPoll = undefined;
      }
    };
  }

  return {
    get hosts() { return hosts; },
    start,
    refresh,
    refreshChanged,
    act,
    /** Tests: forget the last answer. */
    resetForTests() { hosts = []; }
  };
}
