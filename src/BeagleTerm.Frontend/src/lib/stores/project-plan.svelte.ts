/**
 * The planning screens' data: what every connected host answers to `plan:*`, parsed and merged for the window. The daemons
 * decide; this holds their last good answers, asks again while somebody looks, and carries a move of the backlog through its
 * preview (plan-move.ts). Which page is open is plan-view.svelte.ts.
 *
 * A read is asked while something shows it: a viewer `start()`s the reads it needs (counted) and stops them. Nothing is
 * asked while no viewer is there or nobody can see the window.
 */
import { flushSync, untrack } from 'svelte';
import { on } from './messages';
import { tryRequest, type RpcError } from './rpc';
import { MAY_NOT_MOVE, planAccess } from './plan-access.svelte';
import { pageVisibility, whileVisible } from './page-visibility.svelte';
import { NO_MOVE, isBusy, isFromBefore, step, type MoveEvent, type MoveRequest, type PlanMove } from './plan-move';
import { CALM, nextPace, readingOf, type Pace } from '$lib/utils/plan-pace';
import { parseAccounts, parseBacklogPlan, parseHosts, parseMachines, parseOverview, parseUndo, parseWork } from '$lib/utils/project-plan-parse';
import {
  backlogLines, mergeAccounts, mergeMachines, mergeOverviews, silentHosts, sourcesOf, type FromHost, type PlanAccount, type PlanLine, type PlanMachine, type PlanOverview,
  type PlanProject, type PlanSource
} from '$lib/utils/project-plan';
import type { AccountsResult, BacklogMove, BacklogPlan, MachinesResult, OverviewResult, PlanHost, WorkResult } from '$lib/types/project-plan';

export type PlanRead = 'overview' | 'machines' | 'accounts' | 'backlog';
export const PLAN_READS: readonly PlanRead[] = ['overview', 'machines', 'accounts', 'backlog'];

export const PLAN_POLL_MS: Record<PlanRead | 'work', number> = { overview: 15_000, machines: 15_000, backlog: 15_000, work: 15_000, accounts: 60_000 };
/** While a host is still reading its projects, a later ask knows more: the first of those comes after this (plan-pace.ts). */
export const PLAN_READING_MS = 3_000;
/** A change of the backlog is read this long after it, so a burst of them is read once. */
export const PLAN_CHANGED_MS = 1_000;
const REQUEST_TIMEOUT_MS = 25_000;

/** A host that gives no answer now keeps its last one, with the reason; its `at` says how old it is. */
function keepLast<T>(next: PlanHost<T>[], prior: PlanHost<T>[]): PlanHost<T>[] {
  return next.map((h) => (h.result !== null || h.unsupported ? h : { ...h, result: prior.find((p) => p.hostKey === h.hostKey)?.result ?? null }));
}

interface Source<T> {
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
  reset(): void;
}

/**
 * One question to every host. `ask` gives the hosts' answers or throws; `take` may refuse one that is from before a change the
 * page has made (it is then asked again).
 */
function createSource<T>(ask: (reread: boolean) => Promise<PlanHost<T>[]>, pollMs: number, o: { reading?: (h: PlanHost<T>[]) => Record<string, number>; mark?: () => number; isOld?: (mark: number) => boolean; taken?: (h: PlanHost<T>[]) => void; changedBy?: readonly string[] } = {}): Source<T> {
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
        stopPoll = whileVisible(() => void refresh(), pollMs);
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
    reset() {
      turn++;
      stopAll();
      viewers = 0;
      hosts = []; loaded = false; error = null; raw = ''; again = rereadNext = false; out = null; pace = CALM;
    }
  };
}

const answerOf = async <T>(type: string, payload: Record<string, unknown>, parse: (v: unknown) => T): Promise<PlanHost<T>[]> => {
  const r = await tryRequest<unknown>(type, payload, { timeoutMs: REQUEST_TIMEOUT_MS });
  if (!r.ok) throw r.error;
  return parseHosts(r.value, parse);
};
const NOT_CONNECTED = 'The host is not connected';
const noAnswer = (h: FromHost, error: string): PlanHost<never> => ({ hostKey: h.hostKey, label: h.hostLabel, kind: '', result: null, error, unsupported: false });
const asked = (reread: boolean) => (reread ? { refresh: true } : {});

function createProjectPlanStore() {
  let move = $state.raw<PlanMove>(NO_MOVE);

  const overview = createSource<OverviewResult>((re) => answerOf('plan:overview', asked(re), parseOverview), PLAN_POLL_MS.overview, {
    reading: readingOf,
    taken: () => { if (work?.source.watched && work.source.hosts.length === 0) void work.source.refresh({ anew: true }); }
  });
  const machines = createSource<MachinesResult>(() => answerOf('plan:machines', {}, parseMachines), PLAN_POLL_MS.machines);
  const accounts = createSource<AccountsResult>(() => answerOf('plan:accounts', {}, parseAccounts), PLAN_POLL_MS.accounts);
  const backlog = createSource<BacklogPlan>(() => answerOf('plan:backlog', {}, parseBacklogPlan), PLAN_POLL_MS.backlog, {
    changedBy: ['backlog:changed', 'backlog:removed', 'backlog:state'],
    mark: () => move.changes,
    isOld: (mark) => isFromBefore(move, mark),
    taken: (hosts) => { for (const h of hosts) if (h.result && h.error === null) tell({ is: 'line', hostKey: h.hostKey, order: h.result.order }); }
  });
  const reads = { overview, machines, accounts, backlog };

  const merged = $derived(mergeOverviews(overview.hosts));
  const allMachines = $derived(mergeMachines(machines.hosts));
  const allAccounts = $derived(mergeAccounts(accounts.hosts));
  const lines = $derived(backlogLines(backlog.hosts).map((l) => (l.hostKey === move.hostKey && move.preview ? { ...l, plan: move.preview } : l)));

  // ---- one project in full ----------------------------------------------------------------------------------------
  interface Work { key: string; source: Source<WorkResult> }
  let work = $state.raw<Work | null>(null);

  function workSource(key: string): Source<WorkResult> {
    return createSource<WorkResult>(async (re) => {
      const parts = projectOf(key)?.parts ?? [];
      const answers = await Promise.all(parts.map((p) =>
        answerOf('plan:work', { hostKey: p.hostKey, project: p.key, ...asked(re) }, parseWork)
          .then((h) => h[0] ?? noAnswer(p, NOT_CONNECTED))
          .catch((e: RpcError) => noAnswer(p, e.message))));
      return answers;
    }, PLAN_POLL_MS.work);
  }

  /** Reads one project in full while it is shown. The project's hosts come from the overview, so that is read too. */
  function startWork(key: string): () => void {
    return untrack(() => {
      const stops = [overview.start()];
      if (work?.key !== key) { work?.source.reset(); work = { key, source: workSource(key) }; }
      stops.push(work.source.start());
      return () => stops.forEach((s) => s());
    });
  }

  const projectOf = (key: string | null): PlanProject | null => merged?.projects.find((p) => p.key === key) ?? null;

  // ---- moving an item -------------------------------------------------------------------------------------------------
  /** From an answer, so nothing of Svelte's is running: the new state is put on screen at once. */
  function tell(e: MoveEvent) {
    const before = move;
    act(e);
    if (move !== before) flushSync();
  }

  function act(e: MoveEvent) {
    const r = step(move, e);
    move = r.state;
    if (r.request) void send(r.request);
  }

  async function send(r: MoveRequest) {
    switch (r.do) {
      case 'read':
        await backlog.refresh({ anew: true });
        return;
      case 'preview':
        try {
          const [h] = await answerOf('plan:backlog', { hostKey: r.hostKey, move: r.move }, parseBacklogPlan);
          tell(h?.result ? { is: 'answered', asked: r.asked, plan: h.result } : { is: 'unanswered', asked: r.asked, text: h ? (h.error ?? 'This host cannot show what a move does yet') : NOT_CONNECTED });
        } catch (e) {
          tell({ is: 'unanswered', asked: r.asked, text: (e as RpcError).message });
        }
        return;
      default: {
        const payload = r.do === 'move' ? { hostKey: r.hostKey, ...r.move, order: r.order } : { hostKey: r.hostKey, ...r.undo };
        const a = await tryRequest<{ undo?: unknown }>('plan:move', payload, { timeoutMs: REQUEST_TIMEOUT_MS });
        if (a.ok) return tell({ is: 'applied', undo: parseUndo(a.value?.undo) });
        const why = a.error.code === 'backend' ? (a.error.payload as { code?: unknown } | undefined)?.code : 'no-word';
        if (why === 'forbidden') {
          planAccess.refused();
          return tell({ is: 'refused', sure: true, text: `${r.do === 'move' ? 'Nothing was moved.' : 'The move was not undone.'} ${MAY_NOT_MOVE}` });
        }
        // The backend says `no-word` when the host was asked and gave no answer.
        const sure = why !== 'no-word';
        tell({ is: 'refused', sure, text: sure ? a.error.message : 'No answer came, so it is not known whether this was done. The line is being read again.' });
      }
    }
  }

  return {
    /** The hosts' own answers, for what the merged ones leave out. */
    get hosts() { return { overview: overview.hosts, machines: machines.hosts, accounts: accounts.hosts, backlog: backlog.hosts }; },
    /** Every project once, and what waits. Null until a host has answered. */
    get overview(): PlanOverview | null { return merged; },
    get machines(): PlanMachine[] { return allMachines; },
    get accounts(): PlanAccount[] { return allAccounts; },
    /** Each host's line of work; the one an item is being moved in as it would be then. */
    get lines(): PlanLine[] { return lines; },
    loaded: (read: PlanRead) => reads[read].loaded,
    /** Why the last ask did not come through; what was read before stays. */
    error: (read: PlanRead) => reads[read].error,
    silent: (read: PlanRead) => silentHosts(reads[read].hosts),
    project: projectOf,
    /** The line under a page's title. */
    sources: (now: number, projectKey?: string | null): PlanSource[] =>
      sourcesOf({ overview: overview.hosts, machines: machines.hosts, accounts: accounts.hosts }, now, projectKey ? projectOf(projectKey) : null),

    /** One project's work as each of its hosts has it; empty until read. */
    work: (key: string): PlanHost<WorkResult>[] => (work?.key === key ? work.source.hosts : []),
    workLoaded: (key: string): boolean => work?.key === key && work.source.loaded && work.source.hosts.length > 0,

    /** Shows some reads: they are asked for until the returned stop is called. */
    start(...which: PlanRead[]): () => void {
      const stops = (which.length > 0 ? which : PLAN_READS).map((r) => reads[r].start());
      return () => stops.forEach((s) => s());
    },
    startWork,
    /** The user's own "read again": the daemons read their sources anew. */
    async refresh(): Promise<void> {
      await Promise.all([
        overview.refresh({ reread: true }), machines.refresh({ anew: true }), accounts.refresh({ anew: true }), backlog.refresh({ anew: true }),
        work?.source.watched ? work.source.refresh({ reread: true }) : undefined
      ]);
    },

    get move(): PlanMove { return move; },
    get moveBusy(): boolean { return isBusy(move); },
    /** Shows what a move would do. Another one replaces it; one of the same item goes on from the real line, not from the preview. */
    previewMove(hostKey: string, to: BacklogMove) { act({ is: 'want', hostKey, move: to }); },
    cancelMove() { act({ is: 'cancel' }); },
    /** Makes the move that is on screen. Nothing while its preview is not here yet. */
    applyMove() { act({ is: 'apply' }); },
    undoMove() { act({ is: 'undo' }); },
    /** Takes the undo and the refusal off the screen. */
    forgetMove() { act({ is: 'forget' }); },

    /** Test reset. */
    reset() {
      for (const r of Object.values(reads)) r.reset();
      work?.source.reset();
      work = null;
      move = NO_MOVE;
    }
  };
}

export const projectPlanStore = createProjectPlanStore();
