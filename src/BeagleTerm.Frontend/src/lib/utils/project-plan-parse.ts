/**
 * The daemons' planning answers made safe to hold (types/project-plan.ts). A field that is missing or of another kind is
 * "not known" (null, an empty list); an entry without what identifies it is left out; a word from a newer daemon is kept.
 * Nothing is decided here.
 */
import type {
  Account, AccountsResult, Attention, AttentionItem, BacklogPlan, BacklogUndo, GitHubWork, Issue, LikelyRange, Machine, MachineRun,
  MachinesResult, MergedPullRequest, OverviewResult, PlanHost, PlannedItem, ProjectOverview, PullRequest, SourceRead, TrackedTask,
  TrackedTasks, WorkCorrection, WorkCorrectionChange, WorkFinish, WorkLate, WorkPiece, WorkResult, WorkStage
} from '$lib/types/project-plan';
import type { GoalSuggestion, WorkGoal } from '$lib/types/project-goals';

export type Fields = Record<string, unknown>;

export const obj = (v: unknown): Fields => (v && typeof v === 'object' && !Array.isArray(v) ? (v as Fields) : {});
export const isObj = (v: unknown): v is Fields => !!v && typeof v === 'object' && !Array.isArray(v);
export const num = (v: unknown, d = 0): number => (typeof v === 'number' && Number.isFinite(v) ? v : d);
export const numOrNull = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
export const str = (v: unknown, d = ''): string => (typeof v === 'string' ? v : d);
export const strOrNull = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);
export const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((s): s is string => typeof s === 'string') : []);
/** Every entry `one` can make something of. */
export const list = <T>(v: unknown, one: (o: Fields) => T | null): T[] =>
  (Array.isArray(v) ? v : []).flatMap((e) => { const t = isObj(e) ? one(e) : null; return t === null ? [] : [t]; });
/** An address a press may open: a page's, never another scheme somebody wrote into a title's place. */
const link = (v: unknown): string | null => (typeof v === 'string' && /^https?:\/\//i.test(v) ? v : null);

// ---- a piece of work ------------------------------------------------------------------------------------------

function parseFinish(v: unknown): WorkFinish | null {
  if (!isObj(v) || typeof v.state !== 'string') return null;
  return { state: v.state, startedAt: numOrNull(v.startedAt), longer: num(v.longer), halfBy: numOrNull(v.halfBy), mostBy: numOrNull(v.mostBy) };
}

function parseStage(v: unknown): WorkStage | null {
  if (!isObj(v) || typeof v.at !== 'string') return null;
  return { at: v.at, state: str(v.state, 'resting'), done: strings(v.done), since: numOrNull(v.since), unattended: v.unattended === true };
}

function parseLate(v: unknown): WorkLate | null {
  if (!isObj(v) || typeof v.state !== 'string') return null;
  return {
    state: v.state, by: strOrNull(v.by), limitAt: numOrNull(v.limitAt), samples: numOrNull(v.samples), milestone: strOrNull(v.milestone), goal: strOrNull(v.goal),
    missing: strOrNull(v.missing), waitedMs: numOrNull(v.waitedMs), ofThoseRead: v.ofThoseRead === true
  };
}

const parseGoal = (v: unknown): WorkGoal | null => (!isObj(v) || typeof v.id !== 'string' ? null : {
  id: v.id, title: str(v.title) || v.id, state: str(v.state, 'open'), dueOn: strOrNull(v.dueOn)
});

export function parseSuggestion(s: Fields): GoalSuggestion | null {
  const from = obj(s.from);
  if (typeof s.id !== 'string' || typeof s.title !== 'string' || typeof from.processId !== 'string') return null;
  return {
    id: s.id, project: str(s.project), piece: str(s.piece), goalId: strOrNull(s.goalId), title: s.title,
    from: { processId: from.processId, name: strOrNull(from.name), agent: strOrNull(from.agent) }, at: num(s.at)
  };
}

/** Without its version it could not be taken back. */
const parseCorrection = (c: Fields): WorkCorrection | null =>
  (typeof c.part !== 'string' || typeof c.piece !== 'string' || typeof c.version !== 'string' ? null
    : { part: c.part, piece: c.piece, belongs: c.belongs === true, at: num(c.at), version: c.version });

/** What `piece:correct` did. */
export function parseCorrectionChange(v: unknown): WorkCorrectionChange {
  const r = obj(v);
  return { set: isObj(r.set) ? parseCorrection(r.set) : null, removed: list(r.removed, parseCorrection) };
}

export function parsePiece(p: Fields): WorkPiece | null {
  if (typeof p.id !== 'string') return null;
  const merged = isObj(p.mergedBefore) && typeof p.mergedBefore.number === 'number' ? p.mergedBefore : null;
  const earlier = list(p.earlier, (e) => (typeof e.processId !== 'string' ? null : {
    processId: e.processId, name: str(e.name), agent: str(e.agent), now: str(e.now), firstSeenAt: num(e.firstSeenAt),
    lastSeenAt: num(e.lastSeenAt), by: str(e.by)
  }));
  return {
    id: p.id,
    title: str(p.title) || p.id,
    titleFrom: str(p.titleFrom),
    branch: strOrNull(p.branch),
    mergedBefore: merged && { number: num(merged.number), title: str(merged.title), mergedAt: num(merged.mergedAt), by: str(merged.by) },
    folders: strings(p.folders),
    pullRequests: list(p.pullRequests, (r) => (typeof r.number !== 'number' ? null : { number: r.number, by: str(r.by) })),
    terminals: list(p.terminals, (t) => (typeof t.processId !== 'string' ? null : {
      processId: t.processId, name: str(t.name) || t.processId, agent: strOrNull(t.agent), state: str(t.state, 'unknown'), startedAt: num(t.startedAt), by: str(t.by)
    })),
    earlier,
    earlierTotal: Math.max(num(p.earlierTotal), earlier.length),
    backlog: list(p.backlog, (b) => (typeof b.id !== 'string' ? null : {
      id: b.id, title: str(b.title), state: str(b.state), priority: str(b.priority), by: str(b.by), processId: strOrNull(b.processId)
    })),
    issues: list(p.issues, (i) => (typeof i.number !== 'number' ? null : { number: i.number, title: str(i.title), url: link(i.url), by: str(i.by) })),
    issuesMore: p.issuesMore === true,
    tasks: list(p.tasks, (t) => (typeof t.id !== 'string' ? null : { id: t.id, title: strOrNull(t.title), status: strOrNull(t.status), by: str(t.by) })),
    finish: parseFinish(p.finish),
    stage: parseStage(p.stage),
    late: parseLate(p.late),
    goal: parseGoal(p.goal),
    goalChoice: strOrNull(p.goalChoice),
    corrections: list(p.corrections, parseCorrection),
    suggestions: list(p.suggestions, parseSuggestion)
  };
}

// ---- what waits -------------------------------------------------------------------------------------------------

function parseAttentionItem(a: Fields): AttentionItem | null {
  if (typeof a.kind !== 'string' || typeof a.title !== 'string') return null;
  const o = isObj(a.owner) && typeof a.owner.processId === 'string' ? a.owner : null;
  return {
    kind: a.kind, title: a.title, since: num(a.since), key: strOrNull(a.key), project: strOrNull(a.project), guess: a.guess === true,
    noticeId: strOrNull(a.noticeId), surfaceId: strOrNull(a.surfaceId), itemId: strOrNull(a.itemId), number: numOrNull(a.number), url: link(a.url), readAt: numOrNull(a.readAt),
    owner: o && { processId: str(o.processId), name: str(o.name) || str(o.processId), agent: strOrNull(o.agent) }
  };
}

export function parseAttention(v: unknown): Attention {
  const a = obj(v);
  const needsYou = list(a.needsYou, parseAttentionItem);
  const forAgents = list(a.forAgents, parseAttentionItem);
  return {
    at: num(a.at), daemonInstanceId: str(a.daemonInstanceId), projectsNotRead: num(a.projectsNotRead), needsYou, forAgents,
    needsYouTotal: Math.max(num(a.needsYouTotal), needsYou.length), forAgentsTotal: Math.max(num(a.forAgentsTotal), forAgents.length),
    forAgentsAtLeast: a.forAgentsAtLeast === true, terminalsNotPlaced: num(a.terminalsNotPlaced)
  };
}

// ---- project.overview ---------------------------------------------------------------------------------------------

const parseSource = (v: unknown): SourceRead => {
  const s = obj(v);
  return { state: strOrNull(s.state), text: strOrNull(s.text), readAt: numOrNull(s.readAt), resumesAt: numOrNull(s.resumesAt) };
};

function parseProject(p: Fields): ProjectOverview | null {
  if (typeof p.key !== 'string' || typeof p.name !== 'string') return null;
  const c = obj(p.counts);
  const n = obj(p.next);
  const finish = parseFinish(n.finish);
  const pieces = list(p.pieces, parsePiece);
  return {
    key: p.key, name: p.name, url: link(p.url), github: parseSource(p.github), tasks: parseSource(p.tasks),
    counts: {
      needsYou: num(c.needsYou), forAgents: num(c.forAgents), running: num(c.running), queued: num(c.queued), unattended: num(c.unattended), late: numOrNull(c.late),
      pullRequests: numOrNull(c.pullRequests), drafts: numOrNull(c.drafts), issues: numOrNull(c.issues), tasks: numOrNull(c.tasks),
      atLeast: strings(c.atLeast)
    },
    piecesTotal: Math.max(num(p.piecesTotal), pieces.length),
    next: typeof n.pieceId === 'string' && finish ? { pieceId: n.pieceId, title: str(n.title), finish } : null,
    pieces
  };
}

export function parseOverview(v: unknown): OverviewResult {
  const o = obj(v);
  const projects = list(o.projects, parseProject);
  return {
    at: num(o.at), daemonInstanceId: str(o.daemonInstanceId), reading: num(o.reading),
    projectsTotal: Math.max(num(o.projectsTotal), projects.length), goalsText: strOrNull(o.goalsText), attention: parseAttention(o.attention), projects
  };
}

// ---- project.work ---------------------------------------------------------------------------------------------------

function parsePullRequest(r: Fields): PullRequest | null {
  if (typeof r.number !== 'number') return null;
  const c = obj(r.checks);
  const q = isObj(r.mergeQueue) ? r.mergeQueue : null;
  const closes = list(r.closes, (i) => (typeof i.number !== 'number' ? null : { number: i.number, title: str(i.title), url: link(i.url) }));
  return {
    number: r.number, title: str(r.title), url: link(r.url), author: strOrNull(r.author), draft: r.draft === true, createdAt: num(r.createdAt),
    updatedAt: num(r.updatedAt), branch: str(r.branch), headCommit: str(r.headCommit), fromFork: r.fromFork === true,
    mergeable: str(r.mergeable, 'unknown'), review: strOrNull(r.review), labels: strings(r.labels),
    checks: {
      state: str(c.state, 'none'), passed: num(c.passed), failed: num(c.failed), cancelled: num(c.cancelled), skipped: num(c.skipped),
      running: num(c.running), failedNames: strings(c.failedNames), runningNames: strings(c.runningNames)
    },
    mergeQueue: q && { position: num(q.position), state: str(q.state), since: num(q.since), estimatedMs: numOrNull(q.estimatedMs) },
    closes, closesTotal: Math.max(num(r.closesTotal), closes.length), firstCommitAt: numOrNull(r.firstCommitAt), brief: r.brief === true, readAt: numOrNull(r.readAt)
  };
}

const parseIssue = (i: Fields): Issue | null => (typeof i.number !== 'number' ? null : {
  number: i.number, title: str(i.title), url: link(i.url), author: strOrNull(i.author), createdAt: num(i.createdAt), updatedAt: num(i.updatedAt),
  labels: strings(i.labels), assignees: strings(i.assignees), milestone: strOrNull(i.milestone), dueAt: numOrNull(i.dueAt)
});

const parseMerged = (m: Fields): MergedPullRequest | null => (typeof m.number !== 'number' ? null : {
  number: m.number, title: str(m.title), branch: str(m.branch), firstCommitAt: numOrNull(m.firstCommitAt), createdAt: num(m.createdAt),
  mergedAt: num(m.mergedAt), fromFork: m.fromFork === true
});

function parseGitHub(v: unknown): GitHubWork {
  const g = obj(v);
  const pullRequests = list(g.pullRequests, parsePullRequest);
  const issues = list(g.issues, parseIssue);
  return {
    state: str(g.state, 'error'), text: strOrNull(g.text), host: strOrNull(g.host), repo: strOrNull(g.repo), url: link(g.url),
    readAt: numOrNull(g.readAt), checkedAt: numOrNull(g.checkedAt), resumesAt: numOrNull(g.resumesAt), partial: g.partial === true,
    pullRequestsTotal: Math.max(num(g.pullRequestsTotal), pullRequests.length), issuesTotal: Math.max(num(g.issuesTotal), issues.length),
    defaultBranch: strOrNull(g.defaultBranch), pullRequests, issues, merged: list(g.merged, parseMerged)
  };
}

/** The tracker says 0 where it gave no time that could be read. */
const trackerTime = (v: unknown): number | null => numOrNull(v) || null;

const parseTask = (t: Fields): TrackedTask | null => (typeof t.id !== 'string' ? null : {
  id: t.id, workspace: str(t.workspace), title: str(t.title), status: str(t.status), priority: strOrNull(t.priority), size: strOrNull(t.size),
  parentId: strOrNull(t.parentId), createdAt: trackerTime(t.createdAt), updatedAt: trackerTime(t.updatedAt), url: link(t.url), tags: strings(t.tags)
});

function parseTasks(v: unknown): TrackedTasks {
  const t = obj(v);
  const tasks = list(t.tasks, parseTask);
  return {
    state: str(t.state, 'error'), text: strOrNull(t.text), readAt: numOrNull(t.readAt), total: Math.max(num(t.total), tasks.length), more: t.more === true,
    workspaces: strings(t.workspaces),
    counts: Object.fromEntries(Object.entries(obj(t.counts)).filter((e): e is [string, number] => typeof e[1] === 'number')), tasks
  };
}

export function parseWork(v: unknown): WorkResult {
  const w = obj(v);
  const u = isObj(w.usual) ? w.usual : null;
  const pieces = list(w.pieces, parsePiece);
  return {
    at: num(w.at), daemonInstanceId: str(w.daemonInstanceId), key: str(w.key), name: str(w.name), github: parseGitHub(w.github), tasks: parseTasks(w.tasks),
    piecesTotal: Math.max(num(w.piecesTotal), pieces.length), pieces, goalsText: strOrNull(w.goalsText),
    usual: u && { samples: num(u.samples), halfMs: num(u.halfMs), mostMs: num(u.mostMs) },
    terminalsNotPlaced: num(w.terminalsNotPlaced)
  };
}

// ---- machines.outlook ------------------------------------------------------------------------------------------------

function parseRun(r: Fields): MachineRun | null {
  if (typeof r.id !== 'string') return null;
  const t = isObj(r.terminal) ? r.terminal : null;
  return {
    id: r.id, state: str(r.state, 'running'), label: str(r.label) || str(r.kind) || 'A run', kind: strOrNull(r.kind), project: strOrNull(r.project),
    terminal: t && { host: strOrNull(t.host), processId: strOrNull(t.processId), name: strOrNull(t.name) },
    cores: numOrNull(r.cores), memMb: numOrNull(r.memMb), queuedAt: numOrNull(r.queuedAt), startedAt: numOrNull(r.startedAt),
    expectedStartAt: numOrNull(r.expectedStartAt), expectedEndAt: numOrNull(r.expectedEndAt), expectedSeconds: numOrNull(r.expectedSeconds),
    basisRuns: numOrNull(r.basisRuns), place: numOrNull(r.place), priority: numOrNull(r.priority), waitingOn: strOrNull(r.waitingOn),
    holdsPlace: r.holdsPlace === true, holdsPlaceUntil: numOrNull(r.holdsPlaceUntil)
  };
}

function parseMachine(m: Fields): Machine | null {
  if (typeof m.name !== 'string') return null;
  const runs = list(m.runs, parseRun);
  return {
    name: m.name, state: str(m.state, 'unknown'), text: strOrNull(m.text), asOf: numOrNull(m.asOf), cores: numOrNull(m.cores), memMb: numOrNull(m.memMb),
    freeCores: numOrNull(m.freeCores), freeMemMb: numOrNull(m.freeMemMb), runs, runsTotal: Math.max(num(m.runsTotal), runs.length),
    maintenance: list(m.maintenance, (x) => (typeof x.from !== 'number' || typeof x.until !== 'number' ? null : { from: x.from, until: x.until, what: strOrNull(x.what) })),
    host: strOrNull(m.host), os: strOrNull(m.os)
  };
}

export function parseMachines(v: unknown): MachinesResult {
  const m = obj(v);
  return {
    at: num(m.at), daemonInstanceId: str(m.daemonInstanceId), schedules: m.schedules === true, machines: list(m.machines, parseMachine), text: strOrNull(m.text)
  };
}

// ---- accounts.outlook ------------------------------------------------------------------------------------------------

const parseAccount = (a: Fields): Account | null => (typeof a.id !== 'string' ? null : {
  id: a.id, provider: str(a.provider), name: str(a.name) || str(a.provider) || a.id, whose: strOrNull(a.whose), identity: strOrNull(a.identity), state: str(a.state, 'unknown'), asOf: numOrNull(a.asOf),
  leftPct: numOrNull(a.leftPct), refillsAt: numOrNull(a.refillsAt), emptyFrom: numOrNull(a.emptyFrom), emptyUntil: numOrNull(a.emptyUntil),
  emptyLimit: strOrNull(a.emptyLimit),
  limits: list(a.limits, (l) => (typeof l.leftPct !== 'number' ? null : { name: str(l.name), leftPct: l.leftPct, refillsAt: numOrNull(l.refillsAt), oneModel: typeof l.oneModel === 'boolean' ? l.oneModel : null }))
});

export function parseAccounts(v: unknown): AccountsResult {
  const a = obj(v);
  return {
    at: num(a.at), daemonInstanceId: str(a.daemonInstanceId), available: a.available === true, accounts: list(a.accounts, parseAccount), text: strOrNull(a.text)
  };
}

// ---- backlog.plan, backlog.reorder -------------------------------------------------------------------------------------

function parseRange(v: unknown): LikelyRange | null {
  const r = obj(v);
  const range = { halfBy: numOrNull(r.halfBy), mostBy: numOrNull(r.mostBy) };
  return range.halfBy === null && range.mostBy === null ? null : range;
}

function parsePlanned(i: Fields): PlannedItem | null {
  if (typeof i.id !== 'string') return null;
  const w = isObj(i.was) ? i.was : null;
  return {
    id: i.id, project: str(i.project), projectName: str(i.projectName) || str(i.project), title: str(i.title), agent: str(i.agent),
    priority: str(i.priority, 'normal'), state: str(i.state), startedAt: numOrNull(i.startedAt), place: numOrNull(i.place),
    starts: parseRange(i.starts), ends: parseRange(i.ends), unknown: strOrNull(i.unknown), effect: strOrNull(i.effect),
    was: w && { place: numOrNull(w.place), starts: parseRange(w.starts), ends: parseRange(w.ends) }
  };
}

export function parseBacklogPlan(v: unknown): BacklogPlan {
  const b = obj(v);
  const p = obj(b.paused);
  return {
    at: num(b.at), order: str(b.order), items: list(b.items, parsePlanned), affectedElsewhere: num(b.affectedElsewhere),
    usual: list(b.usual, (u) => (typeof u.agent !== 'string' ? null : {
      project: str(u.project), agent: u.agent, scope: str(u.scope), runs: num(u.runs), halfSeconds: num(u.halfSeconds), mostSeconds: num(u.mostSeconds),
      waitedHalfSeconds: numOrNull(u.waitedHalfSeconds)
    })),
    runs: num(b.runs), maxRunning: num(b.maxRunning), paused: { global: p.global === true, projects: strings(p.projects) },
    assumptions: strings(b.assumptions), host: str(b.host)
  };
}

/** The way back out of a move's answer; null when it holds none that could be sent. */
export function parseUndo(v: unknown): BacklogUndo | null {
  const u = obj(v);
  const from = obj(u.from);
  return typeof u.id === 'string' && typeof u.priority === 'string' && typeof u.rank === 'number'
    && typeof from.priority === 'string' && typeof from.rank === 'number'
    ? { id: u.id, priority: u.priority, rank: u.rank, from: { priority: from.priority, rank: from.rank } } : null;
}

// ---- the hosts of an answer ----------------------------------------------------------------------------------------------

/** A `plan:*` read's hosts, each with its result through `parse`. */
export function parseHosts<T>(v: unknown, parse: (result: unknown) => T): PlanHost<T>[] {
  return list(obj(v).hosts, (h) => (typeof h.hostKey !== 'string' ? null : {
    hostKey: h.hostKey, label: str(h.label) || h.hostKey, kind: str(h.kind), result: isObj(h.result) ? parse(h.result) : null,
    error: strOrNull(h.error), unsupported: h.unsupported === true, ...(h.away === true ? { away: true } : {})
  }));
}
