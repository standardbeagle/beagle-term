/**
 * The goals on the planning screens, all pure: several hosts' copies made into one, the open pieces under each, how far a goal
 * is, and what a move of the backlog does to its day. Which goal a piece is under, when a piece is likely done and when a
 * goal's day is over are the daemons'.
 */
import { compareNames, count, dateText, wallClock, yearText } from './formats.svelte';
import { joined, plural } from './plan-words';
import { finishWords, from, likelyText, type FromHost, type PlanPiece, type PlanProject, type WhenWords } from './project-plan';
import { windowKeyOf } from './rail-projects';
import type { Goal, GoalHistory, GoalPiece, GoalsResult, WorkGoal } from '$lib/types/project-goals';
import type { BacklogPlan, LikelyRange, PlanHost } from '$lib/types/project-plan';

// ---- several hosts, one goal ---------------------------------------------------------------------------------------------

export interface PlanGoal {
  goal: Goal;
  /** The host whose copy is shown, the one to change it on. */
  hostKey: string;
  onHosts: FromHost[];
  /** When its day is over for the user; null: it has none. */
  dueBy: number | null;
  overdue: boolean;
  /** The work under it, whether or not something is still open there. `projectKey` is the window's. */
  pieces: Array<GoalPiece & { projectKey: string }>;
  /** Pieces that a host did not list. */
  unlisted: number;
}

/** Whether `a` holds over `b`: the higher revision, then the later change (types/project-goals.ts). */
export const isNewer = (a: Pick<Goal, 'revision' | 'changedAt'>, b: Pick<Goal, 'revision' | 'changedAt'>): boolean =>
  (a.revision - b.revision || a.changedAt - b.changedAt) > 0;

/**
 * Each goal once, as the host with its newest copy tells it, those that are deleted too: a host that has not heard of the
 * deletion still lists the goal, and its copy is the older one. `written`: the records that the window's own changes gave, which
 * hold until every host's answer is as new.
 */
export function newestGoals(hosts: PlanHost<GoalsResult>[], written: ReadonlyMap<string, { goal: Goal; hostKey: string }> = new Map()): PlanGoal[] {
  const by = new Map<string, PlanGoal>();
  for (const h of hosts) {
    for (const g of h.result?.goals ?? []) {
      const mine: PlanGoal = {
        goal: g.goal, hostKey: h.hostKey, onHosts: [from(h)], dueBy: g.dueBy, overdue: g.overdue,
        pieces: g.pieces.map((p) => ({ ...p, projectKey: windowKeyOf(p.project, h.hostKey) })), unlisted: g.piecesTotal - g.pieces.length
      };
      const prior = by.get(g.goal.id);
      if (!prior) { by.set(g.goal.id, mine); continue; }
      const top = isNewer(mine.goal, prior.goal) ? mine : prior;
      const known = new Set(prior.pieces.map(idOf));
      by.set(g.goal.id, {
        ...top, onHosts: [...prior.onHosts, ...mine.onHosts], unlisted: Math.max(prior.unlisted, mine.unlisted),
        pieces: [...prior.pieces, ...mine.pieces.filter((p) => !known.has(idOf(p)))]
      });
    }
  }
  for (const [id, w] of written) {
    const there = by.get(id);
    if (there && !isNewer(w.goal, there.goal)) continue;
    // The daemon says when a day is over; until it has, a changed day is only shown.
    const sameDay = there !== undefined && there.goal.dueOn === w.goal.dueOn;
    by.set(id, {
      pieces: [], unlisted: 0, onHosts: [], ...there, goal: w.goal, hostKey: w.hostKey,
      dueBy: sameDay ? there.dueBy : w.goal.dueOn ? endOfDay(w.goal.dueOn) : null, overdue: sameDay && there.overdue
    });
  }
  return [...by.values()].sort(byDay);
}

/** The goals there are. */
export const mergeGoals = (...of: Parameters<typeof newestGoals>): PlanGoal[] => newestGoals(...of).filter((g) => !g.goal.deleted);

const idOf = (p: { projectKey: string; piece: string }) => `${p.projectKey} ${p.piece}`;

function endOfDay(dueOn: string): number | null {
  const next = new Date(Date.parse(`${dueOn}T00:00:00Z`) + 86_400_000);
  if (Number.isNaN(next.getTime())) return null;
  return wallClock(next.toISOString().slice(0, 19));
}

/** By the day, those without one after them, then by name. */
function byDay(a: PlanGoal, b: PlanGoal): number {
  const [x, y] = [a.goal.dueOn ?? '~', b.goal.dueOn ?? '~'];
  return x < y ? -1 : x > y ? 1 : compareNames(a.goal.title, b.goal.title) || (a.goal.id < b.goal.id ? -1 : 1);
}

export const isOpen = (g: PlanGoal): boolean => g.goal.state !== 'done';

/** "Mar 20", with the year where it is another one. Null: it has no day. */
export function dayText(dueOn: string | null | undefined, now: number): string | null {
  if (!dueOn) return null;
  const at = wallClock(`${dueOn}T00:00:00`);
  return Number.isNaN(at) ? dueOn : dateText(at, yearText(at) !== yearText(now));
}

// ---- the open pieces under a goal -------------------------------------------------------------------------------------------

/** An open piece with its project. */
export interface PieceOf { project: PlanProject; piece: PlanPiece }

/** Everything a goal's list may call a piece: its own id, or a backlog item that is part of it. */
const namesOf = (p: PlanPiece): string[] => [p.id, ...p.backlog.map((b) => `item:${b.id}`)];

export interface GoalGroup { goal: PlanGoal; open: PieceOf[] }
export interface GoalGroups {
  /** By the day, then by name. */
  open: GoalGroup[];
  done: GoalGroup[];
  /** The open pieces that are under no goal. */
  none: PieceOf[];
}

/** A goal that only a piece tells of: the list of goals was read before it was made. */
const asToldBy = (p: PlanPiece, g: WorkGoal): PlanGoal => ({
  goal: { id: g.id, title: g.title, state: g.state, dueOn: g.dueOn ?? undefined, revision: 0, changedAt: 0, createdAt: 0 },
  hostKey: p.goalHost, onHosts: p.onHosts, dueBy: g.dueOn ? endOfDay(g.dueOn) : null, overdue: false, pieces: [], unlisted: 0
});

/**
 * The goals without the pieces that are open elsewhere now. A host that is away, or was asked before a piece was moved, still
 * lists it under its earlier goal, where it is neither open nor done.
 */
function withoutMoved(goals: PlanGoal[], pieces: PieceOf[]): PlanGoal[] {
  const openUnder = new Map(pieces.flatMap(({ project, piece }) => namesOf(piece).map((n) => [idOf({ projectKey: project.key, piece: n }), piece.goal?.id ?? null] as const)));
  return goals.map((g) => {
    const pieces = g.pieces.filter((p) => { const at = openUnder.get(idOf(p)); return at === undefined || at === g.goal.id; });
    return pieces.length < g.pieces.length ? { ...g, pieces } : g;
  });
}

export function goalGroups(goals: PlanGoal[], pieces: PieceOf[]): GoalGroups {
  const under = new Map<string, PieceOf[]>();
  const none: PieceOf[] = [];
  const all = new Map(withoutMoved(goals, pieces).map((g) => [g.goal.id, g]));
  for (const p of pieces) {
    const { goal } = p.piece;
    if (!goal) { none.push(p); continue; }
    if (!all.has(goal.id)) all.set(goal.id, asToldBy(p.piece, goal));
    under.set(goal.id, [...(under.get(goal.id) ?? []), p]);
  }
  const groups = [...all.values()].sort(byDay).map((goal) => ({ goal, open: under.get(goal.goal.id) ?? [] }));
  return { open: groups.filter((g) => isOpen(g.goal)), done: groups.filter((g) => !isOpen(g.goal)), none };
}

// ---- what is open beside the page --------------------------------------------------------------------------------------------

/** The form for a new goal, and a goal, as what is picked on a page (plan-view.svelte.ts). No piece is called so. */
export const NEW_GOAL_PICK = 'new-goal';
export const goalPick = (id: string): string => `goal:${id}`;
export const pickedGoal = (pick: string | null, g: GoalGroups): GoalGroup | null =>
  pick === null ? null : ([...g.open, ...g.done].find((x) => goalPick(x.goal.goal.id) === pick) ?? null);

/** The groups with something open in one project, with what else of theirs is in it. */
export const groupsIn = (groups: GoalGroup[], projectKey: string): GoalGroup[] => groups.flatMap((g) => {
  const open = g.open.filter((x) => x.project.key === projectKey);
  return open.length === 0 ? [] : [{ open, goal: { ...g.goal, pieces: g.goal.pieces.filter((p) => p.projectKey === projectKey), unlisted: 0 } }];
});

/** What a merge replaced, each version once, the last change first. */
export function replacedVersions(hosts: Array<PlanHost<GoalHistory>>, now: Goal): Goal[] {
  const by = new Map(hosts.flatMap((h) => h.result?.versions ?? []).map((g) => [g.version ?? `${g.revision} ${g.changedAt}`, g]));
  by.delete(now.version ?? `${now.revision} ${now.changedAt}`);
  return [...by.values()].sort((a, b) => b.changedAt - a.changedAt);
}

// ---- how far a goal is --------------------------------------------------------------------------------------------------------

export interface GoalProgress {
  /** Every piece that is known to be under it. */
  total: number;
  /** Nothing is open there any more. */
  closed: number;
  /** Pieces of which no host says now whether they are open: their project is not here, or was listed in part. */
  unsure: number;
}

/** `whole`: the projects, by the window's key, whose open pieces are all listed. */
export function goalProgress(g: GoalGroup, whole: ReadonlySet<string>): GoalProgress {
  const names = new Set(g.open.flatMap(({ project, piece }) => namesOf(piece).map((n) => idOf({ projectKey: project.key, piece: n }))));
  const choices = new Set(g.open.flatMap(({ piece }) => piece.goalChoice ?? []));
  const rest = g.goal.pieces.filter((p) => !names.has(idOf(p)) && !(p.choice !== null && choices.has(p.choice)));
  const closed = rest.filter((p) => whole.has(p.projectKey)).length;
  return { total: g.open.length + rest.length + g.goal.unlisted, closed, unsure: rest.length - closed + g.goal.unlisted };
}

/** The projects whose every open piece is on screen, as each of their hosts told it just now. */
export const wholeProjects = (projects: PlanProject[], silent: ReadonlySet<string>): Set<string> =>
  new Set(projects.filter((p) => p.piecesTotal <= p.pieces.length && !p.counts.atLeast.includes('piecesTotal') && p.parts.every((x) => !silent.has(x.hostKey))).map((p) => p.key));

/** "0 of 5 pieces done". The daemons say what is open, and not how the rest ended: a closed one may have been dropped. */
export function progressWords(p: GoalProgress): string {
  if (p.total === 0) return 'Nothing is under it yet';
  const words = p.closed === p.total ? (p.total === 1 ? 'Its one piece is done or dropped' : `All ${count(p.total)} pieces done or dropped`)
    : `${count(p.closed)} of ${plural(p.total, 'piece', 'pieces')} done${p.closed > 0 ? ' or dropped' : ''}`;
  return p.unsure > 0 ? `${words}, ${count(p.unsure)} not known now` : words;
}

/** Nothing moves it on now, so it has no time (finishWords). */
const stands = (p: PlanPiece): boolean => p.stage?.state === 'waits-for-user' || p.stage?.state === 'stalled' || p.stage?.unattended === true;

/** When a piece is likely done, where the page gives it a time at all. */
export function pieceEnd(p: PlanPiece): LikelyRange | null {
  return !stands(p) && p.finish?.state === 'estimated' && p.finish.mostBy !== null ? { halfBy: p.finish.halfBy, mostBy: p.finish.mostBy } : null;
}

/** The end of the last of them: the parts go on beside each other. */
function lastOf(ends: LikelyRange[]): LikelyRange | null {
  if (ends.length === 0) return null;
  const top = (l: Array<number | null>) => l.reduce<number | null>((a, b) => (b === null ? a : a === null ? b : Math.max(a, b)), null);
  return { halfBy: top(ends.map((e) => e.halfBy)), mostBy: top(ends.map((e) => e.mostBy)) };
}

/** When the last piece of a goal is expected. Pieces without a time come first: a time beside them would hide them. */
export function goalWhen(g: GoalGroup, p: GoalProgress, now: number): WhenWords {
  if (g.open.length + p.unsure === 0) return { main: p.total === 0 ? 'No time yet' : 'Nothing is open', basis: null, tone: 'quiet' };
  const timed = g.open.filter((x) => pieceEnd(x.piece) !== null);
  const last = lastOf(timed.map((x) => pieceEnd(x.piece)!));
  const range = likelyText(last, now);
  const without = g.open.length - timed.length + p.unsure;
  const risk = g.goal.dueBy !== null && (g.goal.overdue || (last?.mostBy ?? 0) > g.goal.dueBy);
  if (without > 0) {
    return { main: `${plural(without, 'piece has', 'pieces have')} no time yet`, basis: range ? `the ${timed.length === 1 ? 'other' : 'others'} ${range === 'by now' ? 'may be done by now' : range}` : null, tone: risk ? 'trouble' : 'quiet' };
  }
  const latest = timed.reduce((a, b) => (pieceEnd(b.piece)!.mostBy! > pieceEnd(a.piece)!.mostBy! ? b : a));
  return { main: range === 'by now' ? 'May be done by now' : (range ?? 'No time yet'), basis: finishWords(latest.piece, now).basis, tone: risk ? 'trouble' : 'plain' };
}

/** What stands in the way of its day. Null: nothing that is known, or it has none. */
export function goalRisk(g: GoalGroup, now: number): string | null {
  const { dueBy, overdue } = g.goal;
  if (dueBy === null || !isOpen(g.goal)) return null;
  if (overdue || dueBy <= now) return 'Its day is over';
  const last = lastOf(g.open.flatMap(({ piece }) => pieceEnd(piece) ?? []));
  return last?.mostBy != null && last.mostBy > dueBy ? 'May miss its day' : null;
}

// ---- what a move of the backlog does to the goals ------------------------------------------------------------------------------

export interface GoalMoveLine { id: string; text: string; tone: 'trouble' | 'plain' }

/** One goal's end with the backlog in one order. */
function endWith(g: GoalGroup, items: ReadonlyMap<string, BacklogPlan['items'][number]>) {
  const seen = new Set<string>();
  const parts = g.open.map(({ piece }) => {
    const its = piece.backlog.flatMap((b) => { const i = items.get(b.id); return i ? [i] : []; });
    for (const i of its) seen.add(i.id);
    // Work that has begun is measured by its first commit; its place in the line says only when the agent is done.
    const end = stands(piece) ? null : pieceEnd(piece) ?? lastOf(its.flatMap((i) => (i.ends?.mostBy != null ? [i.ends] : [])));
    return { end, moved: its.some((i) => i.effect !== null) };
  });
  // Items that wait and are not a piece on screen yet.
  for (const p of g.goal.pieces) {
    const item = p.piece.startsWith('item:') ? items.get(p.piece.slice(5)) : undefined;
    if (item && !seen.has(item.id)) parts.push({ end: item.ends?.mostBy != null ? item.ends : null, moved: item.effect !== null });
  }
  const timed = parts.flatMap((p) => p.end ?? []);
  return { last: lastOf(timed), without: parts.length - timed.length, moved: parts.some((p) => p.moved) };
}

/**
 * Which goals would miss their day with this move that make it now, and which would make it again. Both ends are from the times
 * that the two answers of the daemon carry. `sure`: false where the pieces of a goal are not all known.
 */
export function goalsOfMove(groups: GoalGroup[], real: BacklogPlan[], preview: BacklogPlan[], now: number, isWhole: (g: GoalGroup) => boolean = () => true): GoalMoveLine[] {
  const itemsOf = (plans: BacklogPlan[]) => new Map(plans.flatMap((p) => p.items).map((i) => [i.id, i]));
  const [was, will] = [itemsOf(real), itemsOf(preview)];
  return groups.filter((g) => g.goal.dueBy !== null && isOpen(g.goal)).flatMap((g): GoalMoveLine[] => {
    const [a, b] = [endWith(g, was), endWith(g, will)];
    const due = g.goal.dueBy!;
    const misses = (e: typeof a) => e.last?.mostBy != null && e.last.mostBy > due;
    const name = `${g.goal.goal.title} (${dayText(g.goal.goal.dueOn, now)})`;
    const open = b.without > 0 ? `${plural(b.without, 'piece', 'pieces')} of it ${b.without === 1 ? 'has' : 'have'} no time yet` : isWhole(g) ? null : 'not all of its pieces are known now';
    const ends = likelyText(b.last, now);
    if (misses(b) && !misses(a)) return [{ id: g.goal.goal.id, tone: 'trouble', text: `${name} may miss its day: ${b.without > 0 ? 'what has a time' : 'its last piece'} is done ${ends}.` }];
    // Also a day that looks safe is not, while a piece has no time.
    if (!b.moved) return [];
    if (open) return misses(b) ? [] : [{ id: g.goal.goal.id, tone: 'plain', text: `Whether ${name} makes its day is not certain: ${open}.` }];
    return misses(a) && !misses(b) ? [{ id: g.goal.goal.id, tone: 'plain', text: `${name} makes its day again: its last piece is done ${ends}.` }] : [];
  });
}

// ---- choosing one -----------------------------------------------------------------------------------------------------------------

/** The open goals whose name has every word that was typed. */
export function goalsMatching(goals: PlanGoal[], typed: string): PlanGoal[] {
  const words = typed.toLocaleLowerCase().split(/\s+/).filter(Boolean);
  return goals.filter((g) => isOpen(g) && words.every((w) => g.goal.title.toLocaleLowerCase().includes(w)));
}

/** "cellar gets it when it is connected again". Null: every host has it. */
export function behindWords(names: string[], connected: boolean): string | null {
  if (names.length === 0) return null;
  const they = names.length > 1;
  return connected ? `${joined(names)} ${they ? 'have' : 'has'} not got it yet` : `${joined(names)} ${they ? 'get' : 'gets'} it when ${they ? 'they are' : 'it is'} connected again`;
}
