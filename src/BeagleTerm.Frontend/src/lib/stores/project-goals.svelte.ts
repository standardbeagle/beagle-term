/**
 * The user's goals: what every connected host answers to `goal:list`, made into the window's one list, and the changes the user
 * makes. Each host keeps its own copy; the backend carries a change to the others (GoalCarrier.cs).
 *
 * An answer that was asked before a change may come after it. So what a change wrote is laid over the answers: a goal until an
 * answer has it as new, and a piece's choice for as long as the piece still shows a choice from before.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { planAccess, MAY_NOT_GOALS } from './plan-access.svelte';
import { REQUEST_TIMEOUT_MS, createSource } from './plan-source.svelte';
import { projectPlanStore } from './project-plan.svelte';
import { behindWords, dayText, goalGroups, isNewer, isOpen, newestGoals, replacedVersions, wholeProjects, type GoalGroups, type PlanGoal } from '$lib/utils/plan-goals';
import { hostInText, hostLabelOf } from '$lib/utils/host-name';
import { parseBehind, parseGoalChange, parseGoalHistory, parseGoalRefusal, parseGoals, type HostBehind } from '$lib/utils/project-goals-parse';
import { parseHosts } from '$lib/utils/project-plan-parse';
import type { FromHost, PlanPiece, PlanProject } from '$lib/utils/project-plan';
import type { PlanHost } from '$lib/types/project-plan';
import type { Goal, GoalChange, GoalLink, GoalRefusal, GoalSuggestion, GoalsResult } from '$lib/types/project-goals';

export const GOALS_POLL_MS = 60_000;
/** The host a goal is made on when it is made for no piece. */
const HERE = 'local';

/** A piece's choice as the window wrote it. `over`: the choices from before, one of which the piece may still show. */
interface Written { over: ReadonlySet<string | null>; link: GoalLink; hostKey: string }

/** What a failed change was about, so that it is said there: a goal's id, a piece (`pieceKey`), or `new`. `now`: the goal as `text` tells it. */
export interface GoalFault { at: string; text: string; now?: Goal }

/** The one change that can be taken back. */
type Undo = { at: string; text: string; hostKey: string } & ({ is: 'restore'; goal: Goal } | { is: 'link'; project: PlanProject; pieceId: string; goalId: string; seen: string | null });

type Answer = { ok: true; hostKey: string; wrote: GoalChange } | { ok: false; text: string; refusal: GoalRefusal };

export const NEW_GOAL = 'new';
export const pieceKey = (project: Pick<PlanProject, 'key'>, piece: Pick<PlanPiece, 'id'>): string => `${project.key} ${piece.id}`;
const sentence = (text: string) => (/[.!?]$/.test(text) ? text : `${text}.`);

function createProjectGoalsStore() {
  let behind = $state.raw<HostBehind[]>([]);
  let goalsWritten = $state.raw<ReadonlyMap<string, { goal: Goal; hostKey: string; n: number }>>(new Map());
  let linksWritten = $state.raw<ReadonlyMap<string, Written>>(new Map());
  /** Suggestions that were taken or refused here: an older answer still has them. */
  let settled = $state.raw<ReadonlySet<string>>(new Set());
  let fault = $state.raw<GoalFault | null>(null);
  let undo = $state.raw<Undo | null>(null);
  let said = $state('');
  /** What is being changed; one change at a time. */
  let busy = $state<string | null>(null);
  let turn = 0;
  let changes = 0;
  /** The hosts' own words in the answer that is being taken, and the changes that were made before it was asked. */
  let answer: { hosts: PlanHost<GoalsResult>[]; asOf: number } | null = null;

  const source = createSource<GoalsResult>(async () => {
    const [mine, asOf] = [turn, changes];
    const r = await tryRequest<unknown>('goal:list', {}, { timeoutMs: REQUEST_TIMEOUT_MS });
    if (!r.ok) throw r.error;
    const hosts = parseHosts(r.value, parseGoals);
    if (mine === turn) { keepBehind(r.value); answer = { hosts, asOf }; }
    return hosts;
  }, GOALS_POLL_MS, {
    changedBy: ['goal:changed'],
    // Once the answer is on screen: a new goal that is let go before that is nowhere for a moment, and what is open of it closes.
    taken: () => { if (answer) letGo(answer.hosts, answer.asOf); answer = null; }
  });

  /**
   * An answer that was asked after a change is the host's own word on it, also when the goal is not in it any more. A deletion
   * stays: a host that has not got it yet still lists the goal.
   */
  function letGo(hosts: PlanHost<GoalsResult>[], asOf: number) {
    const told = new Set(hosts.filter((h) => h.result?.store === 'ok' && h.error === null).map((h) => h.hostKey));
    const kept = [...goalsWritten].filter(([, w]) => w.goal.deleted || w.n > asOf || !told.has(w.hostKey));
    if (kept.length < goalsWritten.size) goalsWritten = new Map(kept);
  }

  function keepBehind(answer: unknown) {
    const next = parseBehind(answer);
    if (JSON.stringify(next) !== JSON.stringify(behind)) { behind = next; flushSync(); }
  }

  const newest = $derived(newestGoals(source.hosts, goalsWritten));
  const goals = $derived(newest.filter((g) => !g.goal.deleted));
  const deleted = $derived(new Set(newest.filter((g) => g.goal.deleted).map((g) => g.goal.id)));
  const byId = $derived(new Map(goals.map((g) => [g.goal.id, g])));

  // ---- what a change wrote --------------------------------------------------------------------------------------------------
  function keepGoals(hostKey: string, wrote: Goal[]) {
    const next = new Map(goalsWritten);
    changes++;
    for (const goal of wrote) {
      const prior = next.get(goal.id);
      if (!prior || isNewer(goal, prior.goal)) next.set(goal.id, { goal, hostKey, n: changes });
    }
    goalsWritten = next;
  }

  function keepLink(at: string, seen: string | null, hostKey: string, link: GoalLink) {
    const prior = linksWritten.get(at);
    const goesOn = prior !== undefined && (prior.link.version ?? null) === seen;
    linksWritten = new Map(linksWritten).set(at, { over: new Set([...(goesOn ? prior.over : []), seen]), link, hostKey });
  }

  /** A piece with the goal as it is now, by its own answer or by what was chosen here since. */
  function withGoal(project: PlanProject, p: PlanPiece): PlanPiece {
    const w = linksWritten.get(pieceKey(project, p));
    const mine = w?.over.has(p.goalChoice) ? w : null;
    const id = mine ? mine.link.goalId : (p.goal?.id ?? null);
    const known = id === null ? undefined : byId.get(id);
    const gone = id !== null && deleted.has(id);
    const suggestions = p.suggestions.filter((s) => !settled.has(`${s.hostKey} ${s.id}`) && (id === null || s.goalId !== id));
    if (!mine && !known && !gone && suggestions.length === p.suggestions.length) return p;
    const goal = known ? { id: known.goal.id, title: known.goal.title, state: known.goal.state, dueOn: known.goal.dueOn ?? null } : gone || mine ? null : p.goal;
    return { ...p, goal, suggestions, ...(mine ? { goalChoice: mine.link.version ?? null, goalHost: mine.hostKey } : {}) };
  }

  const withGoals = (p: PlanProject): PlanProject => ({ ...p, pieces: p.pieces.map((x) => withGoal(p, x)) });
  const projects = $derived((projectPlanStore.overview?.projects ?? []).map(withGoals));
  const groupsFrom = (list: PlanProject[]) => goalGroups(goals, list.flatMap((project) => project.pieces.map((piece) => ({ project, piece }))));
  const groups = $derived(groupsFrom(projects));
  const whole = $derived(wholeProjects(projects, new Set(projectPlanStore.silent('overview').map((h) => h.hostKey))));

  // ---- making a change -------------------------------------------------------------------------------------------------------
  async function ask(type: string, hostKey: string, args: Record<string, unknown>): Promise<Answer> {
    const r = await tryRequest<unknown>(type, { hostKey, ...args }, { timeoutMs: REQUEST_TIMEOUT_MS });
    if (r.ok) {
      keepBehind(r.value);
      return { ok: true, hostKey, wrote: parseGoalChange(r.value) };
    }
    const refusal = r.error.code === 'backend' ? parseGoalRefusal(r.error.payload) : { reason: 'no-word', goal: null, link: null };
    if (refusal.reason === 'forbidden') return { ok: false, text: `Nothing was changed. ${MAY_NOT_GOALS}`, refusal };
    // The backend says `no-word` when the host was asked and gave no answer.
    if (refusal.reason === 'no-word') return { ok: false, text: 'No answer came, so it is not known whether this was done. The goals are being read again.', refusal };
    return { ok: false, text: sentence(r.error.message), refusal };
  }

  /** One change at a time, and only from the window. What it says stays until the next one is tried. */
  async function change<T>(at: string, act: () => Promise<T>): Promise<T | null> {
    if (busy !== null || !planAccess.mayManage) return null;
    busy = at;
    fault = null;
    said = '';
    const mine = turn;
    try {
      return await act();
    } finally {
      if (mine === turn) {
        busy = null;
        flushSync();
        void source.refresh({ anew: true });
        void projectPlanStore.rereadPieces();
      }
    }
  }

  const fail = (at: string, text: string, now?: Goal): false => { fault = { at, text, now }; return false; };

  /** A goal that was changed meanwhile: it is shown as it is now, and the user chooses again. */
  function failGoal(at: string, hostKey: string, a: Answer & { ok: false }): false {
    const now = a.refusal.goal;
    if (now) keepGoals(hostKey, [now]);
    if (a.refusal.reason === 'changed' && now) {
      const day = dayText(now.dueOn, Date.now());
      return fail(at, `It was changed meanwhile, so nothing was done. It is “${now.title}” now, ${day ? `its day is ${day}` : 'without a day'}${now.state === 'done' ? ', and done' : ''}. Look at it, and choose again.`, now);
    }
    return fail(at, a.text);
  }

  /** `seen`: what the page showed as the piece's choice. */
  function failLink(at: string, seen: string | null, hostKey: string, a: Answer & { ok: false }): false {
    const now = a.refusal.link;
    if (a.refusal.goal) keepGoals(hostKey, [a.refusal.goal]);
    if (now) keepLink(at, seen, hostKey, now);
    if (a.refusal.reason === 'changed' && now) {
      const title = now.goalId === null ? null : byId.get(now.goalId)?.goal.title;
      const is = now.goalId === null ? 'It is under no goal now.' : title ? `It is under “${title}” now.` : 'It is under another goal now.';
      return fail(at, `Its goal was changed meanwhile, so nothing was done. ${is} Look at it, and choose again.`);
    }
    return fail(at, a.text);
  }

  const projectOn = (project: PlanProject, hostKey: string) => (project.parts.find((p) => p.hostKey === hostKey) ?? project.parts[0])?.key ?? project.key;

  async function linkTo(project: PlanProject, p: PlanPiece, goalId: string | null, before = ''): Promise<GoalLink | null> {
    const at = pieceKey(project, p);
    const seen = p.goalChoice;
    const args = { project: projectOn(project, p.goalHost), piece: p.id, seen };
    const a = goalId === null ? await ask('goal:unlink', p.goalHost, args) : await ask('goal:link', p.goalHost, { id: goalId, ...args });
    if (!a.ok) {
      failLink(at, seen, p.goalHost, a);
      if (before && fault) fault = { at, text: `${before} ${fault.text}` };
      return null;
    }
    keepGoals(a.hostKey, a.wrote.goals);
    const link = a.wrote.links[0] ?? null;
    if (link) keepLink(at, seen, a.hostKey, link);
    return link;
  }

  async function make(hostKey: string, title: string, dueOn: string | null, at: string): Promise<Goal | null> {
    const a = await ask('goal:create', hostKey, { title, dueOn });
    if (!a.ok) return failGoal(at, hostKey, a), null;
    keepGoals(a.hostKey, a.wrote.goals);
    return a.wrote.goals[0] ?? null;
  }

  async function edit(g: PlanGoal, args: { title?: string; dueOn?: string | null; state?: 'open' | 'done' }, words: string): Promise<boolean> {
    const at = g.goal.id;
    return (await change(at, async () => {
      // Read from another host while the form was open. The host asked here may not have it yet, and would take this for the newer one.
      const newest = byId.get(at);
      if (newest && isNewer(newest.goal, g.goal)) return failGoal(at, newest.hostKey, { ok: false, text: '', refusal: { reason: 'changed', goal: newest.goal, link: null } });
      // The day is always said: a change that leaves it out would be one that takes it away.
      const { dueOn = g.goal.dueOn ?? null, ...rest } = args;
      const a = await ask('goal:edit', g.hostKey, { id: at, revision: g.goal.revision, dueOn, ...rest });
      if (!a.ok) return failGoal(at, g.hostKey, a);
      keepGoals(a.hostKey, a.wrote.goals);
      said = words;
      return true;
    })) ?? false;
  }

  return {
    get goals(): PlanGoal[] { return goals; },
    get open(): PlanGoal[] { return goals.filter(isOpen); },
    goal: (id: string | null): PlanGoal | null => (id === null ? null : (byId.get(id) ?? null)),
    /** A host has answered. */
    get loaded(): boolean { return source.loaded; },
    /** Why the last ask did not come through; what was read before stays. */
    get error(): string | null { return source.error; },
    /** The hosts whose goals are not on screen, and why. */
    get unread(): Array<FromHost & { text: string }> {
      return source.hosts.flatMap((h) => {
        const { result: r } = h;
        const text = r && r.store !== 'ok' ? (r.text ?? 'Its goals could not be read')
          : r === null && !h.away ? (h.unsupported ? 'It needs a newer BeagleTerm to keep goals' : (h.error ?? 'It gave no answer')) : null;
        return text === null ? [] : [{ hostKey: h.hostKey, hostLabel: hostLabelOf(h.hostKey, h.label), text: sentence(text) }];
      });
    },
    /** At least one host can say what goals there are, so "none" means none. */
    get readable(): boolean { return source.hosts.some((h) => h.result?.store === 'ok'); },
    /** Who has not got the last changes: "cellar gets it when it is connected again". */
    get behind(): string[] {
      const names = (connected: boolean) => behind.filter((h) => h.connected === connected).map((h) => hostInText(hostLabelOf(h.hostKey, h.label)));
      return [behindWords(names(false), false), behindWords(names(true), true)].flatMap((w) => w ?? []);
    },
    withGoal,
    /** The projects of the overview, their pieces with the goals they are under now. */
    get projects(): PlanProject[] { return projects; },
    /** Every open piece under its goal. `also`: a project whose page has read more of its pieces than the overview has. */
    groupsOf: (also?: PlanProject | null): GoalGroups => (also ? groupsFrom([...projects.filter((p) => p.key !== also.key), also]) : groups),
    /** The projects whose open pieces are all known (goalProgress). */
    get whole(): ReadonlySet<string> { return whole; },
    /** Why no goal can be chosen on a host; null when one can. */
    whyNot(hostKey: string): string | null {
      const h = source.hosts.find((x) => x.hostKey === hostKey);
      if (h?.result?.store === 'ok') return null;
      if (!h) return source.error ?? (source.loaded ? 'Its computer is not connected.' : 'Reading your goals');
      return sentence(h.result?.text ?? (h.away ? 'Its computer is not connected' : h.unsupported ? 'Its computer needs a newer BeagleTerm to keep goals' : (h.error ?? 'Its goals could not be read')));
    },
    /** What a merge replaced of a goal. Null when no host could say. */
    async replaced(goal: Goal): Promise<Goal[] | null> {
      const r = await tryRequest<unknown>('goal:history', { id: goal.id }, { timeoutMs: REQUEST_TIMEOUT_MS });
      return r.ok ? replacedVersions(parseHosts(r.value, parseGoalHistory), goal) : null;
    },

    get busy(): string | null { return busy; },
    faultAt: (at: string): string | null => (fault?.at === at ? fault.text : null),
    /** The goal as the fault there tells it: what the user has read now, and the next change is made to. */
    toldAt: (at: string): Goal | null => (fault?.at === at ? (fault.now ?? null) : null),
    /** For a screen reader: what was done. */
    get said(): string { return said; },
    get undoable(): { text: string } | null { return undo; },
    get undoFault(): string | null { return fault?.at === 'undo' ? fault.text : null; },

    /** Shows the goals: they are asked for until the returned stop is called. */
    start: (): (() => void) => source.start(),
    refresh: (): Promise<void> => source.refresh({ anew: true }),

    /** A goal of its own, on this computer. Its id, or null when it was not made. */
    async create(title: string, dueOn: string | null): Promise<string | null> {
      const made = await change(NEW_GOAL, () => make(HERE, title, dueOn, NEW_GOAL));
      if (made) said = `“${made.title}” was set.`;
      return made?.id ?? null;
    },
    /** A goal for a piece: made on the piece's host, then the piece is put under it. */
    async createFor(project: PlanProject, p: PlanPiece, title: string, dueOn: string | null): Promise<boolean> {
      return (await change(pieceKey(project, p), async () => {
        const made = await make(p.goalHost, title, dueOn, pieceKey(project, p));
        if (!made) return false;
        const link = await linkTo(project, p, made.id, `“${made.title}” was set, but this piece was not put under it.`);
        if (link) said = `Put under “${made.title}”.`;
        return link !== null;
      })) ?? false;
    },
    rename: (g: PlanGoal, title: string) => edit(g, { title }, 'The goal was renamed.'),
    setDay: (g: PlanGoal, dueOn: string | null) => edit(g, { dueOn }, dueOn ? 'Its day was changed.' : 'It has no day now.'),
    setDone: (g: PlanGoal, done: boolean) => edit(g, { state: done ? 'done' : 'open' }, done ? 'The goal is done.' : 'The goal is open again.'),
    async remove(g: PlanGoal): Promise<boolean> {
      const at = g.goal.id;
      return (await change(at, async () => {
        const a = await ask('goal:delete', g.hostKey, { id: at, revision: g.goal.revision });
        if (!a.ok) return failGoal(at, g.hostKey, a);
        keepGoals(a.hostKey, a.wrote.goals);
        const gone = a.wrote.goals.find((x) => x.id === at);
        undo = gone ? { is: 'restore', at, hostKey: a.hostKey, goal: gone, text: `“${gone.title}” was deleted. The work under it goes on.` } : null;
        return true;
      })) ?? false;
    },

    async put(project: PlanProject, p: PlanPiece, goalId: string): Promise<boolean> {
      return (await change(pieceKey(project, p), async () => {
        const link = await linkTo(project, p, goalId);
        if (link) said = `Put under “${byId.get(goalId)?.goal.title ?? 'the goal'}”.`;
        return link !== null;
      })) ?? false;
    },
    async takeOff(project: PlanProject, p: PlanPiece): Promise<boolean> {
      const was = p.goal;
      if (!was) return false;
      return (await change(pieceKey(project, p), async () => {
        const link = await linkTo(project, p, null);
        if (!link) return false;
        undo = {
          is: 'link', at: pieceKey(project, p), hostKey: p.goalHost, project, pieceId: p.id, goalId: was.id, seen: link.version ?? null, text: `“${p.title}” was taken off “${was.title}”.`
        };
        return true;
      })) ?? false;
    },
    /** An agent's idea, taken: it is made where it was made up. */
    async take(project: PlanProject, p: PlanPiece, s: PlanPiece['suggestions'][number]): Promise<boolean> {
      const at = pieceKey(project, p);
      return (await change(at, async () => {
        // Its host may know another choice than the one that is shown, and refuses then with that one.
        const a = await ask('goal:take', s.hostKey, { suggestion: s.id, seen: p.goalChoice });
        if (!a.ok) return failLink(at, p.goalChoice, s.hostKey, a);
        settled = new Set([...settled, `${s.hostKey} ${s.id}`]);
        keepGoals(a.hostKey, a.wrote.goals);
        const link = a.wrote.links[0];
        if (link) keepLink(at, p.goalChoice, a.hostKey, link);
        said = `Put under “${s.title}”.`;
        return true;
      })) ?? false;
    },
    async refuse(project: PlanProject, p: PlanPiece, s: GoalSuggestion & { hostKey: string }): Promise<boolean> {
      const at = pieceKey(project, p);
      return (await change(at, async () => {
        const a = await ask('goal:refuse', s.hostKey, { suggestion: s.id });
        if (!a.ok && a.refusal.reason !== 'not-found') return fail(at, a.text);
        settled = new Set([...settled, `${s.hostKey} ${s.id}`]);
        said = 'The suggestion was turned down.';
        return true;
      })) ?? false;
    },

    async undo(): Promise<boolean> {
      const u = undo;
      if (!u) return false;
      return (await change('undo', async () => {
        const a = u.is === 'restore' ? await ask('goal:restore', u.hostKey, { id: u.goal.id, revision: u.goal.revision })
          : await ask('goal:link', u.hostKey, { id: u.goalId, project: projectOn(u.project, u.hostKey), piece: u.pieceId, seen: u.seen });
        if (!a.ok) {
          if (u.is === 'restore') failGoal('undo', u.hostKey, a);
          else {
            failLink(u.at, u.seen, u.hostKey, a);
            if (fault) fault = { ...fault, at: 'undo' };
          }
          return false;
        }
        keepGoals(a.hostKey, a.wrote.goals);
        if (u.is === 'link' && a.wrote.links[0]) keepLink(u.at, u.seen, a.hostKey, a.wrote.links[0]);
        undo = null;
        said = u.is === 'restore' ? `“${u.goal.title}” is back.` : 'It is under its goal again.';
        return true;
      })) ?? false;
    },
    forgetUndo() {
      undo = null;
      if (fault?.at === 'undo') fault = null;
    },

    /** Test reset. */
    reset() {
      turn++;
      source.reset();
      answer = null;
      behind = []; goalsWritten = new Map(); linksWritten = new Map(); settled = new Set(); fault = null; undo = null; said = ''; busy = null;
    }
  };
}

export const projectGoalsStore = createProjectGoalsStore();
