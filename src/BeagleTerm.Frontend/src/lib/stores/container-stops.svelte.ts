/**
 * The containers each connected host stops when nobody uses them (`container:list`). Asked when the first viewer starts and
 * every {@link CONTAINER_STOPS_POLL_MS} while one is open and the window is visible, and after each change. A failed ask keeps
 * the last answer.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';
import type { ContainerStopMode, ContainerStopsHost } from '$lib/types/container-stops';

export const CONTAINER_STOPS_POLL_MS = 30_000;
const LIST_TIMEOUT_MS = 20_000;
/** Longer than a host may take to stop what is due, or to start one and see it healthy. */
const ACT_TIMEOUT_MS = 60_000;

function createContainerStopsStore() {
  let hosts = $state<ContainerStopsHost[]>([]);
  let viewers = 0;
  let stopPoll: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;

  async function askNow() {
    const outcome = await tryRequest<{ hosts: ContainerStopsHost[] }>('container:list', {}, { timeoutMs: LIST_TIMEOUT_MS });
    if (outcome.ok && Array.isArray(outcome.value?.hosts)) hosts = outcome.value.hosts;
    flushSync();
  }

  function refresh(): Promise<void> {
    inFlight ??= askNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  /** Asks one host for something, then all of them how it stands. The refusal, or null. */
  async function act(type: string, hostKey: string, fields: Record<string, unknown> = {}): Promise<string | null> {
    const outcome = await tryRequest(type, { hostKey, ...fields }, { timeoutMs: ACT_TIMEOUT_MS });
    // An ask that was on its way already has the state from before.
    if (inFlight) await inFlight;
    await refresh();
    return outcome.ok ? null : outcome.error.message;
  }

  function start(): () => void {
    if (viewers++ === 0) {
      void refresh();
      stopPoll = whileInUse(() => { if (pageVisibility.isVisible()) void refresh(); }, CONTAINER_STOPS_POLL_MS);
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
    set: (hostKey: string, change: { mode?: ContainerStopMode; limit?: number }) => act('container:setting', hostKey, change),
    stopIdle: (hostKey: string) => act('container:stopIdle', hostKey),
    startAgain: (hostKey: string, name: string) => act('container:start', hostKey, { name }),
    /** Tests: forget the last answer. */
    resetForTests() { hosts = []; }
  };
}

export const containerStopsStore = createContainerStopsStore();
