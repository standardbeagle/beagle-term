/**
 * One question to every host, asked while something shows its answer (project-plan.svelte.ts, project-goals.svelte.ts): the
 * last good answer of each host stays, and a push of the daemons, or a host that still reads, has it asked again sooner. In a
 * window nobody touches it is asked less often (page-use.ts).
 */
import { flushSync, untrack } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { whileInUse } from './page-use';
import { pageVisibility } from './page-visibility.svelte';
import { CALM, nextPace, type Pace } from '$lib/utils/plan-pace';
import { parseHosts } from '$lib/utils/project-plan-parse';
import type { PlanHost } from '$lib/types/project-plan';

/** While a host is still reading its projects, a later ask knows more: the first of those comes after this (plan-pace.ts). */
export const PLAN_READING_MS = 3_000;
/** A change of the backlog is read this long after it, so a burst of them is read once. */
export const PLAN_CHANGED_MS = 1_000;
export const REQUEST_TIMEOUT_MS = 25_000;

/** A host that gives no answer now keeps its last one, with the reason; its `at` says how old it is. */
function keepLast<T>(next: PlanHost<T>[], prior: PlanHost<T>[]): PlanHost<T>[] {
  return next.map((h) => (h.result !== null || h.unsupported ? h : { ...h, result: prior.find((p) => p.hostKey === h.hostKey)?.result ?? null }));
}

export interface Source<T> {
  readonly hosts: PlanHost<T>[];
  readonly loaded: boolean;
  readonly error: string | null;
  /** Something on screen shows it. */
  readonly watched: boolean;
  start(): () => void;
  /**
   * Asks now, or joins the ask that is out. `anew`: that one may be from before a change, so ask once more after it.
   * `reread`: the daemons read their sources anew, in the ask after the one that is out if there is one.
   */
  refresh(o?: { anew?: boolean; reread?: boolean }): Promise<void>;
  /** Something it is about changed: asked again in a moment, once for a burst of changes. */
  changed(): void;
  reset(): void;
}

/**
 * One question to every host. `ask` gives the hosts' answers or throws; `take` may refuse one that is from before a change the
 * page has made (it is then asked again).
 */
export function createSource<T>(ask: (reread: boolean) => Promise<PlanHost<T>[]>, pollMs: number, o: { reading?: (h: PlanHost<T>[]) => Record<string, number>; mark?: () => number; isOld?: (mark: number) => boolean; taken?: (h: PlanHost<T>[]) => void; changedBy?: readonly string[] } = {}): Source<T> {
  let hosts = $state.raw<PlanHost<T>[]>([]);
  let loaded = $state(false);
  let error = $state<string | null>(null);
  let raw = '';
  let viewers = 0;
  let stopPoll: (() => void) | undefined;
  let soon: ReturnType<typeof setTimeout> | undefined;
  let changed: ReturnType<typeof setTimeout> | undefined;
  let stopHearing: (() => void)[] = [];
  let pace: Pace = CALM;
  let out: Promise<void> | null = null;
  let again = false;
  let rereadNext = false;
  let turn = 0;

  async function read(reread: boolean) {
    const mine = turn;
    const mark = o.mark?.() ?? 0;
    let next: PlanHost<T>[] | null = null;
    let failed: string | null = null;
    try { next = await ask(reread); } catch (e) { failed = e instanceof Error ? e.message : String(e); }
    if (mine !== turn) return;
    if (next === null) {
      // Could not ask is not "nothing there": the last answer stays, with its age.
      if (error !== failed) { error = failed; flushSync(); }
    } else if (o.isOld?.(mark)) {
      again = true;
    } else {
      const text = JSON.stringify(next);
      if (!loaded || error !== null || text !== raw) {
        raw = text;
        hosts = keepLast(next, hosts);
        loaded = true;
        error = null;
        flushSync();
      }
      o.taken?.(hosts);
    }
    clearTimeout(soon);
    if (viewers === 0 || !o.reading) return;
    pace = nextPace(reread ? CALM : pace, o.reading(hosts), PLAN_READING_MS, pollMs);
    // At the poll's own length the poll does it.
    if (pace.waitMs > 0 && pace.waitMs < pollMs) soon = setTimeout(() => { if (viewers > 0 && pageVisibility.isVisible()) void refresh(); }, pace.waitMs);
  }

  function refresh(how: { anew?: boolean; reread?: boolean } = {}): Promise<void> {
    if (how.reread) rereadNext = true;
    if (out) {
      if (how.anew || how.reread) again = true;
      return out;
    }
    let mine: Promise<void> | null = null;
    mine = (async () => {
      try {
        do {
          const reread = rereadNext;
          again = rereadNext = false;
          await read(reread);
        } while (again);
      } finally {
        // In the same turn as the last look at `again`: one asked for between the two would be lost.
        if (out === mine) out = null;
      }
    })();
    out = mine;
    return mine;
  }

  /** Not put off by a further change: a backlog that never rests is still read. Out of sight, the poll reads it on return. */
  function hear() {
    changed ??= setTimeout(() => { changed = undefined; if (viewers > 0 && pageVisibility.isVisible()) void refresh({ anew: true }); }, PLAN_CHANGED_MS);
  }
  function stopAll() {
    stopPoll?.();
    stopPoll = undefined;
    for (const s of stopHearing) s();
    stopHearing = [];
    clearTimeout(soon);
    clearTimeout(changed);
    changed = undefined;
  }

  return {
    get hosts() { return hosts; },
    get loaded() { return loaded; },
    get error() { return error; },
    get watched() { return viewers > 0; },
    start() {
      // Called from an effect: what an ask reads must not start it again.
      untrack(() => {
        if (viewers++ > 0) return;
        pace = CALM;
        if (pageVisibility.isVisible()) void refresh();
        stopPoll = whileInUse(() => void refresh(), pollMs);
        stopHearing = (o.changedBy ?? []).map((type) => on(type, hear));
      });
      let stopped = false;
      return () => {
        if (stopped) return;
        stopped = true;
        if (--viewers === 0) stopAll();
      };
    },
    refresh,
    changed: hear,
    reset() {
      turn++;
      stopAll();
      viewers = 0;
      hosts = []; loaded = false; error = null; raw = ''; again = rereadNext = false; out = null; pace = CALM;
    }
  };
}

/** One request, and each host's answer parsed. */
export const answerOf = async <T>(type: string, payload: Record<string, unknown>, parse: (v: unknown) => T): Promise<PlanHost<T>[]> => {
  const r = await tryRequest<unknown>(type, payload, { timeoutMs: REQUEST_TIMEOUT_MS });
  if (!r.ok) throw r.error;
  return parseHosts(r.value, parse);
};
