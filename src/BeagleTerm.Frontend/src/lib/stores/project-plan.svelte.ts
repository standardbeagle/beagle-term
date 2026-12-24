/**
 * The planning screens' data: what every connected host answers to `plan:*`, parsed and merged for the window, and which
 * page is open. The daemons decide; this holds their last good answers, asks again while somebody looks, and carries a move
 * of the backlog through its preview (plan-move.ts).
 *
 * A read is asked while something shows it: a viewer `start()`s the reads it needs (counted) and stops them. Nothing is
 * asked while no viewer is there or nobody can see the window.
 */
import { flushSync } from 'svelte';
import { tryRequest, type RpcError } from './rpc';
import { pageVisibility, whileVisible } from './page-visibility.svelte';
import { NO_MOVE, isBusy, isFromBefore, step, type MoveEvent, type MoveRequest, type PlanMove } from './plan-move';
import { parseAccounts, parseBacklogPlan, parseHosts, parseMachines, parseOverview, parseUndo, parseWork } from '$lib/utils/project-plan-parse';
import {
  backlogLines, mergeAccounts, mergeMachines, mergeOverviews, silentHosts, sourcesOf, type PlanAccount, type PlanLine, type PlanMachine, type PlanOverview,
  type PlanProject, type PlanSource
} from '$lib/utils/project-plan';
import type { AccountsResult, BacklogMove, BacklogPlan, MachinesResult, OverviewResult, PlanHost, WorkResult } from '$lib/types/project-plan';

export type PlanRead = 'overview' | 'machines' | 'accounts' | 'backlog';
export const PLAN_READS: readonly PlanRead[] = ['overview', 'machines', 'accounts', 'backlog'];

export const PLAN_POLL_MS: Record<PlanRead | 'work', number> = { overview: 15_000, machines: 15_000, backlog: 15_000, work: 15_000, accounts: 60_000 };
/** While a host is still reading its projects, a later ask knows more. */
export const PLAN_READING_MS = 3_000;
const REQUEST_TIMEOUT_MS = 25_000;

/** A host that gives no answer now keeps its last one, with the reason; its `at` says how old it is. */
function keepLast<T>(next: PlanHost<T>[], prior: PlanHost<T>[]): PlanHost<T>[] {
  return next.map((h) => (h.result !== null || h.unsupported ? h : { ...h, result: prior.find((p) => p.hostKey === h.hostKey)?.result ?? null }));
}

interface Source<T> {
  readonly hosts: PlanHost<T>[];
  readonly loaded: boolean;
  readonly error: string | null;
  start(): () => void;
  /** Asks now, or joins the ask that is out. `anew`: that one may be from before a change, so ask once more after it. */
  refresh(o?: { anew?: boolean; reread?: boolean }): Promise<void>;
  reset(): void;
}

/**
 * One question to every host. `ask` gives the hosts' answers or throws; `take` may refuse one that is from before a change the
 * page has made (it is then asked again).
 */
function createSource<T>(ask: (reread: boolean) => Promise<PlanHost<T>[]>, pollMs: number, o: { soon?: (h: PlanHost<T>[]) => boolean; mark?: () => number; isOld?: (mark: number) => boolean; taken?: (h: PlanHost<T>[]) => void } = {}): Source<T> {
  let hosts = $state.raw<PlanHost<T>[]>([]);
  let loaded = $state(false);
  let error = $state<string | null>(null);
  let raw = '';
  let viewers = 0;
  let stopPoll: (() => void) | undefined;
  let soon: ReturnType<typeof setTimeout> | undefined;
  let out: Promise<void> | null = null;
  let again = false;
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
    if (viewers > 0 && o.soon?.(hosts)) soon = setTimeout(() => { if (viewers > 0 && pageVisibility.isVisible()) void refresh(); }, PLAN_READING_MS);
  }

  function refresh(how: { anew?: boolean; reread?: boolean } = {}): Promise<void> {
    if (out) {
      if (how.anew || how.reread) again = true;
      return out;
    }
    const mine: Promise<void> = (async () => {
      let reread = how.reread === true;
      do {
        again = false;
        await read(reread);
        reread = false;
      } while (again);
    })().finally(() => { if (out === mine) out = null; });
    out = mine;
    return mine;
  }

  return {
    get hosts() { return hosts; },
    get loaded() { return loaded; },
    get error() { return error; },
    start() {
      if (viewers++ === 0) {
        if (pageVisibility.isVisible()) void refresh();
        stopPoll = whileVisible(() => void refresh(), pollMs);
      }
      let stopped = false;
      return () => {
        if (stopped) return;
        stopped = true;
        if (--viewers === 0) { stopPoll?.(); stopPoll = undefined; clearTimeout(soon); }
      };
    },
    refresh,
    reset() {
      turn++;
      stopPoll?.();
      stopPoll = undefined;
      clearTimeout(soon);
      viewers = 0;
      hosts = []; loaded = false; error = null; raw = ''; again = false; out = null;
    }
  };
}

const answerOf = async <T>(type: string, payload: Record<string, unknown>, parse: (v: unknown) => T): Promise<PlanHost<T>[]> => {
  const r = await tryRequest<unknown>(type, payload, { timeoutMs: REQUEST_TIMEOUT_MS });
  if (!r.ok) throw r.error;
  return parseHosts(r.value, parse);
};
const asked = (reread: boolean) => (reread ? { refresh: true } : {});

function createProjectPlanStore() {
  let move = $state.raw<PlanMove>(NO_MOVE);

  const overview = createSource<OverviewResult>((re) => answerOf('plan:overview', asked(re), parseOverview), PLAN_POLL_MS.overview, {
    soon: (hosts) => hosts.some((h) => h.error === null && (h.result?.reading ?? 0) > 0),
    taken: () => { if (work && work.source.hosts.length === 0) void work.source.refresh(); }
  });
  const machines = createSource<MachinesResult>(() => answerOf('plan:machines', {}, parseMachines), PLAN_POLL_MS.machines);
  const accounts = createSource<AccountsResult>(() => answerOf('plan:accounts', {}, parseAccounts), PLAN_POLL_MS.accounts);
  const backlog = createSource<BacklogPlan>(() => answerOf('plan:backlog', {}, parseBacklogPlan), PLAN_POLL_MS.backlog, {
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
          .then((h) => h[0])
          .catch((e: RpcError) => ({ hostKey: p.hostKey, label: p.hostLabel, kind: '', result: null, error: e.message, unsupported: false }))));
      return answers.filter((h) => h !== undefined);
    }, PLAN_POLL_MS.work);
  }

  /** Reads one project in full while it is shown. The project's hosts come from the overview, so that is read too. */
  function startWork(key: string): () => void {
    const stops = [overview.start()];
    if (work?.key !== key) { work?.source.reset(); work = { key, source: workSource(key) }; }
    stops.push(work.source.start());
    return () => stops.forEach((s) => s());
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
          tell(h?.result ? { is: 'answered', asked: r.asked, plan: h.result } : { is: 'unanswered', asked: r.asked, text: h?.error ?? 'This host cannot show what a move does yet' });
        } catch (e) {
          tell({ is: 'unanswered', asked: r.asked, text: (e as RpcError).message });
        }
        return;
      default: {
        const payload = r.do === 'move' ? { hostKey: r.hostKey, ...r.move, order: r.order } : { hostKey: r.hostKey, ...r.undo };
        const a = await tryRequest<{ undo?: unknown }>('plan:move', payload, { timeoutMs: REQUEST_TIMEOUT_MS });
        if (a.ok) return tell({ is: 'applied', undo: parseUndo(a.value?.undo) });
        const sure = a.error.code === 'backend';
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
        overview.refresh({ reread: true }), machines.refresh({ anew: true }), accounts.refresh({ anew: true }), backlog.refresh({ anew: true }), work?.source.refresh({ reread: true })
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

// ---- which page is open ------------------------------------------------------------------------------------------------

export type PlanPage = 'overview' | 'project' | 'days';
interface PlanPlace { page: PlanPage; projectKey: string | null; pieceId: string | null }
const MAX_BACK = 20;

let place = $state.raw<PlanPlace | null>(null);
let earlier = $state.raw<PlanPlace[]>([]);

/** The planning page over the desktop: which one, and what of it is picked. */
export const planView = {
  get isOpen(): boolean { return place !== null; },
  get page(): PlanPage | null { return place?.page ?? null; },
  /** The window's key of the project that is shown (`project`). */
  get projectKey(): string | null { return place?.projectKey ?? null; },
  /** The piece, or on `days` the backlog item, whose detail is open. */
  get pieceId(): string | null { return place?.pieceId ?? null; },
  get canGoBack(): boolean { return earlier.length > 0; },
  open(page: PlanPage, at: { projectKey?: string | null; pieceId?: string | null } = {}) {
    const next: PlanPlace = { page, projectKey: at.projectKey ?? null, pieceId: at.pieceId ?? null };
    if (place && (place.page !== next.page || place.projectKey !== next.projectKey)) earlier = [...earlier, place].slice(-MAX_BACK);
    place = next;
  },
  /** Opens or closes a detail on the page that is open. It is no step to go back over. */
  pick(pieceId: string | null) {
    if (place) place = { ...place, pieceId };
  },
  back() {
    const to = earlier[earlier.length - 1];
    if (!to) return;
    earlier = earlier.slice(0, -1);
    place = to;
  },
  /** Every way out: one press, and nothing is asked. A preview that was not used is let go. */
  close() {
    place = null;
    earlier = [];
    projectPlanStore.cancelMove();
  }
};
