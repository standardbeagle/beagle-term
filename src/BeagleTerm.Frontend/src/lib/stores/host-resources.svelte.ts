/**
 * What every connected host is using, as BeagleTerm's own session servers measured it (`host:resources`):
 * this computer, the WSL distros on it, each remote host, and their containers. Asked when the first viewer
 * starts and every {@link HOST_RESOURCES_POLL_MS} while one is open and the window is visible; one ask at a
 * time. A failed ask keeps the last answer (could not ask is not "nothing running") and says why only
 * when there is none.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';
import type { HostResourcesReply } from '$lib/types/host-resources';

export const HOST_RESOURCES_POLL_MS = 15_000;

function createHostResourcesStore() {
  let reply = $state<HostResourcesReply | null>(null);
  let error = $state<string | null>(null);
  let viewers = 0;
  let stopPoll: (() => void) | undefined;
  let inFlight: Promise<void> | null = null;

  async function askNow() {
    const outcome = await tryRequest<HostResourcesReply>('host:resources', {});
    if (outcome.ok && outcome.value && Array.isArray(outcome.value.machines)) {
      reply = outcome.value;
      error = null;
    } else if (!outcome.ok && !reply) {
      error = outcome.error.message;
    }
    flushSync();
  }

  function refresh(): Promise<void> {
    inFlight ??= askNow().finally(() => { inFlight = null; });
    return inFlight;
  }

  function onTick() {
    if (pageVisibility.isVisible()) void refresh();
  }

  function start(): () => void {
    if (viewers++ === 0) {
      void refresh();
      stopPoll = whileInUse(onTick, HOST_RESOURCES_POLL_MS);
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
    get reply() { return reply; },
    get error() { return error; },
    start,
    refresh,
    /** Tests: forget the last answer. */
    resetForTests() {
      reply = null;
      error = null;
    }
  };
}

export const hostResourcesStore = createHostResourcesStore();
