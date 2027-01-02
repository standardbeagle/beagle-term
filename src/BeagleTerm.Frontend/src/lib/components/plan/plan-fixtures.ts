/**
 * Invented answers for the planning screens: every name, title and machine here is made up. Each scene is a whole window's
 * worth of `plan:*` replies in the wire's shape, and `answerPlan` plays the backend with one of them, so a store test, a
 * mounted component and a Playwright page all see the same world.
 *
 * A fixture spells out the nulls that the daemon leaves out; `asSent` drops them, which is what goes over the wire.
 */
import { taskGraph } from './graph-fixtures';
import type { TaskGraphResult } from '$lib/types/task-graph';
import type {
  Account, AccountsResult, Attention, AttentionItem, BacklogPlan, BacklogUndo, GitHubWork, LikelyRange, Machine, MachineRun, MachinesResult,
  MergedPullRequest,
  OverviewCounts, OverviewResult, PlanHost, PlannedItem, ProjectOverview, PullRequest, SourceRead, StepId, TrackedTask, TrackedTasks,
  WorkFinish, WorkLate, WorkPiece, WorkResult, WorkStage
} from '$lib/types/project-plan';
import { answerCorrection, type KeptByHost } from './correct-fixtures';
import { answerGoals } from './goal-fixtures';
import type { Goal, GoalLink, GoalsResult, GoalSuggestion } from '$lib/types/project-goals';

export const NOW = Date.UTC(2026, 2, 11, 15, 20);
export const MIN = 60_000;
export const HOUR = 60 * MIN;
export const DAY = 24 * HOUR;

export const LOCAL = 'local';
export const SECOND = 'dev@cellar:22';

const STEPS: StepId[] = ['task', 'branch', 'pull-request', 'checks', 'merge'];

// ---- parts ----------------------------------------------------------------------------------------------------

export const finish = (o: Partial<WorkFinish> = {}): WorkFinish =>
  ({ state: 'estimated', startedAt: NOW - 5 * HOUR, longer: 27, halfBy: NOW + 90 * MIN, mostBy: NOW + 4 * HOUR, ...o });

export const stage = (at: StepId, state: string, o: Partial<WorkStage> = {}): WorkStage =>
  ({ at, state, done: STEPS.slice(0, STEPS.indexOf(at)), since: NOW - 40 * MIN, unattended: false, ...o });

export const late = (o: Partial<WorkLate> = {}): WorkLate =>
  ({ state: 'late', by: 'usual', limitAt: NOW - 20 * HOUR, samples: 41, milestone: null, goal: null, missing: null, waitedMs: null, ofThoseRead: false, ...o });

export const piece = (id: string, title: string, o: Partial<WorkPiece> = {}): WorkPiece => ({
  id, title, titleFrom: 'pull-request', branch: id.startsWith('branch:') ? id.slice(7) : null, mergedBefore: null, folders: [], pullRequests: [],
  terminals: [], earlier: [], earlierTotal: 0, backlog: [], issues: [], issuesMore: false, tasks: [], finish: null, stage: stage('branch', 'working'), late: null,
  goal: null, goalChoice: null, corrections: [], suggestions: [], ...o
});

export const waiting = (kind: string, title: string, o: Partial<AttentionItem> = {}): AttentionItem => ({
  kind, title, since: NOW - 52 * MIN, key: null, project: null, guess: false, noticeId: null, surfaceId: null, itemId: null, number: null, url: null, readAt: null,
  owner: null, ...o
});

const attention = (needsYou: AttentionItem[], forAgents: AttentionItem[], o: Partial<Attention> = {}): Attention =>
  ({ at: NOW, daemonInstanceId: 'daemon-1', needsYouTotal: needsYou.length, forAgentsTotal: forAgents.length, forAgentsAtLeast: false, terminalsNotPlaced: 0, projectsNotRead: 0, needsYou, forAgents, ...o });

const read = (state: string | null = 'ok', o: Partial<SourceRead> = {}): SourceRead => ({ state, text: null, readAt: state === 'ok' ? NOW - 2 * MIN : null, resumesAt: null, ...o });
const NO_TASKS = read('not-connected', { text: 'No task tracker is connected on this host' });

export const counts = (o: Partial<OverviewCounts> = {}): OverviewCounts =>
  ({ needsYou: 0, forAgents: 0, running: 0, queued: 0, unattended: 0, late: null, pullRequests: 0, drafts: 0, issues: 0, tasks: null, atLeast: [], ...o });

export const project = (key: string, name: string, pieces: WorkPiece[], o: Partial<ProjectOverview> = {}): ProjectOverview => ({
  key, name, url: key.startsWith('origin:') ? `https://${key.slice(7)}` : null, github: read(), tasks: NO_TASKS, counts: counts(),
  piecesTotal: pieces.length, next: null, pieces, ...o
});

const overview = (projects: ProjectOverview[], waits: Attention, o: Partial<OverviewResult> = {}): OverviewResult =>
  ({ at: NOW, daemonInstanceId: 'daemon-a', reading: 0, projectsTotal: projects.length, goalsText: null, attention: waits, projects, ...o });

export const run = (id: string, label: string, o: Partial<MachineRun> = {}): MachineRun => ({
  id, state: 'running', label, kind: 'test', project: null, terminal: null, cores: 6, memMb: 8192, queuedAt: NOW - 30 * MIN, startedAt: NOW - 20 * MIN,
  expectedStartAt: null, expectedEndAt: NOW + 25 * MIN, expectedSeconds: 2700, basisRuns: 14, place: null, priority: null, waitingOn: null,
  holdsPlace: false, holdsPlaceUntil: null, ...o
});

export const machine = (name: string, runs: MachineRun[], o: Partial<Machine> = {}): Machine => ({
  name, state: 'ok', text: null, asOf: NOW - 10_000, cores: 16, memMb: 49_152, freeCores: 6, freeMemMb: 20_480, runs, runsTotal: runs.length, maintenance: [], host: null, os: null, ...o
});

const machines = (list: Machine[], o: Partial<MachinesResult> = {}): MachinesResult =>
  ({ at: NOW, daemonInstanceId: 'daemon-a', schedules: true, machines: list, text: null, ...o });

export const account = (id: string, provider: string, name: string, o: Partial<Account> = {}): Account => ({
  id, provider, name, whose: null, identity: null, state: 'ok', asOf: NOW - 4 * MIN, leftPct: 60, refillsAt: NOW + 2 * DAY, emptyFrom: null, emptyUntil: null, emptyLimit: null, limits: [], ...o
});

const accounts = (list: Account[], o: Partial<AccountsResult> = {}): AccountsResult =>
  ({ at: NOW, daemonInstanceId: 'daemon-a', available: true, accounts: list, text: null, ...o });

export const range = (halfBy: number | null, mostBy: number | null): LikelyRange => ({ halfBy, mostBy });

export const planned = (id: string, title: string, o: Partial<PlannedItem> = {}): PlannedItem => ({
  id, project: ORCHARD, projectName: 'orchard-api', title, agent: 'claude', priority: 'normal', state: 'queued', startedAt: null, place: 1,
  starts: range(NOW + HOUR, NOW + 2 * HOUR), ends: range(NOW + 3 * HOUR, NOW + 5 * HOUR), unknown: null, effect: null, was: null, ...o
});

const backlog = (items: PlannedItem[], o: Partial<BacklogPlan> = {}): BacklogPlan => ({
  at: NOW, order: 'order-1', items, affectedElsewhere: 0,
  usual: [{ project: ORCHARD, agent: 'claude', scope: 'project', runs: 12, halfSeconds: 7200, mostSeconds: 10_800, waitedHalfSeconds: 600 }],
  runs: 31, maxRunning: 2, paused: { global: false, projects: [] },
  assumptions: ['2 at once on this host, as set now, and nothing is added to the queue'], host: 'laptop', ...o
});

export const pullRequest = (number: number, title: string, branch: string, o: Partial<PullRequest> = {}): PullRequest => ({
  number, title, url: `https://github.com/acme/orchard-api/pull/${number}`, author: 'mira', draft: false, createdAt: NOW - 8 * HOUR, updatedAt: NOW - 20 * MIN,
  branch, headCommit: 'c0ffee0', fromFork: false, mergeable: 'yes', review: null, labels: [],
  checks: { state: 'running', passed: 7, failed: 0, cancelled: 0, skipped: 1, running: 2, failedNames: [], runningNames: ['unit tests', 'browser tests'] },
  mergeQueue: null, closes: [], closesTotal: 0, firstCommitAt: NOW - 9 * HOUR, brief: false, readAt: null, ...o
});

export const NO_CHECKS: PullRequest['checks'] = { state: 'none', passed: 0, failed: 0, cancelled: 0, skipped: 0, running: 0, failedNames: [], runningNames: [] };

const github = (o: Partial<GitHubWork> = {}): GitHubWork => {
  const g: GitHubWork = {
    state: 'ok', text: null, host: 'github.com', repo: 'acme/orchard-api', url: 'https://github.com/acme/orchard-api', readAt: NOW - 2 * MIN, checkedAt: NOW - MIN,
    resumesAt: null, partial: false, pullRequestsTotal: 0, issuesTotal: 0, defaultBranch: 'main', pullRequests: [], issues: [], merged: [], ...o
  };
  return { ...g, pullRequestsTotal: o.pullRequestsTotal ?? g.pullRequests.length, issuesTotal: o.issuesTotal ?? g.issues.length };
};

const merged = (number: number, title: string, tookMs: number, ago: number): MergedPullRequest => ({
  number, title, branch: `feat/${number}`, firstCommitAt: NOW - ago - tookMs, createdAt: NOW - ago - tookMs / 2, mergedAt: NOW - ago, fromFork: false
});

export const task = (id: string, title: string, o: Partial<TrackedTask> = {}): TrackedTask => ({
  id, workspace: 'orchard', title, status: 'todo', priority: 'medium', size: null, parentId: null, createdAt: NOW - 3 * DAY, updatedAt: NOW - DAY, url: null, tags: [], ...o
});

const tasks = (o: Partial<TrackedTasks> = {}): TrackedTasks =>
  ({ state: 'not-connected', text: 'No task tracker is connected on this host', readAt: null, total: 0, more: false, workspaces: [], counts: {}, tasks: [], ...o });

const work = (key: string, name: string, pieces: WorkPiece[], o: Partial<WorkResult> = {}): WorkResult => ({
  at: NOW, daemonInstanceId: 'daemon-a', key, name, github: github(), tasks: tasks(), piecesTotal: pieces.length, pieces, goalsText: null,
  usual: { samples: 41, halfMs: 5 * HOUR, mostMs: 14 * HOUR }, terminalsNotPlaced: 0, ...o
});

export const host = <T>(result: T | null, o: Partial<PlanHost<T>> = {}): PlanHost<T> =>
  ({ hostKey: LOCAL, label: 'this computer', kind: 'local', result, error: null, unsupported: false, ...o });
const second = <T>(result: T | null, o: Partial<PlanHost<T>> = {}): PlanHost<T> => host(result, { hostKey: SECOND, label: 'cellar', kind: 'ssh', ...o });

// ---- the normal world: two hosts, one project on both ------------------------------------------------------------

export const ORCHARD = 'origin:github.com/acme/orchard-api';
export const TIDEPOOL = 'origin:github.com/acme/tidepool';
/** A repository without a remote: its key belongs to its host. */
export const PAPERKITE = 'repo:/home/mira/paperkite';

const agent = (processId: string, name: string, state = 'working', kind = 'claude') =>
  ({ processId, name, agent: kind, state, startedAt: NOW - 3 * HOUR, by: 'branch' as const });

/** An open goal with a day, the next version of one that is done, and one that was deleted. */
export const SIGN_IN: Goal = {
  id: 'g-1', title: 'Sign-in without passwords', state: 'open', revision: 3, changedAt: NOW - 2 * DAY, createdAt: NOW - 20 * DAY, dueOn: '2026-03-20',
  version: 'v-1c', past: 'v-1b v-1a'
};
export const FAST_START: Goal = { id: 'g-2', title: 'The first page in under a second', state: 'done', revision: 2, changedAt: NOW - 5 * DAY, createdAt: NOW - 30 * DAY, version: 'v-5b', past: 'v-5a' };
export const SPRING: Goal = { id: 'g-4', title: 'Spring release', state: 'open', revision: 1, changedAt: NOW - DAY, createdAt: NOW - DAY, dueOn: '2026-03-11', version: 'v-4a' };
export const UNPLUGGED: Goal = { id: 'g-5', title: 'Work without a connection', state: 'open', revision: 1, changedAt: NOW - DAY, createdAt: NOW - DAY, version: 'v-5a' };
/** What a merge replaced of SIGN_IN. */
export const REPLACED: Goal = { ...SIGN_IN, title: 'Sign-in with passkeys only', revision: 2, changedAt: NOW - 3 * DAY, dueOn: '2026-03-27', version: 'v-1x', past: 'v-1a' };
export const DROPPED: Goal = { id: 'g-3', title: 'A desktop widget', state: 'open', deleted: true, revision: 4, changedAt: NOW - 9 * DAY, createdAt: NOW - 40 * DAY, version: 'v-6d', past: 'v-6c v-6b v-6a' };
export const PASSKEYS_GOAL: GoalLink = {
  project: ORCHARD, piece: 'branch:feat/passkeys', goalId: SIGN_IN.id, revision: 1, changedAt: NOW - 2 * DAY, version: 'v-2'
};
export const SUGGESTS: GoalSuggestion = {
  id: 'sg-1', project: ORCHARD, piece: 'item:b-load', goalId: SIGN_IN.id, title: SIGN_IN.title, from: { processId: 't-auth', name: 'auth', agent: 'claude' }, at: NOW - 30 * MIN
};

export const PASSKEYS = piece('branch:feat/passkeys', 'Move sign-in to passkeys', {
  titleFrom: 'backlog', terminals: [agent('t-auth', 'auth', 'needs-input')], folders: ['/home/mira/orchard-api'],
  backlog: [{ id: 'b-passkeys', title: 'Passkey sign-in', state: 'running', priority: 'high', by: 'terminal', processId: 't-auth' }],
  stage: stage('branch', 'waits-for-user', { since: NOW - 52 * MIN }),
  goal: { id: SIGN_IN.id, title: SIGN_IN.title, state: 'open', dueOn: '2026-03-20' }, goalChoice: 'v-2'
});
const LIMITS = piece('branch:feat/rate-limits', 'Rate limits per customer', {
  pullRequests: [{ number: 41, by: 'branch' }], terminals: [agent('t-limits', 'limits', 'working', 'codex')], stage: stage('checks', 'checks-running'), finish: finish(),
  issues: [{ number: 12, title: 'One customer can use up the quota', url: 'https://github.com/acme/orchard-api/issues/12', by: 'pull-request' }]
});
const STALE = piece('branch:fix/slow-login', 'Faster first sign-in', {
  pullRequests: [{ number: 36, by: 'branch' }], stage: stage('checks', 'conflicts', { since: NOW - 26 * HOUR, unattended: true }),
  finish: finish({ state: 'longer-than-usual', startedAt: NOW - 3 * DAY, longer: 2, halfBy: null, mostBy: null }),
  earlier: [{ processId: 't-old', name: 'login', agent: 'claude', now: 'ended', firstSeenAt: NOW - 3 * DAY, lastSeenAt: NOW - 26 * HOUR, by: 'seen' }], earlierTotal: 1
});
export const LOADTEST = piece('item:b-load', 'Load test the new sign-in', {
  titleFrom: 'backlog', stage: stage('task', 'queued', { done: [] }), backlog: [{ id: 'b-load', title: 'Load test the new sign-in', state: 'queued', priority: 'normal', by: 'itself', processId: null }],
  suggestions: [SUGGESTS]
});
const OFFLINE = piece('branch:feat/offline', 'Offline sync for the phone app', { terminals: [agent('t-sync', 'sync', 'needs-input')], pullRequests: [{ number: 88, by: 'branch' }], stage: stage('pull-request', 'draft') });
const MAPS = piece('branch:chore/maps-5', 'Upgrade the map library', { pullRequests: [{ number: 90, by: 'branch' }], stage: stage('checks', 'checks-failed'), finish: finish({ state: 'no-basis', longer: 0, halfBy: null, mostBy: null }) });
const SNAPSHOTS = piece('branch:feat/zstd', 'Compress old snapshots', { pullRequests: [{ number: 91, by: 'branch' }], stage: stage('merge', 'in-merge-queue'), finish: finish({ longer: 34, halfBy: NOW + 40 * MIN, mostBy: NOW + 70 * MIN }) });
const FONTS = piece('branch:spike/fonts', 'Try a new font engine', { titleFrom: 'branch', stage: stage('branch', 'resting', { since: null }) });

const ASKS = waiting('question', 'Keep password sign-in for old accounts?', {
  key: ORCHARD, project: 'orchard-api', surfaceId: 's-1', owner: { processId: 't-auth', name: 'auth', agent: 'claude' }
});
const ALLOWS = waiting('permission', 'Delete the old index on the test copy', {
  since: NOW - 18 * MIN, key: TIDEPOOL, project: 'tidepool', noticeId: 'n-2', owner: { processId: 't-sync', name: 'sync', agent: 'claude' }
});
const FINDINGS = waiting('checks-failed', 'Upgrade the map library', { since: NOW - 12 * MIN, key: TIDEPOOL, project: 'tidepool', number: 90, url: 'https://github.com/acme/tidepool/pull/90', readAt: NOW - 2 * MIN });
const CLASH = waiting('conflicts', 'Faster first sign-in', { since: NOW - 26 * HOUR, key: ORCHARD, project: 'orchard-api', number: 36, url: 'https://github.com/acme/orchard-api/pull/36', readAt: NOW - 2 * MIN });

const orchardHere = () => project(ORCHARD, 'orchard-api', [PASSKEYS, LIMITS, STALE, LOADTEST], {
  counts: counts({ needsYou: 1, forAgents: 1, running: 1, queued: 1, unattended: 1, pullRequests: 2, issues: 3 }), next: { pieceId: LIMITS.id, title: LIMITS.title, finish: finish() }
});
/** The other host's copy of a piece has the terminal that is there. */
const LIMITS_THERE: WorkPiece = { ...LIMITS, terminals: [agent('t-load', 'load', 'working', 'codex')] };
const orchardThere = () => project(ORCHARD, 'orchard-api', [LIMITS_THERE], { counts: counts({ running: 1, pullRequests: 2, issues: 3 }), github: read('ok', { readAt: NOW - 5 * MIN }) });
const tidepool = () => project(TIDEPOOL, 'tidepool', [OFFLINE, MAPS, SNAPSHOTS], {
  counts: counts({ needsYou: 1, forAgents: 1, running: 2, pullRequests: 3, drafts: 1, issues: 0 }), next: { pieceId: SNAPSHOTS.id, title: SNAPSHOTS.title, finish: SNAPSHOTS.finish! }
});
const paperkite = () => project(PAPERKITE, 'paperkite', [FONTS], {
  github: read('not-github', { text: 'This project has no GitHub repository' }), counts: counts({ pullRequests: null, drafts: null, issues: null })
});

const RUNS = [
  run('r-1', 'Unit tests', { project: 'orchard-api' }),
  run('r-2', 'Nightly model check', { state: 'waiting', startedAt: null, expectedStartAt: NOW + 25 * MIN, expectedEndAt: NOW + 2 * HOUR, place: 1, holdsPlace: true, holdsPlaceUntil: NOW + 4 * HOUR, waitingOn: 'cores', cores: 12 }),
  run('r-3', 'Trial build', { state: 'waiting', startedAt: null, expectedEndAt: null, expectedSeconds: null, basisRuns: 1, place: 2 })
];
const CELLAR = machine('cellar', RUNS, { cores: 32, memMb: 98_304, freeCores: 4, maintenance: [{ from: NOW + 11 * HOUR, until: NOW + 15 * HOUR, what: 'Maintenance' }] });
const ATTIC = machine('attic', [run('r-4', 'Browser tests', { expectedEndAt: null, startedAt: NOW - 3 * HOUR })], { freeCores: 0 });
const GARAGE = machine('garage', [], { state: 'away', text: 'Does not answer', asOf: NOW - 3 * HOUR, freeCores: null, freeMemMb: null });

const CLAUDE = account('claude-main', 'claude', 'Claude, main', {
  leftPct: 23, refillsAt: NOW + 16 * HOUR, emptyFrom: NOW + 30 * MIN, emptyUntil: NOW + 3 * HOUR, emptyLimit: 'day',
  limits: [{ name: 'day', leftPct: 23, refillsAt: NOW + 16 * HOUR, oneModel: null }, { name: 'week', leftPct: 61, refillsAt: NOW + 3 * DAY, oneModel: null }]
});
/** Tight for hours, and stopped for days: the limit with the least left is not the one that runs out. */
export const WEEK_RUNS_OUT = account('claude-spare', 'claude', 'Claude, spare', {
  leftPct: 25, refillsAt: NOW + 4 * HOUR, emptyFrom: NOW + 2 * HOUR, emptyUntil: NOW + 5 * HOUR, emptyLimit: 'week',
  limits: [{ name: '5h', leftPct: 25, refillsAt: NOW + 4 * HOUR, oneModel: false }, { name: 'week', leftPct: 50, refillsAt: NOW + 3 * DAY, oneModel: false }]
});
const CODEX = account('codex', 'codex', 'Codex');
const GEMINI = account('gemini', 'gemini', 'Gemini', { state: 'unknown', asOf: null, leftPct: null, refillsAt: null });

const LINE = (): PlannedItem[] => [
  planned('b-passkeys', 'Passkey sign-in', { priority: 'high', state: 'running', place: null, startedAt: NOW - 3 * HOUR, starts: null, ends: range(NOW + 20 * MIN, NOW + 2 * HOUR) }),
  planned('b-load', 'Load test the new sign-in', { place: 1 }),
  planned('b-digest', 'Weekly digest e-mail', { project: TIDEPOOL, projectName: 'tidepool', agent: 'codex', place: 2, starts: range(NOW + 2 * HOUR, NOW + 5 * HOUR), ends: range(NOW + 4 * HOUR, NOW + 9 * HOUR) }),
  planned('b-guide', 'Getting started guide', { agent: 'gemini', place: 3, starts: range(NOW + 3 * HOUR, null), ends: null, unknown: 'no-basis' })
];

export interface PlanScene {
  overview: PlanHost<OverviewResult>[];
  machines: PlanHost<MachinesResult>[];
  accounts: PlanHost<AccountsResult>[];
  backlog: PlanHost<BacklogPlan>[];
  /** By `<hostKey> <the host's project key>`. */
  work: Record<string, WorkResult>;
  /** What this computer's `backlog:list` answers, where a scene needs more of the items than their plan says. */
  listed?: Record<string, unknown>;
  /** What each host's `backlog.graph` answers; absent: no task is in any backlog. */
  graph?: PlanHost<TaskGraphResult>[];
  /** What this computer's `project:list` answers: a project its registry holds is one that work can be added to. */
  registered?: { projects: Array<Record<string, unknown>> };
  /** What this computer's `post:list` answers. */
  posts?: Array<Record<string, unknown>>;
  /** What `goal:list` answers, and what the page changed of it (goal-fixtures.ts); made with the first question. */
  goals?: PlanHost<GoalsResult>[];
  /** Hosts that have not got the last change of the goals. */
  behind?: Array<{ hostKey: string; label: string; connected: boolean }>;
  /** What a merge replaced, by the goal's id. */
  replaced?: Record<string, Goal[]>;
  /** What the user corrected, and the pieces as they are proven (correct-fixtures.ts). */
  corrected?: { said: KeptByHost[]; overview: PlanHost<OverviewResult>[]; work: Record<string, WorkResult> };
  deleted?: Record<string, { goal: Goal; pieces: Array<{ project: string; piece: string; choice: string }> }>;
}

export const workAt = (hostKey: string, key: string) => `${hostKey} ${key}`;

function normal(): PlanScene {
  return {
    overview: [
      host(overview([orchardHere(), tidepool(), paperkite()], attention([ASKS, ALLOWS], [CLASH, FINDINGS]))),
      second(overview([orchardThere()], attention([], []), { daemonInstanceId: 'daemon-b' }))
    ],
    // Both hosts know the same machines; the newest answer of one that schedules is the one to show.
    machines: [
      host(machines([CELLAR, ATTIC, GARAGE])),
      second(machines([{ ...CELLAR, runs: [], runsTotal: 0 }], { at: NOW - 40_000, daemonInstanceId: 'daemon-b' }))
    ],
    accounts: [
      host(accounts([CLAUDE, CODEX, GEMINI])),
      // The same sign-in there: every daemon makes its own id for it.
      second(accounts([{ ...CLAUDE, id: 'claude-on-cellar', asOf: NOW - 3 * MIN }], { daemonInstanceId: 'daemon-b' }))
    ],
    backlog: [host(backlog(LINE())), second(backlog([], { host: 'cellar', order: 'order-b', usual: [], runs: 0 }))],
    work: {
      [workAt(LOCAL, ORCHARD)]: work(ORCHARD, 'orchard-api', [PASSKEYS, LIMITS, STALE, LOADTEST], {
        github: github({
          pullRequests: [
            pullRequest(41, 'Rate limits per customer', 'feat/rate-limits', { closes: [{ number: 12, title: 'One customer can use up the quota', url: 'https://github.com/acme/orchard-api/issues/12' }], closesTotal: 1 }),
            pullRequest(36, 'Faster first sign-in', 'fix/slow-login', { mergeable: 'conflicts', createdAt: NOW - 3 * DAY, updatedAt: NOW - 26 * HOUR })
          ],
          issues: [{ number: 12, title: 'One customer can use up the quota', url: 'https://github.com/acme/orchard-api/issues/12', author: 'theo', createdAt: NOW - 9 * DAY, updatedAt: NOW - DAY, labels: ['bug'], assignees: [], milestone: 'Spring release', dueAt: NOW + 2 * DAY },
            { number: 19, title: 'Sign-in page has no Dutch text', url: 'https://github.com/acme/orchard-api/issues/19', author: 'mira', createdAt: NOW - 2 * DAY, updatedAt: NOW - 2 * DAY, labels: [], assignees: ['theo'], milestone: null, dueAt: null }],
          issuesTotal: 3,
          merged: [merged(35, 'Shorter links in mails', 6 * HOUR, 20 * HOUR), merged(33, 'One place for the prices', 2 * DAY, 3 * DAY)]
        }),
        tasks: tasks({ state: 'ok', text: null, readAt: NOW - 3 * MIN, total: 5, more: true, workspaces: ['orchard'], counts: { todo: 1, blocked: 1, backlog: 3 }, tasks: [task('t-1', 'Write the sign-in guide'), task('t-2', 'Ask the bank for a test account', { status: 'blocked', priority: 'high' })] })
      }),
      [workAt(SECOND, ORCHARD)]: work(ORCHARD, 'orchard-api', [LIMITS_THERE], { daemonInstanceId: 'daemon-b' }),
      [workAt(LOCAL, TIDEPOOL)]: work(TIDEPOOL, 'tidepool', [OFFLINE, MAPS, SNAPSHOTS], { github: github({
        repo: 'acme/tidepool', url: 'https://github.com/acme/tidepool',
        pullRequests: [
          pullRequest(88, 'Offline sync for the phone app', 'feat/offline', { draft: true, checks: NO_CHECKS }),
          pullRequest(90, 'Upgrade the map library', 'chore/maps-5', { review: 'required', checks: { ...NO_CHECKS, state: 'failed', passed: 5, failed: 2, failedNames: ['unit tests', 'browser tests'] } }),
          pullRequest(91, 'Compress old snapshots', 'feat/zstd', { review: 'approved', checks: { ...NO_CHECKS, state: 'passed', passed: 8 }, mergeQueue: { position: 2, state: 'queued', since: NOW - 9 * MIN, estimatedMs: 40 * MIN } })
        ]
      }) }),
      [workAt(LOCAL, PAPERKITE)]: work(PAPERKITE, 'paperkite', [FONTS], { usual: null, github: github({ state: 'not-github', text: 'This project has no GitHub repository', host: null, repo: null, url: null, readAt: null, checkedAt: null, defaultBranch: null }) })
    }
  };
}

const one = (o: OverviewResult, m: MachinesResult, a: AccountsResult, b: BacklogPlan): PlanScene =>
  ({ overview: [host(o)], machines: [host(m)], accounts: [host(a)], backlog: [host(b)], work: {} });

const laptop = () => machines([machine('laptop', [], { cores: 8, memMb: 16_384, freeCores: 5, freeMemMb: 9_216 })], { schedules: false });
const noReader = () => accounts([], { available: false, text: 'Nothing on this host can read the limits of AI accounts' });
const idleLine = () => backlog([], { usual: [], runs: 0 });

/** A stranger's laptop before its first project. */
const empty = (): PlanScene => one(overview([], attention([], [])), laptop(), noReader(), idleLine());

/** Work, and none of it waits for the user. */
function nothingWaits(): PlanScene {
  const answered = (x: WorkPiece) => (x.stage?.state === 'waits-for-user' ? { ...x, stage: stage('branch', 'working') } : x);
  const s = normal();
  const o = s.overview[0].result!;
  s.overview[0].result = {
    ...o,
    attention: attention([], [CLASH, FINDINGS]),
    projects: o.projects.map((p) => ({
      ...p, counts: { ...p.counts, needsYou: 0 }, pieces: p.pieces.map(answered)
    }))
  };
  for (const w of Object.values(s.work)) w.pieces = w.pieces.map(answered);
  return s;
}

const LONE = piece('terminal:t-9', 'fonts', { titleFrom: 'terminal', terminals: [agent('t-9', 'fonts')], stage: stage('branch', 'working', { done: [] }) });
/** One laptop with a project, no GitHub, no tracker, no scheduler and nothing that reads AI limits. */
const noSources = (): PlanScene => ({
  ...one(overview([project(PAPERKITE, 'paperkite', [LONE], {
    github: read('not-installed', { text: 'The GitHub command line tool is not on this host' }), tasks: read('not-installed'),
    counts: counts({ running: 1, pullRequests: null, drafts: null, issues: null })
  })], attention([], [], { projectsNotRead: 1 })), laptop(), noReader(), idleLine()),
  work: {
    [workAt(LOCAL, PAPERKITE)]: work(PAPERKITE, 'paperkite', [LONE], {
      usual: null, github: github({ state: 'not-installed', text: 'The GitHub command line tool is not on this host', host: null, repo: null, url: null, readAt: null, checkedAt: null, defaultBranch: null }), tasks: tasks({ state: 'not-installed' })
    })
  }
});

/** What was read is a day old and cannot be read again now. */
function oldData(): PlanScene {
  const s = normal();
  const then = NOW - 26 * HOUR;
  const o = s.overview[0].result!;
  s.overview[0].result = { ...o, projects: o.projects.map((p) => (p.github.state === 'ok' ? { ...p, github: read('error', { text: 'GitHub was not reached', readAt: then }) } : p)) };
  s.overview.length = 1;
  for (const w of Object.values(s.work)) if (w.github.state === 'ok') w.github = { ...w.github, state: 'error', text: 'GitHub was not reached', readAt: then };
  s.accounts = [host(accounts([{ ...CLAUDE, state: 'old', asOf: then, emptyFrom: null, emptyUntil: null, emptyLimit: null }]))];
  s.machines = [host(machines([{ ...CELLAR, state: 'away', text: 'Does not answer', asOf: then }, GARAGE]))];
  return s;
}

/** The second host does not answer, so nothing of it is known now. */
function hostAway(): PlanScene {
  const s = normal();
  const away = { error: 'The host did not answer in time' };
  s.overview[1] = second<OverviewResult>(null, away);
  s.machines[1] = second<MachinesResult>(null, away);
  s.accounts[1] = second<AccountsResult>(null, away);
  s.backlog[1] = second<BacklogPlan>(null, away);
  return s;
}

/** The host with most of the work is not connected any more: what it said last is still here. */
function hostGone(): PlanScene {
  const s = normal();
  const [here, there] = s.overview;
  s.overview = [{ ...here, result: there.result }, { ...there, result: here.result, error: 'The host is not connected', away: true }];
  return s;
}

/** The second host runs a daemon from before these questions. */
function olderHost(): PlanScene {
  const s = normal();
  s.overview[1] = second<OverviewResult>(null, { unsupported: true });
  s.machines[1] = second<MachinesResult>(null, { unsupported: true });
  s.accounts[1] = second<AccountsResult>(null, { unsupported: true });
  s.backlog[1] = second<BacklogPlan>(null, { unsupported: true });
  return s;
}

/** The daemon has just started: it knows its projects and is still reading what they have. */
function firstRead(): PlanScene {
  const s = normal();
  const o = s.overview[0].result!;
  s.overview = [host({
    ...o, reading: o.projects.length, attention: attention([ASKS], [], { projectsNotRead: 2 }),
    projects: o.projects.map((p) => ({ ...p, github: read(null), tasks: read(null), next: null, counts: { ...p.counts, forAgents: 0, pullRequests: null, drafts: null, issues: null } }))
  })];
  return s;
}

const LONG = 'Keep every customer signed in while the session store moves from one region to the other, without asking anybody for a password twice and without losing what they had open';

function longTitles(): PlanScene {
  const s = normal();
  const o = s.overview[0].result!;
  const name = 'the-very-long-name-of-a-repository-that-nobody-ever-shortened-because-it-is-everywhere-by-now';
  s.overview[0].result = {
    ...o,
    attention: attention([{ ...ASKS, title: `${LONG}. ${LONG}`.slice(0, 300), project: name }], [{ ...CLASH, title: LONG, project: name }]),
    projects: o.projects.map((p, i) => (i > 0 ? p : { ...p, name, pieces: p.pieces.map((x) => ({ ...x, title: LONG })), next: p.next && { ...p.next, title: LONG } }))
  };
  s.backlog[0].result!.items.forEach((i) => { i.title = LONG; i.projectName = name; });
  const w = s.work[workAt(LOCAL, ORCHARD)];
  const long = <T extends { title: string }>(l: T[]): T[] => l.map((x) => ({ ...x, title: LONG }));
  s.work[workAt(LOCAL, ORCHARD)] = {
    ...w, name, pieces: long(w.pieces), tasks: { ...w.tasks, tasks: long(w.tasks.tasks) },
    github: { ...w.github, pullRequests: long(w.github.pullRequests), issues: long(w.github.issues), merged: long(w.github.merged) }
  };
  return s;
}

const NAMES = ['atlas-tiles', 'bramble-ui', 'cinder-build', 'copperline', 'driftwood', 'ember-mail', 'fernway-site', 'gullwing', 'harbor-cli', 'inkwell', 'juniper-auth', 'kestrel',
  'lumen-notes', 'marrow-db', 'nettle', 'orchard-api', 'paperkite', 'quillfeed', 'rookery', 'saddlebag', 'tidepool', 'umber', 'violet-forms', 'wickerwork', 'yarrow'];

/** 25 projects: some busy, one that waits for the user, most quiet. */
function many(): PlanScene {
  const s = normal();
  const list = NAMES.map((n, i) => {
    const key = `origin:github.com/acme/${n}`;
    const busy = i % 5 === 0;
    const pieces = busy ? [piece('branch:feat/one', `The next part of ${n}`, { stage: stage(STEPS[i % 5 === 0 ? (i / 5) % 5 : 0], 'working'), finish: i % 2 ? null : finish() })] : [];
    return project(key, n, pieces, { counts: counts({ running: pieces.length, needsYou: n === 'orchard-api' ? 1 : 0, issues: i }) });
  });
  s.overview = [host(overview(list, attention([ASKS], [])))];
  return s;
}

/** Late by a date, late by what is usual here, in time, and with nothing to measure by. */
function lateWork(): PlanScene {
  const s = normal();
  const judged: Record<string, WorkLate> = {
    [LIMITS.id]: late({ by: 'date', limitAt: Date.UTC(2026, 2, 11), samples: null, milestone: 'Spring release' }),
    [STALE.id]: late({ waitedMs: 3 * HOUR }),
    [PASSKEYS.id]: late({ state: 'in-time', limitAt: NOW + 5 * HOUR }),
    [MAPS.id]: late({ state: 'no-basis', by: null, limitAt: null, samples: null, missing: 'too-few-merged' })
  };
  const judge = <T extends { pieces: WorkPiece[] }>(p: T): T => ({ ...p, pieces: p.pieces.map((x) => ({ ...x, late: judged[x.id] ?? null })) });
  for (const h of s.overview) {
    h.result!.projects = h.result!.projects.map(judge).map((p) => ({
      ...p, counts: { ...p.counts, late: p.pieces.some((x) => x.late && x.late.state !== 'no-basis') ? p.pieces.filter((x) => x.late?.state === 'late').length : null }
    }));
  }
  for (const [at, w] of Object.entries(s.work)) {
    s.work[at] = { ...judge(w), github: { ...w.github, issues: w.github.issues.map((i) => (i.number === 12 ? { ...i, dueAt: Date.UTC(2026, 2, 10) } : i)) } };
  }
  return s;
}

const RELAYS = 'origin:github.com/acme/paper-relay';
/** A line with three projects in it, one of them paused, on a second host too; runs of every kind, and an idle machine. */
function busyLine(): PlanScene {
  const s = normal();
  const at = (h: number) => range(NOW + h * HOUR, NOW + (h + 2) * HOUR);
  const tide = { project: TIDEPOOL, projectName: 'tidepool' };
  s.backlog[0].result = backlog([
    ...LINE(),
    planned('b-tiles', 'Draw the map in tiles', { ...tide, place: 4, starts: at(6), ends: at(9) }),
    planned('b-dutch', 'Dutch text for the sign-in page', { place: 5, starts: at(9), ends: at(12) }),
    planned('b-storms', 'Storm warnings on the map', { ...tide, place: 6, priority: 'low', starts: at(28), ends: at(31) }),
    planned('b-relay', 'Send the relay log somewhere safe', { project: RELAYS, projectName: 'paper-relay', place: null, starts: null, ends: null, unknown: 'paused' })
  ], { paused: { global: false, projects: [RELAYS] } });
  s.backlog[1].result = backlog([planned('c-index', 'Rebuild the search index', { ...tide, place: 1 })], { host: 'cellar', order: 'order-b', runs: 4 });
  const more = [
    run('r-5', 'Kept free for the release', { state: 'held', kind: null, cores: 8, expectedEndAt: null, basisRuns: null }),
    run('r-6', 'Package for every system', { state: 'waiting', project: 'tidepool', startedAt: null, expectedStartAt: NOW + 3 * HOUR, expectedEndAt: NOW + 4 * HOUR, place: 3, waitingOn: 'memory' })
  ];
  s.machines = [host(machines([{ ...CELLAR, runs: [...RUNS, ...more], runsTotal: 7 }, ATTIC, GARAGE, machine('loft', [])]))];
  s.accounts = [host(accounts([CLAUDE, WEEK_RUNS_OUT, CODEX, GEMINI]))];
  return s;
}

/** Work with plans: two that run, four ready ones, and entered ones for each reason a person meets. */
function readyWork(): PlanScene {
  const s = busyLine();
  const tide = { project: TIDEPOOL, projectName: 'tidepool' };
  const relay = { project: RELAYS, projectName: 'paper-relay' };
  const plan = (summary: string, touches: string[], o: Record<string, unknown> = {}) => ({
    summary, touches, touchesTotal: touches.length, commit: '4f0c2ab91d', checkedAt: NOW - 25 * MIN, testedBy: 'npm test', needs: { cores: 4, memMb: 4096 },
    questions: [], writtenBy: 'claude', writtenAt: NOW - 2 * HOUR, ...o
  });
  const used = { tries: 1, seconds: 214, inputTokens: 61_000, cachedTokens: 412_000, outputTokens: 5_200, listCostUsd: 0.84 };
  const line: PlannedItem[] = s.backlog[0].result!.items.filter((i) => i.id !== 'b-relay').map((i) => (i.state === 'queued' ? { ...i, state: 'ready' } : i));
  s.backlog[0].result = { ...s.backlog[0].result!, items: line, paused: { global: false, projects: [] } };
  const plans: Record<string, unknown> = {
    'b-load': plan('Runs 200 sign-ins a second against a test copy and writes down where it slows.', ['tests/load/', 'docs/load.md']),
    'b-digest': plan('Collects the week per person and sends one e-mail on Monday morning.', ['src/digest/', 'templates/digest.html'], { needs: { cores: 2, memMb: 2048 } }),
    'b-guide': plan('A page that takes a new user from the download to the first orchard.', ['docs/start/']),
    'b-tiles': plan('Draws only the tiles in view and keeps the last 200.', ['src/map/tiles/'], { needs: { cores: 6, memMb: 8192 } }),
    'b-dutch': plan('Adds the Dutch strings and a check that none is missing.', ['src/i18n/nl.json', 'tests/i18n/']),
    'b-storms': plan('Shows a band over the coast while a warning holds.', ['src/map/warnings/'])
  };
  const wire = (o: Record<string, unknown>, i: number) => ({
    project: ORCHARD, projectName: 'orchard-api', agent: 'claude', priority: 'normal', rank: (i + 1) * 1000, attempts: 0, createdAt: new Date(NOW - (30 - i) * HOUR).toISOString(), prompt: String(o.title), ...o
  });
  const why = (code: string, text: string, itemId?: string) => ({ code, text, itemId });
  s.listed = {
    items: [
      ...line.map((p) => ({ id: p.id, project: p.project, projectName: p.projectName, title: p.title, agent: p.agent, priority: p.priority, state: p.state,
        ...(p.state === 'running' ? { startedAt: new Date(p.startedAt!).toISOString(), activity: 'working', processId: 'p-auth', attempts: 1 } : { planning: { revision: 3, plan: plans[p.id], used } }) })),
      { id: 'e-colour', ...tide, title: 'Colours for people who mix up red and green', state: 'entered', planning: { revision: 4, used, asks: true,
        plan: plan('Two palettes; the person picks one in the settings.', ['src/map/colours.ts'], { questions: ['Should the new palette be the one everybody gets at first?'] }),
        why: why('question', 'A question about it is open') } },
      { id: 'e-mail', title: 'Reset a password by e-mail', state: 'entered', planning: { revision: 1, now: true, since: NOW - 4 * MIN, why: why('no-plan', 'It has no plan yet') } },
      { id: 'e-limit', title: 'Limit sign-in attempts per address', state: 'entered', planning: { revision: 5, used, plan: plan('Counts failed attempts per address.', ['src/auth/']),
        why: why('overlaps', 'Changes the same files as Passkey sign-in, which runs', 'b-passkeys') } },
      { id: 'e-tides', ...tide, title: 'Tide tables for next year', state: 'entered', planning: { revision: 3, used, plan: plan('Imports the new tables.', ['data/tides/']),
        why: why('code-changed', 'main changed src/map/ since its plan was checked. Being checked again') } },
      { id: 'e-relay', ...relay, title: 'Send the relay log somewhere safe', state: 'entered', planning: { revision: 1, why: why('no-plan', 'It has no plan yet') } },
      { id: 'd-export', title: 'Export the harvest as a table', state: 'finished', attempts: 1, startedAt: new Date(NOW - 9 * HOUR).toISOString(), endedAt: new Date(NOW - 7 * HOUR).toISOString() },
      { id: 'd-flaky', ...tide, title: 'Find why the map test fails at night', state: 'failed', reason: 'The agent ended before it was done', attempts: 1, startedAt: new Date(NOW - 6 * HOUR).toISOString(), endedAt: new Date(NOW - 5 * HOUR).toISOString() }
    ].map(wire),
    paused: { global: false, projects: [] }, maxRunning: 2, running: 1, capacity: { provider: 'local', state: 'ok', text: '6 cores free' },
    plans: { onItsOwn: true, writer: true, accountShort: false, tellsWhenPlanned: true, used, usedItems: 9 }, daemonInstanceId: 'daemon-1', persistent: true
  };
  s.posts = [{
    id: 'n-colour', projectKey: TIDEPOOL, projectName: 'tidepool', kind: 'action', severity: 'info', demand: 'decide', category: 'beagleterm.plan', state: 'open', answerable: true,
    title: 'Should the new palette be the one everybody gets at first?', summary: null,
    body: 'For the plan of “Colours for people who mix up red and green”.\n\nTwo palettes; the person picks one in the settings.',
    itemId: 'e-colour', from: { processId: null, name: 'BeagleTerm', agent: null }, createdAt: new Date(NOW - 2 * HOUR).toISOString(), updatedAt: new Date(NOW - 2 * HOUR).toISOString(),
    readAt: null, actions: [], round: { protocol: 'question', id: 'plan:e-colour:4', state: 'open', bind: 'item', questions: [{
      id: 'q1', kind: 'choice', prompt: null, freeText: true, multiline: true, min: 0, max: 1, required: true, recommended: ['o1'], why: 'Most people never open the settings',
      options: [{ id: 'o1', label: 'Yes, for everybody', detail: 'The old one stays in the settings' }, { id: 'o2', label: 'Only for those who pick it' }]
    }] }
  }];
  // The daemon lists the question of a plan with what else waits for the user, and counts it for its project.
  const o = s.overview[0].result!;
  const asks = waiting('question', 'Should the new palette be the one everybody gets at first?', { since: NOW - 2 * HOUR, key: TIDEPOOL, project: 'tidepool', itemId: 'e-colour', noticeId: 'n-colour' });
  s.overview[0].result = {
    ...o, attention: { ...o.attention, needsYou: [asks, ...o.attention.needsYou], needsYouTotal: o.attention.needsYouTotal + 1 },
    projects: o.projects.map((p) => (p.key === TIDEPOOL ? { ...p, counts: { ...p.counts, needsYou: p.counts.needsYou + 1 } } : p))
  };
  return s;
}

/** What can be said of late before everything is read: a first commit still to come, more issues than were read, a branch name used again. */
function lateUnread(): PlanScene {
  const s = lateWork();
  const judged: Record<string, Partial<WorkPiece>> = {
    [LIMITS.id]: { late: late({ by: 'date', limitAt: Date.UTC(2026, 2, 11), samples: null, milestone: 'Spring release', ofThoseRead: true }), issuesMore: true },
    [STALE.id]: { late: late(), mergedBefore: { number: 22, title: 'Sign-in in two steps', mergedAt: NOW - 9 * DAY, by: 'branch' } },
    [LOADTEST.id]: { late: late({ state: 'no-basis', by: null, limitAt: null, samples: null, missing: 'start-not-read' }), finish: finish({ state: 'no-basis', startedAt: null, longer: 0, halfBy: null, mostBy: null }), stage: stage('branch', 'working') }
  };
  const judge = <T extends { pieces: WorkPiece[] }>(p: T): T => ({ ...p, pieces: p.pieces.map((x) => ({ ...x, ...judged[x.id] })) });
  for (const h of s.overview) h.result!.projects = h.result!.projects.map(judge).map((p) => ({ ...p, counts: { ...p.counts, ...(p.pieces.some((x) => x.id === LOADTEST.id) ? { running: 2, queued: 0 } : {}), atLeast: p.counts.late === null ? [] : ['late'] } }));
  for (const [at, w] of Object.entries(s.work)) s.work[at] = judge(w);
  return s;
}

/** A project with more open pull requests than one read goes through, two terminals whose folder hangs, and a next piece without a time. */
function cutShort(): PlanScene {
  const s = normal();
  const o = s.overview[0].result!;
  const [orchard, tide, ...rest] = o.projects;
  s.overview[0].result = {
    ...o, attention: { ...o.attention, forAgentsTotal: 13, forAgentsAtLeast: true, terminalsNotPlaced: 2 },
    projects: [
      { ...orchard, piecesTotal: 351, counts: { ...orchard.counts, forAgents: 12, unattended: 340, pullRequests: 420, atLeast: ['forAgents', 'running', 'unattended', 'piecesTotal'] } },
      { ...tide, next: { ...tide.next!, finish: finish({ state: 'no-basis', startedAt: null, longer: 0, halfBy: null, mostBy: null }) } }, ...rest
    ]
  };
  const w = s.work[workAt(LOCAL, ORCHARD)];
  const inBrief = pullRequest(7, 'Shorter start page', 'feat/start-page', {
    brief: true, checks: { state: 'failed', passed: 4, failed: 2, cancelled: 0, skipped: 0, running: 0, failedNames: [], runningNames: [] }
  });
  // Its daemon says when it read this one: older than the rest.
  const readBefore = pullRequest(8, 'Say what the search looked at', 'feat/search-words', { brief: true, readAt: NOW - 8 * MIN });
  s.work[workAt(LOCAL, ORCHARD)] = {
    ...w, piecesTotal: 351, terminalsNotPlaced: 1, github: { ...w.github, pullRequests: [...w.github.pullRequests, inBrief, readBefore], pullRequestsTotal: 420 }
  };
  return s;
}

/** The merge queue of one project has not moved for hours: its first piece still has an estimate, which counts for nothing now. */
function standsStill(): PlanScene {
  const s = normal();
  const still = <T extends { pieces: WorkPiece[] }>(p: T): T =>
    ({ ...p, pieces: p.pieces.map((x) => (x.id === SNAPSHOTS.id ? { ...x, stage: stage('merge', 'stalled', { since: NOW - 3 * HOUR }) } : x)) });
  for (const h of s.overview) {
    h.result!.projects = h.result!.projects.map(still).map((p) => (p.key === TIDEPOOL ? { ...p, next: null, counts: { ...p.counts, running: p.counts.running - 1 } } : p));
  }
  for (const [at, w] of Object.entries(s.work)) s.work[at] = still(w);
  return s;
}

/** GitHub is read less often for now: what was read stays, and the overview still has projects it waits for. */
function heldBack(): PlanScene {
  const s = normal();
  const held = { state: 'rate-limited', text: 'Read less often for now, so your GitHub login keeps requests for your own use', readAt: NOW - 3 * HOUR, resumesAt: NOW + 50 * MIN };
  const o = s.overview[0].result!;
  s.overview = [host({ ...o, reading: 2, projects: o.projects.map((p) => (p.github.state === 'ok' ? { ...p, github: held } : p)) })];
  for (const w of Object.values(s.work)) if (w.github.state === 'ok') w.github = { ...w.github, ...held };
  return s;
}

/** Every world a screen has to look right in. */
/** Tasks in every state, some waiting for others. */
function withTasks(): PlanScene {
  const s = readyWork();
  const at = (ago: number) => new Date(NOW - ago).toISOString();
  const done = {
    id: 'b-done', project: ORCHARD, projectName: 'orchard-api', agent: 'claude', priority: 'normal', rank: 900, attempts: 1, state: 'finished', title: 'Shorter links in mails',
    prompt: 'Links in our mails break over two lines in some programs. Make them shorter.', createdAt: at(8 * HOUR), startedAt: at(5 * HOUR), endedAt: at(2 * HOUR), processId: null,
    lastMessage: 'Links in mails are 32 characters now. Old links still open.', worktree: { path: '/home/mira/orchard-wt/35', branch: 'feat/35', state: 'removed' },
    planning: { revision: 2, plan: { summary: 'Short codes that lead to the long address.', touches: ['src/mail/links.ts', 'docs/mails.md'], touchesTotal: 2, reliesOn: [], reliesOnTotal: 0, checkedAt: NOW - 7 * HOUR, testedBy: 'A mail with a long address is sent and its link opened.' } }
  };
  s.listed = { ...s.listed, items: [...(s.listed!.items as unknown[]), done] };
  s.graph = [host(taskGraph())];
  return s;
}

export const scenes = { normal, empty, nothingWaits, noSources, oldData, hostAway, hostGone, olderHost, firstRead, longTitles, many, lateWork, lateUnread, cutShort, standsStill, heldBack, busyLine, readyWork, tasks: withTasks } as const;
export type SceneName = keyof typeof scenes;

// ---- goals ----------------------------------------------------------------------------------------------------------

const goalsOf = (o: Partial<GoalsResult> = {}): GoalsResult => ({ at: NOW, daemonInstanceId: 'daemon-a', store: 'ok', text: null, goals: [], suggestions: [], ...o });
const goalWith = (goal: Goal, pieces: GoalsResult['goals'][number]['pieces'] = [], dueBy: number | null = null) => ({ goal, pieces, piecesTotal: pieces.length, dueBy, overdue: false });

/** What `project.goals` answers: goals with work and a suggestion, none yet, and the two that cannot be read. */
export const goalAnswers = {
  normal: goalsOf({
    goals: [goalWith(SIGN_IN, [{ project: ORCHARD, piece: PASSKEYS_GOAL.piece, choice: 'v-2' }], Date.UTC(2026, 2, 21)), goalWith(FAST_START)], suggestions: [SUGGESTS]
  }),
  none: goalsOf(),
  unavailable: goalsOf({ store: 'unavailable', text: 'The goals on this host could not be read.' }),
  newer: goalsOf({ store: 'newer', text: 'A newer BeagleTerm wrote the goals on this host.' })
} satisfies Record<string, GoalsResult>;

// ---- the backend, played -------------------------------------------------------------------------------------------

/** What the wire carries: nothing where the daemon has nothing to say. */
export function asSent<T>(v: T): T {
  return JSON.parse(JSON.stringify(v, (_k, x) => (x === null ? undefined : x))) as T;
}

/** The line after `move`, with what it does to each item. Made up by swapping places and times; the daemon measures them. */
export function previewOf(plan: BacklogPlan, move: { id: string; beforeId?: string; position?: string; priority?: string }): BacklogPlan {
  const line = plan.items.filter((i) => i.place !== null);
  const real = line.find((i) => i.id === move.id);
  if (!real) return plan;
  const moved = { ...real, priority: move.priority ?? line.find((i) => i.id === move.beforeId)?.priority ?? real.priority };
  const rest = line.filter((i) => i !== real);
  const at = move.beforeId ? rest.findIndex((i) => i.id === move.beforeId) : move.position === 'top' ? 0 : rest.length;
  const next = [...rest.slice(0, at), moved, ...rest.slice(at)].map((i, n): PlannedItem => {
    const slot = line[n];
    const was = { place: i.place, starts: i.starts, ends: i.ends };
    return i.place === slot.place ? i : { ...i, place: slot.place, starts: slot.starts, ends: slot.ends, effect: slot.place! < i.place! ? 'earlier' : 'later', was };
  });
  return { ...plan, items: [...plan.items.filter((i) => i.place === null), ...next] };
}

/** The lines as they were before a move that a scene has made. */
const before = new WeakMap<PlanScene, PlanScene['backlog']>();

/** Makes the move, or puts the last one back: the next read of the line shows it. */
function makeMove(scene: PlanScene, payload: Record<string, unknown>) {
  const back = before.get(scene);
  if ('from' in payload) {
    if (back) scene.backlog = back;
    before.delete(scene);
    return;
  }
  before.set(scene, scene.backlog);
  scene.backlog = scene.backlog.map((h) => {
    if (h.hostKey !== payload.hostKey || !h.result) return h;
    const next = previewOf(h.result, payload as { id: string });
    return { ...h, result: { ...next, order: `${next.order}-moved`, items: next.items.map((i) => ({ ...i, effect: null, was: null })) } };
  });
}

export const UNDO: BacklogUndo = { id: 'b-digest', priority: 'normal', rank: 2000, from: { priority: 'normal', rank: 500 } };

/** The reply to `project:summary` with this scene's projects: their terminals, and two kinds of check in the first one. */
export function summaryOf(scene: PlanScene): unknown {
  const none = {
    terminals: 0, agents: 0, agentsWorking: 0, agentsNeedsInput: 0, agentsIdle: 0, agentsUnknown: 0, unreadNotices: 0,
    operationsRunning: 0, operationsDone: 0, operationsFailed: 0, operationsCancelled: 0, checksRunning: 0, operationsWithFindings: 0
  };
  const times = [40, 44, 41, 60, 43, 39, 42, 47].map((s) => s * 1000);
  const trend = (kind: string, tool: string, bad: number) => ({
    kind, tool, runs: times.length, passedRuns: times.length - 1, failedRuns: 1, medianDurationMs: 42_000, direction: 'steady',
    outcomes: times.map((_, i) => (i === bad ? 'failed' : 'passed')), durationsMs: times
  });
  const checksOn = (daemon: string) => ({
    recent: [{ id: `c-1 ${daemon}`, kind: 'test', tool: 'vitest', state: 'passed', startedAtMs: NOW - 9 * MIN, durationMs: 47_000, passed: 412, failed: 0, skipped: 0, errors: 0, warnings: 0, processId: null }],
    trends: [trend('test', 'vitest', 3), trend('build', 'dotnet', 7)],
    flaky: [{ name: 'Sign-in keeps the page', tool: 'vitest', failures: 1, runs: 8, lastFailedAtMs: NOW - DAY }]
  });
  const summary = (daemon: string) => (p: ProjectOverview, n: number) => {
    const terminals = p.pieces.flatMap((x) => x.terminals.map((t) => ({
      processId: t.processId, name: t.name, agent: t.agent, state: t.state, branch: x.branch ?? 'main', root: x.folders[0] ?? '/home/mira/work', startedAtMs: t.startedAt,
      stateSinceMs: NOW - 12 * MIN, cpuPercent: 10, rssBytes: 200 * 1024 * 1024, procs: 3, ports: [], workingMs: 40 * MIN, needsInputMs: 5 * MIN, idleMs: 0, lastNeedsInputAtMs: null
    })));
    return {
      key: p.key, name: p.name, kind: 'git', state: terminals.some((t) => t.state === 'needs-input') ? 'needs-input' : terminals.length > 0 ? 'working' : 'idle',
      timing: { activeSinceMs: NOW - 3 * HOUR, workingMs: 40 * MIN, needsInputMs: 5 * MIN, idleMs: 0, lastNeedsInputAtMs: null, needsInputSinceMs: null },
      counts: { ...none, terminals: terminals.length, agents: terminals.length }, resources: { measured: true, cpuPercent: 20, rssBytes: 400 * 1024 * 1024, ports: [5173] },
      terminals, checks: n === 0 ? checksOn(daemon) : { recent: [], trends: [], flaky: [] }, features: [], turns: []
    };
  };
  return {
    hosts: scene.overview.flatMap((h) => (h.result
      ? [{ hostKey: h.hostKey, label: h.label, kind: h.kind, error: null, summary: { at: NOW, daemonInstanceId: h.result.daemonInstanceId, promptsShown: true, detail: false, projects: h.result.projects.map(summary(h.result.daemonInstanceId)) } }]
      : []))
  };
}

/** The part of a `project:summary` reply that a request asks for: one host's when it names one. */
export function summaryFor(reply: unknown, payload: Record<string, unknown>): unknown {
  const { hosts } = reply as { hosts: Array<{ hostKey: string }> };
  return { hosts: typeof payload.hostKey === 'string' ? hosts.filter((h) => h.hostKey === payload.hostKey) : hosts };
}

/** The reply of the window's backend to a `plan:*` request in this scene. */
/** What the invented hosts can hold a talk about a project with ("Plan work"). */
const TALK = {
  folder: '/home/mira/orchard',
  agents: [
    { way: 'chat', agent: 'claude', name: 'Claude', missing: null, models: ['opus', 'sonnet'], efforts: ['low', 'medium', 'high'], effortInModel: false },
    { way: 'chat', agent: 'codex', name: 'Codex', missing: null, models: [], efforts: [], effortInModel: false },
    { way: 'chat', agent: 'opencode', name: 'OpenCode', missing: 'OpenCode is not installed on this host', models: [], efforts: [], effortInModel: false },
    { way: 'terminal', agent: 'claude', name: 'Claude', missing: null, models: ['opus', 'sonnet'], efforts: ['low', 'medium', 'high'], effortInModel: false },
    { way: 'terminal', agent: 'agy', name: 'Antigravity', missing: null, models: ['gemini-helium-high'], efforts: ['low', 'high'], effortInModel: true }
  ]
};

export function answerPlan(scene: PlanScene, type: string, payload: Record<string, unknown> = {}): unknown {
  const only = <T>(hosts: PlanHost<T>[]) => ({ hosts: typeof payload.hostKey === 'string' ? hosts.filter((h) => h.hostKey === payload.hostKey) : hosts });
  switch (type) {
    case 'plan:overview': return asSent(only(scene.overview));
    case 'plan:attention': return asSent(only(scene.overview.map((h) => ({ ...h, result: h.result && h.result.attention }))));
    case 'plan:machines': return asSent(only(scene.machines));
    case 'plan:accounts': return asSent(only(scene.accounts));
    case 'plan:backlog': {
      const hosts = only(scene.backlog);
      const move = payload.move as { id: string } | undefined;
      return asSent(move ? { hosts: hosts.hosts.map((h) => (h.result ? { ...h, result: previewOf(h.result, move) } : h)) } : hosts);
    }
    case 'plan:work': {
      const at = scene.overview.find((h) => h.hostKey === payload.hostKey);
      const result = scene.work[workAt(String(payload.hostKey), String(payload.project))] ?? null;
      return asSent({ hosts: [host(result, { hostKey: String(payload.hostKey), label: at?.label, kind: at?.kind, error: result ? null : 'The project is not on this host' })] });
    }
    case 'plan:tasks': return asSent(only(scene.graph ?? [host<TaskGraphResult>({ at: NOW, tasks: [], waits: [], chains: [] })]));
    case 'plan:talkOptions': return asSent({ hosts: [host(TALK, { hostKey: String(payload.hostKey) })] });
    case 'backlog:list':
      if (!scene.listed) throw new Error(`No such question: ${type}`);
      return asSent(scene.listed);
    case 'piece:correct': return answerCorrection(scene, payload);
    case 'plan:move':
      makeMove(scene, payload);
      return asSent({ hostKey: payload.hostKey, undo: UNDO });
    default:
      if (type.startsWith('goal:')) return answerGoals(scene, type, payload);
      throw new Error(`No such question: ${type}`);
  }
}
