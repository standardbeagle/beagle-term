/**
 * The latest `build:status` answer (docs/features/build-status.md) and whether its panel is open. The daemon owns the
 * data; this store asks for it — when the link to the backend comes up, when the panel opens, and every
 * {@link REFRESH_MS} while started — and keeps the last good answer. It posts nothing: no toast, no notice.
 */
import { tryRequest } from './rpc';
import { onConnectionChange, getConnectionStatus } from './messages';
import { parseBuildStatus, type BuildStatus } from '$lib/utils/build-status';

/** How often the chip asks again: a deploy status file is rewritten by a pipeline on its own schedule. */
export const REFRESH_MS = 2 * 60_000;

function createBuildStatusStore() {
  let status = $state<BuildStatus | null>(null);
  let panelOpen = $state(false);
  let loading = $state(false);
  let timer: ReturnType<typeof setInterval> | null = null;
  let unsub: (() => void) | null = null;
  let inFlight: Promise<void> | null = null;

  function refresh(): Promise<void> {
    if (inFlight) return inFlight;
    loading = true;
    inFlight = (async () => {
      try {
        const out = await tryRequest<unknown>('build:status', {}, { timeoutMs: 15_000 });
        // A failed ask keeps what was known: the build did not change because one request was lost.
        if (out.ok) status = parseBuildStatus(out.value);
      } finally {
        loading = false;
        inFlight = null;
      }
    })();
    return inFlight;
  }

  return {
    get status() { return status; },
    get loading() { return loading; },
    get panelOpen() { return panelOpen; },

    openPanel() {
      panelOpen = true;
      void refresh();
    },
    closePanel() { panelOpen = false; },
    togglePanel() {
      if (panelOpen) panelOpen = false;
      else this.openPanel();
    },

    refresh,

    start(): () => void {
      this.stop();
      unsub = onConnectionChange((c) => {
        if (c.status === 'connected') void refresh();
      });
      timer = setInterval(() => void refresh(), REFRESH_MS);
      if (getConnectionStatus() === 'connected') void refresh();
      return () => this.stop();
    },

    stop() {
      unsub?.();
      unsub = null;
      if (timer) clearInterval(timer);
      timer = null;
    },

    /** Test seam. */
    set_(raw: unknown) { status = raw === null ? null : parseBuildStatus(raw); },
    reset() {
      this.stop();
      status = null;
      panelOpen = false;
      loading = false;
      inFlight = null;
    }
  };
}

export const buildStatusStore = createBuildStatusStore();
