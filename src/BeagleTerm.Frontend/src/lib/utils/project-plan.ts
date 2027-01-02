/**
 * The planning screens' page-side rules, all pure: several hosts' answers made into the window's one, and the words for a
 * stage, a finish and a source's age. The daemon decides what a piece is doing, what waits for the user, the order and the
 * times; nothing here decides them again. What one daemon cannot know is that another host answered too, and that is
 * all that is settled here: one project, machine or account is shown once.
 */
import { clock, count, dateText, day, time, upTo } from './formats.svelte';
import { hostLabelOf } from './host-name';
import { joined } from './plan-words';
import { windowKeyOf } from './rail-projects';
import type {
  Account, AccountsResult, AttentionItem, BacklogPlan, LikelyRange, Machine, MachinesResult, OverviewCounts, OverviewResult, PlanHost, PlannedItem,
  PieceBacklogItem, PieceTerminal, ProjectOverview, SourceRead, StepId, WorkCorrection, WorkFinish, WorkLate, WorkPiece, WorkStage
} from '$lib/types/project-plan';
import type { GoalSuggestion } from '$lib/types/project-goals';

const MIN = 60_000;
const HOUR = 60 * MIN;

// ---- several hosts, one window ------------------------------------------------------------------------------------

export interface FromHost {
  hostKey: string;
  hostLabel: string;
  /** It gave no answer now: this is what it said earlier. */
  old?: true;
}

/** A piece, and every host that knows it. `hostKey` is the one whose word about it is shown, and the one to act on. */
export interface PlanPiece extends Omit<WorkPiece, 'pullRequests' | 'terminals' | 'backlog' | 'corrections' | 'suggestions'>, FromHost {
  onHosts: FromHost[];
  /** Each with the hosts that list it here: one may not have read GitHub, or have been told that it belongs elsewhere. */
  pullRequests: Array<WorkPiece['pullRequests'][number] & { onHosts: FromHost[] }>;
  /** Each with the host it runs on: a piece may have terminals on several. */
  terminals: Array<PieceTerminal & FromHost>;
  /** Each with the host whose backlog it is in. */
  backlog: Array<PieceBacklogItem & FromHost>;
  /** Each with the host it is kept on. */
  corrections: Array<WorkCorrection & Pick<FromHost, 'hostKey' | 'hostLabel'>>;
  /** Each with the host it was made on, the only one that can take it. */
  suggestions: Array<GoalSuggestion & Pick<FromHost, 'hostKey' | 'hostLabel'>>;
  /** The host whose `goal` and `goalChoice` are shown: the user's next choice is made there. */
  goalHost: string;
}

export interface PlanProject {
  /** The window's key (`windowKeyOf`), the one the sidebar groups by. */
  key: string;
  name: string;
  url: string | null;
  github: SourceRead;
  tasks: SourceRead;
  counts: OverviewCounts;
  next: ({ pieceId: string; title: string; finish: WorkFinish } & FromHost) | null;
  pieces: PlanPiece[];
  piecesTotal: number;
  /** Each host that has the project, with the key that host knows it by: what `plan:work` is asked with. */
  parts: Array<FromHost & { key: string }>;
}

export interface PlanAttentionItem extends AttentionItem, FromHost {
  /** The window's key of its project; null for one in no project. */
  projectKey: string | null;
  /** Seen by this window only (needs-you-list.ts): its key in the questions queue. */
  heldKey?: string;
}

export interface PlanOverview {
  /** The oldest moment that any of it is about. */
  at: number;
  reading: number;
  projects: PlanProject[];
  projectsTotal: number;
  needsYou: PlanAttentionItem[];
  needsYouTotal: number;
  forAgents: PlanAttentionItem[];
  forAgentsTotal: number;
  /** There may be more for agents than are counted. */
  forAgentsAtLeast: boolean;
  /** Live terminals of which it is not known what project they are in. */
  terminalsNotPlaced: number;
  projectsNotRead: number;
}

export const from = (h: PlanHost<unknown>): FromHost => ({ hostKey: h.hostKey, hostLabel: hostLabelOf(h.hostKey, h.label), ...(h.error !== null ? { old: true as const } : {}) });
const answered = <T>(hosts: PlanHost<T>[]) => hosts.filter((h): h is PlanHost<T> & { result: T } => h.result !== null);

/** Those that answered this time; all of them when none did. */
const heardNow = <T>(ok: Array<PlanHost<T> & { result: T }>) => (ok.some((h) => h.error === null) ? ok.filter((h) => h.error === null) : ok);

const UNDER_WAY = new Set(['working', 'checks-running', 'in-merge-queue']);
const isRunning = (p: WorkPiece) => UNDER_WAY.has(p.stage?.state ?? '');
const isQueued = (p: WorkPiece) => p.stage?.state === 'queued';
const isWaiting = (p: WorkPiece) => p.stage?.state === 'waits-for-user';
const isUnattended = (p: WorkPiece) => p.stage?.unattended === true;
export const isLate = (p: Pick<WorkPiece, 'late'>) => p.late?.state === 'late';

/** The daemon's own order of pieces, needed again once two hosts' lists are one. */
function pieceRank(p: WorkPiece): number {
  return isWaiting(p) ? 0 : isRunning(p) ? 1 : isQueued(p) ? 2 : 3;
}

const byId = <T, K>(lists: T[][], id: (t: T) => K): T[] => [...new Map(lists.flat().reverse().map((t) => [id(t), t])).values()].reverse();

/** The same piece from several hosts: the word of a host that answers now, of those the one where most happens to it, and the terminals of all of them. */
function mergePiece(same: PlanPiece[]): PlanPiece {
  if (same.length === 1) return same[0];
  const best = same.reduce((a, b) => ((Number(b.old ?? false) - Number(a.old ?? false) || pieceRank(b) - pieceRank(a)) < 0 ? b : a));
  const rest = [best, ...same.filter((p) => p !== best)];
  // A host that is silent now can't say that somebody is on it still, nor when it is done, nor that it is late.
  const heard = rest.filter((p) => !p.old || best.old);
  const attended = heard.some((p) => p.stage && !p.stage.unattended);
  // The goal and the choice it came from belong together: both from one host, one where the user chose.
  const chosen = rest.find((p) => p.goalChoice !== null) ?? best;
  return {
    ...best,
    stage: best.stage && attended ? { ...best.stage, unattended: false } : best.stage,
    finish: best.finish ?? heard.find((p) => p.finish)?.finish ?? null,
    // Late by one host is late, as in the count. A host without the piece's commits has no basis; one that has them does.
    late: heard.find(isLate)?.late ?? heard.find((p) => p.late && p.late.state !== 'no-basis')?.late ?? best.late ?? heard.find((p) => p.late)?.late ?? null,
    folders: [...new Set(rest.flatMap((p) => p.folders))],
    pullRequests: byId(rest.map((p) => p.pullRequests), (x) => x.number)
      .map((x) => ({ ...x, onHosts: rest.flatMap((p) => p.pullRequests.filter((y) => y.number === x.number).flatMap((y) => y.onHosts)) })),
    terminals: rest.flatMap((p) => p.terminals),
    earlier: rest.flatMap((p) => p.earlier),
    earlierTotal: rest.reduce((n, p) => n + p.earlierTotal, 0),
    backlog: rest.flatMap((p) => p.backlog),
    corrections: rest.flatMap((p) => p.corrections),
    issues: byId(rest.map((p) => p.issues), (x) => x.number),
    issuesMore: rest.some((p) => p.issuesMore),
    tasks: byId(rest.map((p) => p.tasks), (x) => x.id),
    goal: chosen.goal, goalChoice: chosen.goalChoice, goalHost: chosen.goalHost,
    suggestions: byId(rest.map((p) => p.suggestions), (x) => x.id),
    onHosts: rest.flatMap((p) => p.onHosts)
  };
}

/** Pieces of one project as its hosts sent them, each once. */
export function mergePieces(lists: PlanPiece[][]): PlanPiece[] {
  const same = new Map<string, PlanPiece[]>();
  for (const p of lists.flat()) same.set(p.id, [...(same.get(p.id) ?? []), p]);
  const merged = [...same.values()].map(mergePiece);
  return lists.length > 1 ? merged.sort((a, b) => pieceRank(a) - pieceRank(b)) : merged;
}

export const piecesFrom = (pieces: WorkPiece[], h: FromHost): PlanPiece[] => {
  const tag: FromHost = { hostKey: h.hostKey, hostLabel: h.hostLabel, ...(h.old ? { old: true } : {}) };
  const at = { hostKey: h.hostKey, hostLabel: h.hostLabel };
  return pieces.map((p) => ({
    ...p, ...tag, onHosts: [tag], goalHost: h.hostKey, pullRequests: p.pullRequests.map((r) => ({ ...r, onHosts: [tag] })), terminals: p.terminals.map((t) => ({ ...t, ...tag })), backlog: p.backlog.map((b) => ({ ...b, ...tag })),
    corrections: p.corrections.map((c) => ({ ...c, ...at })), suggestions: p.suggestions.map((s) => ({ ...s, ...at }))
  }));
};

/**
 * How many pieces there are of what several hosts sent in part: `least` when one of them did not list all of its own, as the
 * rest may be what another host has too. Then only what is listed, or what one host alone has, is sure.
 */
export function distinctTotal(parts: Array<{ pieces: WorkPiece[]; piecesTotal: number }>, listed: number): { n: number; least: boolean } {
  if (parts.length === 1) return { n: parts[0].piecesTotal, least: false };
  const cut = parts.some((p) => p.pieces.length < p.piecesTotal) && parts.filter((p) => p.piecesTotal > 0).length > 1;
  if (cut) return { n: Math.max(listed, ...parts.map((p) => p.piecesTotal)), least: true };
  return { n: parts.reduce((n, p) => n + p.piecesTotal - p.pieces.length, listed), least: false };
}

/** The read to show of several hosts': one that worked before one that did not, then the newest. */
export function bestRead<T>(list: T[], of: (t: T) => Pick<SourceRead, 'state' | 'readAt'>): T {
  const rank = (s: Pick<SourceRead, 'state' | 'readAt'>) => (s.state === 'ok' ? 0 : s.readAt !== null ? 1 : s.state !== null ? 2 : 3);
  return list.reduce((a, b) => (rank(of(b)) - rank(of(a)) || (of(a).readAt ?? 0) - (of(b).readAt ?? 0)) < 0 ? b : a);
}

/** Pieces that keep the same piece of another host from being what it is there: how many a host counts, and which of those it lists. */
interface Beats { count: (p: ProjectOverview) => number; is: (p: WorkPiece) => boolean }

const NONE: Beats = { count: () => 0, is: () => false };

/**
 * How many pieces of several hosts together are of one kind. `n` is exact unless a host counts pieces it does not list: such a
 * piece may be one that another host has too, or may say something else of a piece that another host lists. Then `n` is what is
 * sure for each reading of it. `beats`: the kinds that win over this one between hosts that are equally fresh (`mergePiece`);
 * null: none does. The word of a host that answers wins over a silent one's either way.
 */
function countOnce(parts: Array<{ host: FromHost; p: ProjectOverview }>, pieces: PlanPiece[], n: (c: OverviewCounts) => number, is: (p: WorkPiece) => boolean, beats: Beats | null): { n: number; least: boolean } {
  const unlisted = (p: ProjectOverview, count: number, of: (p: WorkPiece) => boolean) =>
    Math.min(Math.max(0, count - p.pieces.filter(of).length), Math.max(0, p.piecesTotal - p.pieces.length));
  const against = (other: FromHost, own: FromHost): Beats =>
    own.old && !other.old ? { count: (p) => p.piecesTotal - n(p.counts), is: (p) => !is(p) } : !beats || (other.old && !own.old) ? NONE : beats;
  const listed = pieces.filter(is).length;
  const each = parts.map((x) => {
    const own = new Set(x.p.pieces.map((p) => p.id));
    const others = parts.filter((o) => o !== x).map((o) => ({ p: o.p, b: against(o.host, x.host) }));
    return {
      listed: pieces.filter((p) => own.has(p.id) && is(p)).length,
      more: unlisted(x.p, n(x.p.counts), is),
      // Listed there and not here: it can only be one of those this host does not list.
      known: others.reduce((s, o) => s + o.p.pieces.filter((p) => !own.has(p.id) && o.b.is(p)).length, 0),
      hidden: others.map((o) => ({ p: o.p, n: unlisted(o.p, o.b.count(o.p), o.b.is) }))
    };
  });
  const hiddenBy = (p: ProjectOverview) => Math.max(0, ...each.flatMap((e) => e.hidden.filter((h) => h.p === p).map((h) => h.n)));
  const hidden = parts.reduce((s, x) => s + hiddenBy(x.p), 0);
  // Where no host says it of any piece, there is none, whatever is not listed.
  if ((hidden === 0 || listed === 0) && each.every((e) => e.more === 0)) return { n: listed, least: false };
  return { n: Math.max(0, listed - hidden, ...each.map((e) => e.listed + Math.max(0, e.more - e.known) - e.hidden.reduce((s, h) => s + h.n, 0))), least: true };
}

/** The parts of hosts that answer now; all of them when none does. */
const nowOf = <T extends { host: FromHost }>(parts: T[]) => (parts.some((x) => !x.host.old) ? parts.filter((x) => !x.host.old) : parts);

function mergeProject(key: string, parts: Array<{ host: FromHost; p: ProjectOverview }>, agents: { over: number; listed: number; cut: boolean }): PlanProject {
  const pieces = mergePieces(parts.map((x) => piecesFrom(x.p.pieces, x.host)));
  const total = distinctTotal(parts.map((x) => x.p), pieces.length);
  const onlyLeast: string[] = total.least ? ['piecesTotal'] : [];
  // A host counts what it knows, listed or not. What two of them have is one piece.
  const once = (name: string, n: (c: OverviewCounts) => number, is: (p: WorkPiece) => boolean, beats: Beats | null) => {
    if (parts.filter((x) => x.p.piecesTotal > 0).length < 2) return sum(n);
    const c = countOnce(parts, pieces, n, is, beats);
    if (c.least) onlyLeast.push(name);
    return c.n;
  };
  const sum = (n: (c: OverviewCounts) => number) => parts.reduce((s, x) => s + n(x.p.counts), 0);
  const github = bestRead(parts, (x) => x.p.github).p;
  const tasks = bestRead(parts, (x) => x.p.tasks).p;
  // A sum is only the least there is as soon as one part of it is.
  const least = (names: string[], of: OverviewCounts[]) => names.filter((n) => of.some((c) => c.atLeast.includes(n)));
  const running = once('running', (c) => c.running, isRunning, { count: (p) => p.counts.needsYou, is: isWaiting });
  const queued = once('queued', (c) => c.queued, isQueued, { count: (p) => p.counts.needsYou + p.counts.running, is: (p) => isWaiting(p) || isRunning(p) });
  const unattended = once('unattended', (c) => c.unattended, isUnattended, { count: (p) => p.piecesTotal - p.counts.unattended, is: (p) => !isUnattended(p) });
  // Late by the word of one host that answers is late.
  const late = parts.some((x) => x.p.counts.late !== null) ? once('late', (c) => c.late ?? 0, isLate, null) : null;
  // Which of the troubles not listed two hosts have both is not known.
  const cut = agents.cut && parts.length > 1;
  if (cut) onlyLeast.push('forAgents');
  // The merge queue says what is next whether or not a time is known.
  const inQueue = (id: string) => (pieces.find((p) => p.id === id)?.stage?.state === 'in-merge-queue' ? 0 : 1);
  // What a silent host said is next may be done by now.
  const next = parts
    .flatMap((x) => (x.p.next && !x.host.old ? [{ ...x.p.next, ...x.host }] : []))
    .sort((a, b) => inQueue(a.pieceId) - inQueue(b.pieceId) || (a.finish.halfBy ?? Infinity) - (b.finish.halfBy ?? Infinity))[0] ?? null;
  return {
    key, name: parts[0].p.name, url: parts.find((x) => x.p.url)?.p.url ?? null, github: github.github, tasks: tasks.tasks,
    counts: {
      needsYou: sum((c) => c.needsYou),
      forAgents: cut ? Math.max(agents.listed, ...nowOf(parts).map((x) => x.p.counts.forAgents)) : sum((c) => c.forAgents) - agents.over,
      running, queued, unattended, late,
      pullRequests: github.counts.pullRequests, drafts: github.counts.drafts, issues: github.counts.issues, tasks: tasks.counts.tasks,
      atLeast: [
        ...['needsYou', 'forAgents', 'running', 'queued', 'unattended', 'late', 'piecesTotal'].filter((n) => onlyLeast.includes(n) || parts.some((x) => x.p.counts.atLeast.includes(n))),
        ...least(['pullRequests', 'drafts', 'issues'], [github.counts]), ...least(['tasks'], [tasks.counts])
      ]
    },
    next, pieces,
    piecesTotal: total.n,
    parts: parts.map((x) => ({ ...x.host, key: x.p.key }))
  };
}

export function attentionFrom(items: AttentionItem[], h: FromHost): PlanAttentionItem[] {
  return items.map((i) => ({ ...i, ...h, projectKey: i.key === null ? null : windowKeyOf(i.key, h.hostKey) }));
}

/** Null until a host has answered. */
export function mergeOverviews(hosts: PlanHost<OverviewResult>[]): PlanOverview | null {
  const ok = answered(hosts);
  if (ok.length === 0) return null;
  // A silent host says for itself how old its answer is (sourcesOf); it makes neither the page old nor a read last for ever.
  const heard = heardNow(ok);
  const longestFirst = (l: PlanAttentionItem[]) => (ok.length > 1 ? l.sort((a, b) => a.since - b.since) : l);

  const needsYou = longestFirst(ok.flatMap((h) => attentionFrom(h.result.attention.needsYou, from(h))));
  // A pull request's trouble is read off GitHub, so every host with the project reports it.
  const seen = new Set<string>();
  /** Per project: how many a host counted that another has too, or knows to be over. */
  const over = new Map<string, number>();
  const cutAt = (h: { result: OverviewResult }) => h.result.attention.forAgents.length < h.result.attention.forAgentsTotal;
  // Read off GitHub by a host that answers and names every trouble it knows: what only a silent host still names there is over.
  // That needs a read that is not older than the silent host's own: a trouble can be newer than what the other has read.
  const settledAt = new Map<string, number>();
  const readBy = new Map<string, number>();
  for (const h of ok) {
    for (const p of h.result.projects) {
      const key = windowKeyOf(p.key, h.hostKey);
      if (p.github.readAt === null) continue;
      readBy.set(`${h.hostKey} ${key}`, p.github.readAt);
      if (h.error === null && !cutAt(h) && p.github.state === 'ok') settledAt.set(key, Math.max(settledAt.get(key) ?? 0, p.github.readAt));
    }
  }
  const isOver = (i: PlanAttentionItem, project: string) => {
    const read = settledAt.get(project);
    return i.old && read !== undefined && read >= (readBy.get(`${i.hostKey} ${project}`) ?? 0);
  };
  // Of the same trouble, the word of a host that answers now.
  const nowFirst = [...heard, ...ok.filter((h) => !heard.includes(h))];
  const forAgents = longestFirst(nowFirst.flatMap((h) => attentionFrom(h.result.attention.forAgents, from(h))).filter((i) => {
    if (i.number === null || i.projectKey === null) return true;
    const id = `${i.projectKey} ${i.kind} ${i.number}`;
    if (!seen.has(id) && !isOver(i, i.projectKey)) return seen.add(id), true;
    over.set(i.projectKey, (over.get(i.projectKey) ?? 0) + 1);
    return false;
  }));

  const groups = new Map<string, Array<{ host: FromHost; p: ProjectOverview }>>();
  for (const h of ok) {
    for (const p of h.result.projects) {
      const key = windowKeyOf(p.key, h.hostKey);
      groups.set(key, [...(groups.get(key) ?? []), { host: from(h), p }]);
    }
  }
  const cut = ok.length > 1 && ok.some(cutAt);
  const projects = [...groups].map(([key, parts]) => mergeProject(key, parts, { over: over.get(key) ?? 0, listed: forAgents.filter((i) => i.projectKey === key).length, cut }));
  const listed = ok.reduce((n, h) => n + h.result.projects.length, 0);
  const total = (n: (o: OverviewResult) => number) => ok.reduce((s, h) => s + n(h.result), 0);
  return {
    at: Math.min(...heard.map((h) => h.result.at)),
    reading: heard.reduce((s, h) => s + (h.error === null ? h.result.reading : 0), 0),
    projects, projectsTotal: total((o) => o.projectsTotal) - (listed - projects.length),
    needsYou, needsYouTotal: total((o) => o.attention.needsYouTotal),
    forAgents, forAgentsTotal: cut ? Math.max(forAgents.length, ...heard.map((h) => h.result.attention.forAgentsTotal)) : total((o) => o.attention.forAgentsTotal) - [...over.values()].reduce((a, b) => a + b, 0),
    forAgentsAtLeast: cut || ok.some((h) => h.result.attention.forAgentsAtLeast),
    terminalsNotPlaced: total((o) => o.attention.terminalsNotPlaced),
    projectsNotRead: total((o) => o.attention.projectsNotRead)
  };
}

export interface PlanMachine extends Machine, FromHost {
  /** Whether the host that told of it decides what runs there. */
  scheduled: boolean;
}

/** Each machine once: the word of a host that schedules before one that does not, then the newest. */
export function mergeMachines(hosts: PlanHost<MachinesResult>[]): PlanMachine[] {
  const best = new Map<string, { m: PlanMachine; at: number; answer: number }>();
  for (const h of answered(hosts)) {
    for (const x of h.result.machines) {
      const m: PlanMachine = { ...x, ...from(h), scheduled: h.result.schedules };
      const c = { m, at: x.asOf ?? 0, answer: h.result.at };
      const id = x.name.toLowerCase();
      const prior = best.get(id);
      const wins = !prior || (Number(m.scheduled) - Number(prior.m.scheduled) || c.at - prior.at || c.answer - prior.answer) > 0;
      if (wins) best.set(id, c);
    }
  }
  return [...best.values()].map((b) => b.m);
}

/** `onHosts`: every host that is signed in to it. The reading is the one of `hostKey`. */
export interface PlanAccount extends Account, FromHost { onHosts: FromHost[] }

/** The provider's own times, read by two hosts: a refill is the same moment within this. */
const SAME_REFILL_MS = 5 * 60_000;

/** A limit nobody has begun to use refills a fixed time after each reading, give or take how long the reading took. */
const UNBEGUN_MS = 60_000;

/** How far apart the two readings have the refills of the same limits. One that was over by the later reading, or had not begun, tells nothing. */
function refillsApart(a: Account, b: Account): number[] {
  const readApart = (a.asOf ?? 0) - (b.asOf ?? 0);
  const read = Math.max(a.asOf ?? 0, b.asOf ?? 0);
  return a.limits.flatMap((x) => {
    const y = b.limits.find((l) => l.name === x.name);
    if (x.refillsAt === null || !y || y.refillsAt === null || Math.min(x.refillsAt, y.refillsAt) <= read) return [];
    const apart = x.refillsAt - y.refillsAt;
    return Math.abs(apart) > SAME_REFILL_MS && Math.abs(apart - readApart) <= UNBEGUN_MS ? [] : [Math.abs(apart)];
  });
}

/** What the daemon calls a sign-in that has no name, or puts behind a name it has twice (AccountOutlookRules.Shown): no proof of who it is. */
const isNameless = (name: string) => /^no name( \d+)?$/.test(name) || / \d+$/.test(name);

/** Without the "(whose)" that a host with two of one name puts behind it. */
const bareName = (a: Account) => (a.whose && a.name.endsWith(` (${a.whose})`) ? a.name.slice(0, -a.whose.length - 3) : a.name);

/**
 * Whether two hosts' accounts are one. Their identities settle it. Where one has none (an older daemon, or nothing lasting to make it
 * from), equal refills tell, or the name together with whose address it is. A name alone does not: two people can have it.
 */
function isSameAccount(a: Account, b: Account): boolean {
  if (a.provider !== b.provider) return false;
  if (a.identity && b.identity) return a.identity === b.identity;
  if (bareName(a) !== bareName(b) || (a.whose && b.whose && a.whose !== b.whose)) return false;
  const apart = refillsApart(a, b);
  return apart.every((ms) => ms <= SAME_REFILL_MS) && (apart.length > 0 || (!!a.whose && a.whose === b.whose && !isNameless(bareName(a))));
}

const isBetterRead = (a: Account, than: Account) => (a.leftPct !== null) !== (than.leftPct !== null) ? a.leftPct !== null : (a.asOf ?? -1) > (than.asOf ?? -1);

/** Each account once, as it was read last, with every host that is signed in to it. */
export function mergeAccounts(hosts: PlanHost<AccountsResult>[]): PlanAccount[] {
  const rows: Array<{ row: PlanAccount; first: number; namedBy: Set<string> }> = [];
  const told = answered(hosts).flatMap((h) => h.result.accounts.map((a) => ({ a, h }))).map((x, first) => ({ ...x, first }));
  // Those with an identity first: one host may know only the number of an account and another its name, and a row without an identity is found by the name.
  for (const { a, h, first } of [...told.filter((x) => x.a.identity), ...told.filter((x) => !x.a.identity)]) {
    const own: PlanAccount = { ...a, ...from(h), onHosts: [from(h)] };
    const isNamed = !isNameless(bareName(a));
    const byId = rows.findIndex(({ row: r }) => r.provider === a.provider && (r.id === a.id || (!!a.identity && r.identity === a.identity)));
    // One host never names two accounts alike, so what it told already under a name is another one.
    const at = byId >= 0 ? byId : rows.findIndex(({ row: r, namedBy }) =>
      !namedBy.has(h.hostKey) && (isNamed || !r.onHosts.some((x) => x.hostKey === h.hostKey)) && isSameAccount(r, a));
    if (at < 0) { rows.push({ row: own, first, namedBy: new Set(isNamed ? [h.hostKey] : []) }); continue; }
    const { row: prior, namedBy } = rows[at];
    const [read, other] = isBetterRead(a, prior) ? [own, prior] : [prior, own];
    const named = isNameless(bareName(read)) && !isNameless(bareName(other)) ? other : read;
    const onHosts = prior.onHosts.some((x) => x.hostKey === h.hostKey) ? prior.onHosts : [...prior.onHosts, from(h)];
    rows[at] = {
      row: { ...read, name: named.name, whose: named.whose, identity: read.identity ?? other.identity, onHosts },
      first: Math.min(rows[at].first, first), namedBy: isNamed ? new Set([...namedBy, h.hostKey]) : namedBy
    };
  }
  const merged = rows.sort((a, b) => a.first - b.first).map((r) => r.row);
  // Two people of one name, each from a host that knows only one of them.
  const isTwice = (r: PlanAccount) => merged.some((x) => x !== r && x.provider === r.provider && x.name === r.name && x.whose !== r.whose);
  return merged.map((r) => (r.whose && isTwice(r) ? { ...r, name: `${r.name} (${r.whose})` } : r));
}

/** A host's line of work. Lines are never merged: each host starts its own. */
export interface PlanLine extends FromHost { plan: BacklogPlan }

export function backlogLines(hosts: PlanHost<BacklogPlan>[]): PlanLine[] {
  return answered(hosts).map((h) => ({ ...from(h), plan: h.result }));
}

/** The hosts a question got no answer from now, and why: `text` to follow the host's name, `why` a sentence of its own. One may still have an earlier `result`. */
export function silentHosts(hosts: PlanHost<unknown>[]): Array<FromHost & { text: string; why: string; older: boolean; away: boolean }> {
  return hosts.filter((h) => h.result === null || h.error !== null).map((h) => {
    const text = h.unsupported ? 'needs a newer BeagleTerm to show this' : (h.error ?? 'gave no answer');
    return { ...from(h), older: h.unsupported, away: h.away === true, text, why: !h.unsupported && h.error ? `${h.error.replace(/\.$/, '')}.` : `It ${text}.` };
  });
}

// ---- spans and moments ---------------------------------------------------------------------------------------------

/** "4 min", "3 h 12 min", "1.5 days": how long something is. */
export function spanText(ms: number): string {
  const m = Math.max(0, Math.round(ms / MIN));
  if (m < 60) return `${count(m)} min`;
  if (m < 1440) return m % 60 >= 5 ? `${count(Math.floor(m / 60))} h ${count(m % 60)} min` : `${count(Math.floor(m / 60))} h`;
  const d = Math.round(m / 144) / 10;
  return `${upTo(d, 1)} ${d === 1 ? 'day' : 'days'}`;
}

export function ageText(at: number, now: number): string {
  return now - at < MIN ? 'just now' : `${spanText(now - at)} ago`;
}

/** The day after, by the calendar: where the clock changes, a day is 23 or 25 hours long. */
function dayAfter(now: number): string {
  let t = now + HOUR;
  while (day(t) === day(now)) t += HOUR;
  return day(t);
}

/** "13:10", "tomorrow 09:00", "Fri 09:00". */
export function whenText(at: number, now: number): string {
  if (at > now && day(at) !== day(now) && day(at) === dayAfter(now)) return `tomorrow ${time(at)}`;
  return clock(at, now);
}

/** When the limit that runs out first (`emptyLimit`) refills; null when that is not known. */
export const emptyRefillsAt = (a: Account): number | null => a.limits.find((l) => l.name === a.emptyLimit)?.refillsAt ?? null;

/** The limits that are always of the whole account (AccountOutlookRules.OfTheWhole). */
const OF_THE_WHOLE: readonly string[] = ['5h', 'week'];

/** When an account refills. A used-up one has room again with the last of its used-up limits, not with the first of them. */
export function refillOf(a: Account, now: number): number | null {
  if (a.leftPct === null || a.leftPct > 0) return a.refillsAt;
  // As the daemon counts (EndsFirst): a limit on one model's share does not stop the account, where that is not known only
  // those that are always of the whole account count, and one that has started anew says nothing.
  const whole = a.limits.filter((l) => l.oneModel !== true);
  const sure = whole.filter((l) => l.oneModel === false || OF_THE_WHOLE.includes(l.name));
  const spent = (sure.length ? sure : whole).filter((l) => l.leftPct <= 0 && (l.refillsAt === null || l.refillsAt > now));
  if (!spent.length) return a.refillsAt;
  return spent.some((l) => l.refillsAt === null) ? null : Math.max(...spent.map((l) => l.refillsAt!));
}

/** An estimate is not known to the minute, and is not written as if it were; one still ahead is not rounded into the past. */
function about(at: number, now: number): number {
  const near = Math.round(at / (10 * MIN)) * 10 * MIN;
  return near <= now && at > now ? near + 10 * MIN : near;
}

/** "13:10 to 14:30", "tomorrow 09:00 to 11:00"; one moment when both are the same. */
export function rangeText(halfBy: number, mostBy: number, now: number): string {
  const a = about(halfBy, now);
  const b = about(Math.max(halfBy, mostBy), now);
  if (a === b) return whenText(a, now);
  return `${whenText(a, now)} to ${day(a) === day(b) ? time(b) : whenText(b, now)}`;
}

/** A range that may have begun, or have only one end. Null: nothing is known. */
export function likelyText(r: LikelyRange | null, now: number): string | null {
  const { halfBy, mostBy } = r ?? { halfBy: null, mostBy: null };
  if (mostBy !== null && mostBy <= now) return 'by now';
  if (halfBy !== null && halfBy <= now) return mostBy === null ? null : `by ${whenText(about(mostBy, now), now)}`;
  if (halfBy !== null) return mostBy === null ? `not before ${whenText(about(halfBy, now), now)}` : rangeText(halfBy, mostBy, now);
  return mostBy === null ? null : `by ${whenText(about(mostBy, now), now)}`;
}

// ---- the stage ------------------------------------------------------------------------------------------------------

/** How a project's tile looks. `away`: none of its hosts answers. */
export type TileState = 'needs' | 'working' | 'away' | 'quiet';
export const TILE_WORDS: Record<TileState, string> = { needs: 'Needs you', working: 'Working', away: 'Out of reach', quiet: 'Nothing running' };
export const tileState = (counts: { needsYou: number; running: number }, away = false): TileState =>
  counts.needsYou > 0 ? 'needs' : away ? 'away' : counts.running > 0 ? 'working' : 'quiet';

export const STEPS: ReadonlyArray<{ id: StepId; name: string }> = [
  { id: 'task', name: 'Task' }, { id: 'branch', name: 'Branch' }, { id: 'pull-request', name: 'Pull request' }, { id: 'checks', name: 'Checks' }, { id: 'merge', name: 'Merge' }
];

/** `you`: waits for the user. `stopped`: something has to be put right. `still`: it was under way and nothing changes. `unknown`: skipped, or nothing proves it. */
export type StepMark = 'done' | 'now' | 'you' | 'stopped' | 'still' | 'todo' | 'unknown';
const MARK_WORDS: Record<StepMark, string> = { done: 'done', now: 'now', you: 'waits for you', stopped: 'stopped', still: 'stands still', todo: 'to do', unknown: 'not known' };
const STOPPED = new Set(['checks-failed', 'changes-requested', 'conflicts']);

export function stepMarks(stage: WorkStage | null): Array<{ id: StepId; name: string; mark: StepMark; words: string }> {
  const at = STEPS.findIndex((s) => s.id === stage?.at);
  return STEPS.map((s, i) => {
    let mark: StepMark = 'unknown';
    if (stage && i === at) mark = stage.state === 'waits-for-user' ? 'you' : STOPPED.has(stage.state) ? 'stopped' : stage.state === 'stalled' ? 'still' : 'now';
    else if (stage?.done.includes(s.id)) mark = 'done';
    else if (at >= 0 && i > at) mark = 'todo';
    return { ...s, mark, words: `${s.name}: ${MARK_WORDS[mark]}` };
  });
}

/** `need`: only the user can move it on. `trouble`: a finding for an agent, never a fault of a terminal. */
export type PlanTone = 'plain' | 'need' | 'trouble' | 'quiet';

const STAGE_WORDS: Record<string, [string, PlanTone]> = {
  'waits-for-user': ['Waits for you', 'need'],
  working: ['Agent at work', 'plain'],
  idle: ['Agent idle', 'quiet'],
  queued: ['In line', 'quiet'],
  'checks-running': ['Checks running', 'plain'],
  'checks-failed': ['Checks failed', 'trouble'],
  'changes-requested': ['Changes requested', 'trouble'],
  conflicts: ['Has conflicts', 'trouble'],
  'in-merge-queue': ['In the merge queue', 'plain'],
  passed: ['Checks passed, not merged', 'plain'],
  draft: ['Draft', 'quiet'],
  open: ['Pull request open', 'plain'],
  resting: ['Nobody is on it', 'quiet']
};
/** States whose length says something: how long the user or an agent is awaited. */
const SAYS_HOW_LONG = new Set(['waits-for-user', 'idle', 'checks-failed', 'changes-requested', 'conflicts', 'resting']);

export function stageWords(stage: WorkStage | null, now: number): { text: string; tone: PlanTone } {
  if (!stage) return { text: 'Stage not known', tone: 'quiet' };
  const known = STAGE_WORDS[stage.state];
  const words = stage.state.replace(/-/g, ' ');
  const [text, tone] = known ?? [words.charAt(0).toUpperCase() + words.slice(1), 'plain' as PlanTone];
  const long = stage.since !== null && now - stage.since >= MIN ? spanText(now - stage.since) : null;
  // Its time says since when nothing changes, not since when nobody is on it.
  if (stage.state === 'stalled') {
    return { text: [stage.at === 'merge' ? 'Merge queue stands still' : 'Checks stand still', long, stage.unattended ? 'nobody on it' : null].filter(Boolean).join(', '), tone: 'quiet' };
  }
  if (stage.unattended && stage.state !== 'resting') return { text: long ? `${text}, nobody on it for ${long}` : `${text}, nobody on it`, tone };
  return { text: long && SAYS_HOW_LONG.has(stage.state) ? `${text}, ${long}` : text, tone };
}

// ---- when it is done, and what that rests on ---------------------------------------------------------------------------

export interface WhenWords { main: string; basis: string | null; tone: PlanTone }

const mergedText = (n: number) => `from ${count(n)} merged pull ${n === 1 ? 'request' : 'requests'}`;

/** When a piece is likely to be merged. */
export function finishWords(piece: { finish: WorkFinish | null; stage: WorkStage | null; late?: WorkLate | null }, now: number): WhenWords {
  const { finish, stage } = piece;
  const range = finish?.state === 'estimated' ? likelyText(finish, now) : null;
  const longer = finish?.state === 'longer-than-usual';
  const open = finish?.startedAt != null ? `, ${spanText(now - finish.startedAt)} so far` : '';
  if (stage?.state === 'waits-for-user') {
    return { main: 'After you answer', basis: longer ? `open longer than usual${open}` : range && finish ? `usually ${range}, ${mergedText(finish.longer)}` : null, tone: 'need' };
  }
  if (stage?.unattended) return { main: 'Not moving', basis: longer ? `open longer than usual${open}` : 'no time until somebody goes on with it', tone: 'trouble' };
  if (stage?.state === 'stalled') return { main: 'Not moving', basis: longer ? `open longer than usual${open}` : 'no time until it goes on', tone: 'quiet' };
  if (longer) return { main: 'Open longer than usual', basis: `${mergedText(finish.longer)}${open}`, tone: 'trouble' };
  if (range && finish) return { main: range === 'by now' ? 'May be done by now' : range, basis: mergedText(finish.longer), tone: 'plain' };
  if (stage?.state === 'queued') return { main: 'Not started', basis: null, tone: 'quiet' };
  // What it is late by starts at the same commit, so what is missing there is missing here.
  if (piece.late?.missing === 'start-not-read') return { main: 'Not read yet', basis: 'its first commit is still being read', tone: 'quiet' };
  if (piece.late?.missing === 'start-unknown') return { main: 'No basis yet', basis: 'its first commit is not known', tone: 'quiet' };
  if (piece.late?.missing === 'merged-not-read') return { main: 'No basis yet', basis: 'no merged pull requests were read to compare with', tone: 'quiet' };
  return { main: 'No basis yet', basis: finish ? 'too few merged pull requests to compare' : null, tone: 'quiet' };
}

/** Since when a piece is late, by which measure, and what cannot finish before it. Null: it is not late, or nobody says so. */
export function lateWords(piece: Pick<WorkPiece, 'late' | 'issues'>, now: number): { since: string; by: string | null; holds: string | null } | null {
  const l = piece.late;
  if (l?.state !== 'late') return null;
  // A date's day is over at midnight, so the first late day is said and no hour.
  const since = l.limitAt === null ? 'Late' : `Late since ${l.by === 'date' ? dateText(l.limitAt, false) : clock(l.limitAt, now)}`;
  const holds = [...(l.milestone ? [l.milestone] : []), ...piece.issues.filter((i) => i.by === 'pull-request').map((i) => `issue #${i.number}`)];
  return { since, by: lateBy(l), holds: holds.length > 0 ? `holds up ${joined(holds)}` : null };
}

function lateBy(l: WorkLate): string | null {
  if (l.by === 'date') return l.goal ? `by the day of its goal “${l.goal}”` : l.milestone ? `by the date of ${l.milestone}` : 'by its date';
  return l.by === 'usual' ? 'open longer than usual here' : null;
}

/** The same in full, for a piece's detail: also that it is in time, or why that cannot be said. */
export function lateDetail(piece: Pick<WorkPiece, 'late' | 'issues' | 'mergedBefore'>, now: number): { text: string; tone: PlanTone; more: string[] } | null {
  const l = piece.late;
  if (!l) return null;
  const said = lateWords(piece, now);
  const rests = l.by === 'usual' ? [
    `8 in 10 merged pull requests here were done in less time${l.samples ? `, measured on ${count(l.samples)}` : ''}.`,
    ...(piece.mergedBefore ? [`Its branch name was used before. The time counts from its first commit after #${piece.mergedBefore.number} was merged.`] : [])
  ] : [];
  const unread = l.ofThoseRead ? ['It closes more issues than were read, so another of them may have an earlier date.'] : [];
  if (said) {
    return {
      text: [said.since, said.by].filter(Boolean).join(', '), tone: 'trouble',
      more: [...rests, ...(said.holds ? [`It ${said.holds}.`] : []), ...(l.waitedMs && l.waitedMs >= MIN ? [`An agent on it waited for you for at least ${spanText(l.waitedMs)} of that time.`] : []), ...unread]
    };
  }
  if (l.state === 'in-time') {
    const from = l.limitAt === null ? null : l.by === 'date' ? dateText(l.limitAt, false) : whenText(l.limitAt, now);
    return { text: from ? `In time. It is late from ${from} on` : 'In time', tone: 'plain', more: [...(l.milestone ? [`Measured by the date of ${l.milestone}.`] : rests), ...unread] };
  }
  if (l.state !== 'no-basis') return null;
  if (l.missing === 'start-not-read') return { text: 'Whether it is late is not known yet: its first commit is still being read', tone: 'quiet', more: unread };
  const why = l.missing === 'too-few-merged' ? 'fewer than 3 merged pull requests to compare with' : l.missing === 'merged-not-read' ? 'no merged pull requests were read to compare with'
    : l.missing === 'start-unknown' ? 'its first commit is not known' : null;
  return { text: `Whether it is late cannot be said yet${why ? `: ${why}` : ''}`, tone: 'quiet', more: unread };
}

/** When an item of the backlog is likely to be done, or to start where its end is not known. */
export function plannedWords(item: PlannedItem, now: number): WhenWords {
  if (item.unknown === 'paused') return { main: 'Paused', basis: 'starts once its line goes on', tone: 'quiet' };
  const ends = likelyText(item.ends, now);
  if (ends) return { main: ends === 'by now' ? 'May be done by now' : ends, basis: null, tone: 'plain' };
  if (item.unknown === 'longer-than-measured') return { main: 'End not known', basis: 'runs longer than any before it', tone: 'trouble' };
  if (item.place === null) return { main: 'End not known', basis: 'no basis for a time yet', tone: 'quiet' };
  const starts = likelyText(item.starts, now);
  if (starts) return { main: starts === 'by now' ? 'Starts now' : `Starts ${starts}`, basis: 'no basis for its end yet', tone: 'plain' };
  return { main: 'When a place frees', basis: 'no basis for a time yet', tone: 'quiet' };
}

/** What a previewed move does to an item, from the daemon's own before and after: "40 min later", "1 h to 2 h sooner". */
export function effectWords(item: PlannedItem): { text: string; effect: 'earlier' | 'later' } | null {
  if (item.effect !== 'earlier' && item.effect !== 'later') return null;
  const effect = item.effect === 'later' ? 'later' : 'earlier';
  const word = effect === 'later' ? 'later' : 'sooner';
  const shift = (now: LikelyRange | null, was: LikelyRange | null | undefined) =>
    ([[now?.halfBy, was?.halfBy], [now?.mostBy, was?.mostBy]] as const)
      .flatMap(([a, b]) => (a != null && b != null ? [Math.abs(a - b)] : [])).sort((a, b) => a - b);
  let by = shift(item.ends, item.was?.ends);
  const starts = by.length === 0;
  if (starts) by = shift(item.starts, item.was?.starts);
  if (by.length === 0 || by[by.length - 1] < MIN) return { text: word, effect };
  const [least, most] = [by[0], by[by.length - 1]];
  const amount = most - least < 10 * MIN ? spanText(most) : least < 10 * MIN ? `up to ${spanText(most)}` : `${spanText(least)} to ${spanText(most)}`;
  return { text: `${starts ? 'starts ' : ''}${amount} ${word}`, effect };
}

// ---- where it all comes from --------------------------------------------------------------------------------------------

/** One entry of the line under a page's title. `off`: the user has no such source, which is no fault. */
export interface PlanSource { id: string; label: string; state: 'ok' | 'old' | 'off' | 'error'; text: string }

/** From here on what was read is said to be old. */
export const OLD_AFTER_MS = 15 * MIN;
const NOT_THERE = new Set(['not-github', 'not-installed', 'not-connected', 'no-workspace', 'not-signed-in']);

const readAgo = (at: number | null, now: number): Pick<PlanSource, 'state' | 'text'> =>
  at === null ? { state: 'ok', text: 'read' } : { state: now - at > OLD_AFTER_MS ? 'old' : 'ok', text: `read ${ageText(at, now)}` };

/** When a source that is paused is read again. Null: it is not paused, or that is not said. */
export const resumesWords = (s: Pick<SourceRead, 'resumesAt'>, now: number): string | null =>
  s.resumesAt !== null && s.resumesAt > now ? `it is read again from ${whenText(s.resumesAt, now)}` : null;

/** What one source came to over some projects, or `of` what else it was read. */
export function sourceOf(id: string, label: string, reads: SourceRead[], now: number, of = 'projects'): PlanSource | null {
  if (reads.length === 0) return null;
  const ok = reads.filter((r) => r.state === 'ok');
  const failed = reads.filter((r) => r.state !== null && r.state !== 'ok' && r.state !== 'reading' && !NOT_THERE.has(r.state));
  const oldest = (l: SourceRead[]) => l.reduce<number | null>((a, r) => (r.readAt === null ? a : a === null ? r.readAt : Math.min(a, r.readAt)), null);
  if (failed.length > 0) {
    const told = failed.find((r) => r.text) ?? failed[0];
    const why = told.text ?? 'could not be read';
    const resumes = resumesWords(told, now);
    const last = oldest(failed);
    const some = failed.length < reads.length ? ` (${count(failed.length)} of ${count(reads.length)} ${of})` : '';
    return { id, label, state: last === null ? 'error' : 'old', text: `${why}${some}${resumes ? `, ${resumes}` : ''}${last === null ? '' : `, last read ${ageText(last, now)}`}` };
  }
  if (ok.length > 0) return { id, label, ...readAgo(oldest(ok), now) };
  if (reads.some((r) => r.state === null || r.state === 'reading')) return { id, label, state: 'off', text: 'being read' };
  // Several projects without it say so in one line; a single one says its own reason.
  const why = new Set(reads.map((r) => r.text));
  const [only] = why;
  return { id, label, state: 'off', text: why.size === 1 && only ? only : 'not used' };
}

/** One host's `project.summary` as it stands now; `at`: when it was last read. */
export interface SummaryRead { at: number | null; error: string | null; unsupported?: boolean }

/** The terminals, notices and checks of a project, among its page's sources. */
export function summarySourceOf(hosts: SummaryRead[], failed: string | null, now: number): PlanSource | null {
  const reads = (hosts.length > 0 || !failed ? hosts : [{ at: null, error: failed }]).map((h: SummaryRead): SourceRead => {
    const why = failed ?? h.error;
    return { state: why === null ? 'ok' : h.unsupported ? 'not-installed' : 'error', text: why?.replace(/\.$/, '') ?? null, readAt: h.at, resumesAt: null };
  });
  return sourceOf('summary', 'Terminals and checks', reads, now, 'computers');
}

export interface PlanAnswers {
  overview: PlanHost<OverviewResult>[];
  machines: PlanHost<MachinesResult>[];
  accounts: PlanHost<AccountsResult>[];
}

/** The line of sources under a page's title. `project`: for one project's page, that project alone. */
export function sourcesOf(a: PlanAnswers, now: number, project?: PlanProject | null): PlanSource[] {
  const out: PlanSource[] = [];
  const projects = project ? [project] : (mergeOverviews(a.overview)?.projects ?? []);
  const github = sourceOf('github', 'GitHub', projects.map((p) => p.github), now);
  const tasks = sourceOf('tasks', 'Tasks', projects.map((p) => p.tasks), now);
  if (github) out.push(github);
  if (tasks) out.push(tasks);

  const machines = answered(a.machines);
  if (machines.length > 0) {
    const scheduling = machines.filter((h) => h.result.schedules);
    out.push(scheduling.length > 0
      ? { id: 'machines', label: 'Machines', ...readAgo(Math.max(...scheduling.map((h) => h.result.at)), now) }
      : { id: 'machines', label: 'Machines', state: 'off', text: machines.length === 1 ? 'this computer only' : 'each computer on its own' });
  }
  const readers = answered(a.accounts);
  if (readers.length > 0) {
    const times = mergeAccounts(heardNow(readers)).flatMap((x) => (x.asOf === null ? [] : [x.asOf]));
    out.push(readers.some((h) => h.result.available)
      ? { id: 'accounts', label: 'AI accounts', ...(times.length > 0 ? readAgo(Math.min(...times), now) : { state: 'off' as const, text: 'no limits known' }) }
      : { id: 'accounts', label: 'AI accounts', state: 'off', text: readers.find((h) => h.result.text)?.result.text ?? 'limits cannot be read here' });
  }
  for (const h of silentHosts(a.overview)) {
    const kept = a.overview.find((x) => x.hostKey === h.hostKey)?.result?.at;
    out.push({ id: `host ${h.hostKey}`, label: h.hostLabel, state: h.older ? 'off' : !h.away ? 'error' : kept === undefined ? 'off' : 'old', text: kept === undefined ? h.text : `${h.text}, shown as it was ${ageText(kept, now)}` });
  }
  return out;
}
