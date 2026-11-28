/**
 * The last few screen lines of each DOCKED terminal, for its card.
 *
 * Pulled, not pushed: the daemon would otherwise send a screenful for every terminal it hosts,
 * docked or not. A card registers the process it shows; one timer asks each session manager for
 * exactly the registered ids in a single `process:preview` request. The daemon owns the answer (it
 * holds the screen with the GUI closed, on any transport); this store only remembers it.
 *
 * Absence is "no preview" — an older daemon without `process.preview` answers with an error, which
 * is dropped, never surfaced: a missing preview must not look like a broken terminal.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { pageVisibility } from './page-visibility.svelte';
import type { PreviewRun } from '$lib/utils/preview-style';
import { isUserTyping } from '$lib/terminal/input-activity';

/** The terminal's visible panel at its own geometry — what a proportional miniature is drawn from. */
export interface PreviewScreen {
  cols: number;
  rows: number;
  /** Exactly `rows` entries, top to bottom; blank rows are kept (they carry the shape). */
  lines: string[];
  /** The same rows as styled runs. Absent from a daemon that predates colour: the card shows `lines`. */
  runs?: PreviewRun[][];
  /** The default foreground / background the program set (OSC 10 / 11), as "#rrggbb". */
  fg?: string | null;
  bg?: string | null;
}

export interface ProcessPreview {
  /** The last few non-blank lines. Present on every daemon; the fallback when `screen` is absent. */
  lines: string[];
  /** Absent from a daemon that predates it: the card then shows `lines` as a plain tail. */
  screen?: PreviewScreen;
  lastOutputAt?: string;
}

interface PreviewReply {
  result?: { previews?: Record<string, ProcessPreview> };
  previews?: Record<string, ProcessPreview>;
}

export const PREVIEW_INTERVAL_MS = 2000;
const PREVIEW_TIMEOUT_MS = 5000;
/**
 * The longest the poll waits for the user to stop typing. A tick that lands mid-typing is skipped:
 * its reply is a screenful per docked terminal, and its re-render (an `htop` card is hundreds of
 * styled runs) is main-thread work in the frame the keystroke's echo needs. A card is a glance,
 * so it can be a few seconds behind; it is never frozen for longer than this.
 */
export const PREVIEW_MAX_TYPING_DEFER_MS = 8000;

function createProcessPreviewStore() {
  let byProcess = $state<Record<string, ProcessPreview>>({});
  /** processId -> { daemon process id, session manager } for every card currently showing one. */
  const watched = new Map<string, { daemonId: string; sessionManagerId?: string; refs: number }>();
  let timer: ReturnType<typeof setInterval> | null = null;
  let inFlight = false;
  /** A card started watching while a poll was in flight: ask again as soon as it lands, not a tick later. */
  let again = false;
  /** When the last poll was sent (ms, Date.now): bounds the typing deferral. */
  let lastPollAt = 0;

  /** The timer's tick: the same poll, except that it gives way to typing (bounded). */
  function tick(): void {
    if (isUserTyping() && Date.now() - lastPollAt < PREVIEW_MAX_TYPING_DEFER_MS) return;
    void poll();
  }

  async function poll(): Promise<void> {
    // Nobody can see a card while the window is minimized or the page hidden: each poll is a
    // screenful per docked terminal through the daemon, the GUI's message pump and the window's
    // UI thread, every 2s, for no one. Polled again the moment the page is visible.
    if (watched.size === 0 || !pageVisibility.isVisible()) return;
    if (inFlight) {
      again = true;
      return;
    }
    inFlight = true;
    lastPollAt = Date.now();
    try {
      const bySm = new Map<string, { sm?: string; ids: string[] }>();
      for (const w of watched.values()) {
        const key = w.sessionManagerId ?? '';
        const group = bySm.get(key) ?? { sm: w.sessionManagerId, ids: [] };
        group.ids.push(w.daemonId);
        bySm.set(key, group);
      }
      const next: Record<string, ProcessPreview> = {};
      let changed = false;
      await Promise.all(
        [...bySm.values()].map(async ({ sm, ids }) => {
          const outcome = await tryRequest<PreviewReply>(
            'process:preview',
            { processIds: ids, sessionManagerId: sm },
            { timeoutMs: PREVIEW_TIMEOUT_MS }
          );
          if (!outcome.ok) return;
          const previews = outcome.value.result?.previews ?? outcome.value.previews ?? {};
          for (const [id, preview] of Object.entries(previews)) {
            if (Array.isArray(preview?.lines)) next[id] = preview;
          }
        })
      );

      // Merge: an id the daemon did not answer for keeps its last preview (a transient miss must not blank
      // the card); an id nobody watches any more is dropped.
      const merged: Record<string, ProcessPreview> = {};
      const live = new Set([...watched.values()].map((w) => w.daemonId));
      for (const id of live) {
        const prev = byProcess[id];
        const fresh = next[id];
        // An idle terminal answers the same screen every poll. Keep the object it already has, so
        // its card does not re-render a miniature that did not change.
        const now = fresh && prev && samePreview(prev, fresh) ? prev : (fresh ?? prev);
        if (now) merged[id] = now;
        if (now !== prev) changed = true;
      }
      if (changed || Object.keys(byProcess).length !== Object.keys(merged).length) {
        byProcess = merged;
        flushSync();
      }
    } finally {
      inFlight = false;
      if (again) {
        again = false;
        void poll();
      }
    }
  }

  function ensureTimer() {
    if (timer || watched.size === 0) return;
    timer = setInterval(tick, PREVIEW_INTERVAL_MS);
  }

  function stopTimerIfIdle() {
    if (watched.size > 0 || !timer) return;
    clearInterval(timer);
    timer = null;
  }

  return {
    /** The latest preview of a daemon process id, if the daemon has answered. */
    get(daemonProcessId: string | undefined): ProcessPreview | undefined {
      return daemonProcessId ? byProcess[daemonProcessId] : undefined;
    },
    /**
     * A card starts showing a process. Returns the release function — call it on destroy. Reference
     * counted: two cards for one process (never today) would not stop each other's polling.
     */
    watch(daemonProcessId: string, sessionManagerId?: string): () => void {
      const existing = watched.get(daemonProcessId);
      if (existing) existing.refs++;
      else watched.set(daemonProcessId, { daemonId: daemonProcessId, sessionManagerId, refs: 1 });
      ensureTimer();
      void poll();
      let released = false;
      return () => {
        if (released) return;
        released = true;
        const w = watched.get(daemonProcessId);
        if (!w) return;
        if (--w.refs <= 0) watched.delete(daemonProcessId);
        stopTimerIfIdle();
      };
    },
    poll,
    /** Test seam. */
    reset() {
      watched.clear();
      if (timer) clearInterval(timer);
      timer = null;
      inFlight = false;
      again = false;
      lastPollAt = 0;
      byProcess = {};
    }
  };
}

function samePreview(a: ProcessPreview, b: ProcessPreview): boolean {
  // Nothing was written since the last answer and the geometry is the same: the same screen. Saves
  // serialising two screenfuls of styled runs per idle card per poll.
  if (a.lastOutputAt && a.lastOutputAt === b.lastOutputAt
      && a.screen?.cols === b.screen?.cols && a.screen?.rows === b.screen?.rows
      && (a.screen?.fg ?? null) === (b.screen?.fg ?? null) && (a.screen?.bg ?? null) === (b.screen?.bg ?? null)) return true;
  return JSON.stringify(a) === JSON.stringify(b);
}

export const processPreview = createProcessPreviewStore();
pageVisibility.subscribe((visible) => {
  if (visible) void processPreview.poll();
});
