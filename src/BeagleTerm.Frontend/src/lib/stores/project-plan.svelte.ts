/**
 * The planning screens' data: what every connected host answers to `plan:*`, parsed and merged for the window. The daemons
 * decide; this holds their last good answers, asks again while somebody looks, and carries a move of the backlog through its
 * preview (plan-move.ts). Which page is open is plan-view.svelte.ts.
 *
 * A read is asked while something shows it: a viewer `start()`s the reads it needs (counted) and stops them. Nothing is
 * asked while no viewer is there or nobody can see the window.
 */
import { flushSync, untrack } from 'svelte';
import { LINK_DOWN_CODE } from './late-delivery';
import { tryRequest, type RpcError } from './rpc';
import { MAY_NOT_MOVE, planAccess } from './plan-access.svelte';
import { REQUEST_TIMEOUT_MS, answerOf, createSource, type Source } from './plan-source.svelte';
import { NO_MOVE, isBusy, isFromBefore, step, type MoveEvent, type MoveRequest, type PlanMove } from './plan-move';
import { readingOf } from '$lib/utils/plan-pace';
import { withNeedsYou } from '$lib/utils/needs-you-list';
import { needsYou } from './needs-you.svelte';
import { parseAccounts, parseBacklogPlan, parseMachines, parseOverview, parseUndo, parseWork } from '$lib/utils/project-plan-parse';
import {
  backlogLines, mergeAccounts, mergeMachines, mergeOverviews, silentHosts, sourcesOf, type FromHost, type PlanAccount, type PlanLine, type PlanMachine, type PlanOverview,
  type PlanProject, type PlanSource
} from '$lib/utils/project-plan';
import type { AccountsResult, BacklogMove, BacklogPlan, MachinesResult, OverviewResult, PlanHost, WorkResult } from '$lib/types/project-plan';

export type PlanRead = 'overview' | 'machines' | 'accounts' | 'backlog';
export const PLAN_READS: readonly PlanRead[] = ['overview', 'machines', 'accounts', 'backlog'];

export const PLAN_POLL_MS: Record<PlanRead | 'work', number> = { overview: 15_000, machines: 15_000, backlog: 15_000, work: 15_000, accounts: 60_000 };
/** A piece says which goal it is under, so a change of the goals is a change of these answers. */
const GOALS_CHANGED = ['goal:changed'];
const NOT_CONNECTED = 'The host is not connected';
/** Refusals that say nothing about the move itself: the host was not asked, or could not write it down. */
const MAY_ASK_AGAIN: readonly unknown[] = [LINK_DOWN_CODE, 'not-connected', 'not-saved'];
const noAnswer = (h: FromHost, error: string): PlanHost<never> => ({ hostKey: h.hostKey, label: h.hostLabel, kind: '', result: null, error, unsupported: false });
const asked = (reread: boolean) => (reread ? { refresh: true } : {});

function createProjectPlanStore() {
  let move = $state.raw<PlanMove>(NO_MOVE);

  const overview = createSource<OverviewResult>((re) => answerOf('plan:overview', asked(re), parseOverview), PLAN_POLL_MS.overview, {
    reading: readingOf,
    changedBy: GOALS_CHANGED,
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

  const read = $derived(mergeOverviews(overview.hosts));
  needsYou.alsoRead(() => overview.hosts.map((h) => ({ ...h, result: h.result && h.result.attention })));
  /** What needs the user is the window's one list, the same as in its bar; the phone has only its read. */
  const merged = $derived.by(() => {
    const list = needsYou.list;
    return read && list ? withNeedsYou(read, list) : read;
  });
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
    }, PLAN_POLL_MS.work, { changedBy: GOALS_CHANGED });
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
        const why = (a.error.payload as { code?: unknown } | undefined)?.code;
        if (a.error.code === 'backend' && why === 'forbidden') {
          planAccess.refused();
          return tell({ is: 'refused', sure: true, again: false, text: `${r.do === 'move' ? 'Nothing was moved.' : 'The move was not undone.'} ${MAY_NOT_MOVE}` });
        }
        const again = MAY_ASK_AGAIN.includes(why);
        if (why === LINK_DOWN_CODE) {
          return tell({ is: 'refused', sure: true, again, text: `${r.do === 'move' ? 'Nothing was moved.' : 'The move was not undone.'} This window has no connection to BeagleTerm at the moment.` });
        }
        // The backend says `no-word` when the host was asked and gave no answer.
        const sure = a.error.code === 'backend' && why !== 'no-word';
        tell({ is: 'refused', sure, again, text: sure ? a.error.message : 'No answer came, so it is not known whether this was done. The line is being read again.' });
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
        overview.refresh({ reread: true }), machines.refresh({ anew: true }), accounts.refresh({ anew: true }), backlog.refresh({ anew: true }), needsYou.refresh(),
        work?.source.watched ? work.source.refresh({ reread: true }) : undefined
      ]);
    },
    /** The pieces once more, after a change that they show. An ask that is out may be from before it. */
    async rereadPieces(): Promise<void> {
      await Promise.all([overview, work?.source].map((x) => (x?.watched ? x.refresh({ anew: true }) : undefined)));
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
