/**
 * One project's page, pure: what its hosts answered to `plan:work` made into one, and the words for its pull requests, issues,
 * tasks, runs, checks and links. The daemon says what each of them is and what proves a link; nothing is guessed here.
 */
import { hostInText, hostLabelOf } from './host-name';
import { count, dateText } from './formats.svelte';
import { onHost } from './plan-overview';
import { capitalized, joined, plural } from './plan-words';
import {
  ageText, bestRead, distinctTotal, from, mergePieces, OLD_AFTER_MS, piecesFrom, plannedWords, resumesWords, spanText, whenText, type FromHost, type PlanAttentionItem, type PlanLine, type PlanMachine, type PlanPiece,
  type PlanProject, type PlanTone, type WhenWords
} from './project-plan';
import { windowKeyOf } from './rail-projects';
import type { GitHubWork, Issue, LinkProof, MachineRun, MergedPullRequest, PlanHost, PlannedItem, PullRequest, TrackedTask, TrackedTasks, WorkResult } from '$lib/types/project-plan';
import type { ProjectCheckTrend, ProjectCounts, ProjectTerminal, ProjectView } from '$lib/types/project-summary';

// ---- several hosts, one project ---------------------------------------------------------------------------------------------

export interface ProjectWork { github: GitHubWork; tasks: TrackedTasks; usual: WorkResult['usual']; pieces: PlanPiece[]; piecesTotal: number; /** `piecesTotal` is only the least there is. */ piecesLeast: boolean; terminalsNotPlaced: number }

/** Null until a host has answered. GitHub and the tracker are one for all hosts, so the best read of them is shown. */
export function mergeWork(hosts: PlanHost<WorkResult>[]): ProjectWork | null {
  const ok = hosts.filter((h): h is PlanHost<WorkResult> & { result: WorkResult } => h.result !== null);
  if (ok.length === 0) return null;
  const lists = ok.map((h) => piecesFrom(h.result.pieces, from(h)));
  const pieces = mergePieces(lists);
  const github = bestRead(ok, (h) => h.result.github).result;
  const total = distinctTotal(ok.map((h) => h.result), pieces.length);
  return {
    github: github.github, tasks: bestRead(ok, (h) => h.result.tasks).result.tasks, usual: github.usual ?? ok.find((h) => h.result.usual)?.result.usual ?? null, pieces,
    piecesTotal: total.n, piecesLeast: total.least,
    terminalsNotPlaced: ok.reduce((n, h) => n + h.result.terminalsNotPlaced, 0)
  };
}

interface Read { state: string | null; text: string | null; readAt: number | null; resumesAt?: number | null }
/** ", it is read again from 16:10", of a source that is held back. */
const goesOn = (s: Read, now: number) => { const w = resumesWords({ resumesAt: s.resumesAt ?? null }, now); return w ? `, ${w}` : ''; };

/** Why a source has nothing to show, in one quiet line. Null: it was read. */
export function missingSource(s: Read | null, name: string, now: number): string | null {
  if (!s || s.state === null || s.state === 'reading') return `${name} is being read.`;
  if (s.state === 'ok' || s.readAt !== null) return null;
  const text = s.text ?? NOT_USED[s.state] ?? `${name} could not be read`;
  return `${text.replace(/\.$/, '')}${goesOn(s, now)}.`;
}

const NOT_USED: Record<string, string> = {
  'not-github': 'This project is not on GitHub', 'not-installed': 'It is not used on this computer', 'not-connected': 'No task tracker is connected',
  'no-workspace': 'The task tracker has no place for this project', 'not-signed-in': 'It is not signed in on this computer'
};

/** Said over a list that was read long ago, or not in full. */
export function readNote(s: Read, now: number): string | null {
  if (s.readAt === null || (s.state === 'ok' && now - s.readAt <= OLD_AFTER_MS)) return null;
  return `As read ${ageText(s.readAt, now)}${s.state !== 'ok' && s.text ? `. ${s.text}${goesOn(s, now)}` : ''}`;
}

// ---- who asks -----------------------------------------------------------------------------------------------------------------

/** The terminal an item is about, as the project's summary has it. */
export const askerOf = (view: Pick<ProjectView, 'terminals'> | null, i: PlanAttentionItem) =>
  (i.owner ? view?.terminals.find((t) => t.processId === i.owner!.processId && t.hostKey === i.hostKey) : undefined);
/** The question that a terminal's own screen asks. A notice or a card of the same terminal is another one. */
export const asksOnScreen = (i: PlanAttentionItem) => i.noticeId === null && i.surfaceId === null && i.itemId === null;
export const promptOf = (view: Pick<ProjectView, 'terminals'> | null, i: PlanAttentionItem) => (asksOnScreen(i) ? (askerOf(view, i)?.prompt ?? null) : null);

// ---- the next step ------------------------------------------------------------------------------------------------------------

/** The first thing that moves this project on: what the daemon lists first for the user, else for an agent, else what is in line. */
export function nextStep(needsYou: PlanAttentionItem[], forAgents: PlanAttentionItem[], pieces: PlanPiece[], items: Array<{ item: PlannedItem }>): { lead: string; what: string; tone: PlanTone } | null {
  if (needsYou[0]) return { lead: 'You', what: needsYou[0].title, tone: 'need' };
  if (forAgents[0]) return { lead: 'An agent', what: forAgents[0].title, tone: 'trouble' };
  const next = items.find((i) => i.item.place !== null);
  if (next) return { lead: 'Next in line', what: next.item.title, tone: 'plain' };
  const open = pieces.find((p) => p.stage?.unattended);
  return open ? { lead: 'Nobody is on this', what: open.title, tone: 'plain' } : null;
}

// ---- pull requests --------------------------------------------------------------------------------------------------------------

export interface Say { text: string; tone: PlanTone }

/** Names of checks before "and 3 more". */
const NAMES = 3;
const named = (names: string[], all: number) =>
  names.length === 0 ? '' : `: ${joined(all > NAMES ? [...names.slice(0, NAMES), `${count(all - Math.min(NAMES, names.length))} more`] : names)}`;

export function checksWords(c: PullRequest['checks'], still = false): Say {
  if (c.state === 'failed') return { text: `${plural(c.failed, 'check', 'checks')} failed${named(c.failedNames, c.failed)}`, tone: 'trouble' };
  if (c.state === 'running') return { text: `${plural(c.running, 'check', 'checks')} ${!still ? 'running' : c.running === 1 ? 'stands still' : 'stand still'}${named(c.runningNames, c.running)}${c.passed > 0 ? `, ${count(c.passed)} passed` : ''}`, tone: 'plain' };
  if (c.state === 'passed') return { text: `${plural(c.passed, 'check', 'checks')} passed`, tone: 'plain' };
  if (c.state === 'cancelled') return { text: 'Checks cancelled', tone: 'quiet' };
  return { text: c.state === 'none' ? 'No checks' : `Checks ${c.state.replace(/-/g, ' ')}`, tone: 'quiet' };
}

/** Pull requests past the first 50 are read less often. Its own time where the daemon says it, else how much older it can be. */
const ownAge = (pr: PullRequest, now: number): string | null =>
  pr.readAt !== null ? `read ${ageText(pr.readAt, now)}` : pr.brief ? 'read up to 10 min before the others' : null;

const REVIEW: Record<string, Say> = {
  approved: { text: 'approved', tone: 'plain' }, 'changes-requested': { text: 'changes requested', tone: 'trouble' }, required: { text: 'needs a review', tone: 'quiet' }
};

/** Whether its checks or its place in the merge queue have stopped changing: its piece says so, for all of its pull requests that something runs for. */
export const standsStill = (number: number, pieces: PlanPiece[]): boolean =>
  pieces.some((p) => p.stage?.state === 'stalled' && p.pullRequests.some((x) => x.number === number));

/**
 * What a pull request is waiting for, its checks first. What was read of it in brief has no names of checks, so only their
 * number is said, and it can be older than the read the list is of. One that stands still (`still`) has nothing running and no end.
 */
export function pullRequestWords(pr: PullRequest, now: number, still = false): Say[] {
  const q = pr.mergeQueue;
  const age = ownAge(pr, now);
  const checks = checksWords(pr.checks, still);
  return [
    ...(pr.draft ? [{ text: 'Draft', tone: 'quiet' as PlanTone }, { ...checks, text: checks.text.charAt(0).toLowerCase() + checks.text.slice(1) }] : [checks]),
    ...(pr.mergeable === 'conflicts' ? [{ text: 'has conflicts', tone: 'trouble' as PlanTone }] : []),
    ...(pr.review ? [REVIEW[pr.review] ?? { text: pr.review.replace(/-/g, ' '), tone: 'plain' as PlanTone }] : []),
    ...(q ? [{ text: `place ${count(q.position)} in the merge queue${still ? ', which stands still' : q.estimatedMs !== null ? `, GitHub expects ${spanText(q.estimatedMs)}` : ''}`, tone: 'plain' as PlanTone }] : []),
    ...(age ? [{ text: age, tone: 'quiet' as PlanTone }] : [])
  ];
}

// ---- issues and tasks ------------------------------------------------------------------------------------------------------------

export function issueWords(i: Issue, pieces: PlanPiece[], now: number): Say {
  const by = pieces.find((p) => p.issues.some((x) => x.number === i.number));
  const due = i.dueAt !== null ? `${i.milestone ?? 'due'} ${dateText(i.dueAt, false)}` : i.milestone;
  return {
    text: [by ? `Worked on in "${by.title}"` : 'No piece of work for it yet', due, i.assignees.length > 0 ? `assigned to ${joined(i.assignees)}` : null].filter(Boolean).join(', '),
    tone: i.dueAt !== null && i.dueAt < now ? 'trouble' : 'quiet'
  };
}

const TASK_STATES: Record<string, string> = { doing: 'being done', blocked: 'blocked', todo: 'to do', backlog: 'not planned yet' };
export function taskWords(t: TrackedTask, pieces: PlanPiece[]): Say {
  const by = pieces.find((p) => p.tasks.some((x) => x.id === t.id));
  return {
    text: capitalized([TASK_STATES[t.status] ?? t.status.replace(/[-_]/g, ' '), t.priority ? `${t.priority} priority` : null, by ? `worked on in "${by.title}"` : null].filter(Boolean).join(', ')),
    tone: t.status === 'blocked' ? 'trouble' : 'quiet'
  };
}

// ---- what runs ---------------------------------------------------------------------------------------------------------------------

export interface ProjectRun { run: MachineRun; machine: string }

/** The runs that name this project, or that one of its terminals started. */
export function runsOf(machines: PlanMachine[], name: string, terminals: ReadonlySet<string>): ProjectRun[] {
  const rank = (r: MachineRun) => (r.state === 'running' ? 0 : 1);
  return machines
    .flatMap((m) => m.runs.map((run) => ({ run, machine: m.name })))
    .filter(({ run }) => (run.terminal?.processId != null && terminals.has(run.terminal.processId)) || run.project?.toLowerCase() === name.toLowerCase())
    .sort((a, b) => rank(a.run) - rank(b.run) || (a.run.place ?? 0) - (b.run.place ?? 0));
}

export function runWords({ run: r, machine }: ProjectRun, now: number): string {
  const out = [`on ${machine}`];
  if (r.state === 'running') {
    if (r.startedAt !== null) out.push(`running for ${spanText(now - r.startedAt)}`);
    out.push(r.expectedEndAt !== null && r.expectedEndAt > now ? `likely done ${whenText(r.expectedEndAt, now)}` : 'end not known');
  } else {
    out.push(r.place !== null ? `place ${count(r.place)} in line` : 'in line');
    if (r.waitingOn) out.push(`waiting: ${r.waitingOn}`);
    out.push(r.expectedStartAt === null ? 'start not known' : r.expectedStartAt > now ? `likely starts ${whenText(r.expectedStartAt, now)}` : 'may start any time');
  }
  return capitalized(out.join(', '));
}

// ---- the backlog of the project ---------------------------------------------------------------------------------------------------------

export interface ProjectItem extends FromHost { item: PlannedItem; words: WhenWords }

/** BeagleTerm's own line of work, of this project, on every host that has some. */
export function backlogOf(lines: PlanLine[], key: string, now: number): ProjectItem[] {
  return lines.flatMap((l) => l.plan.items.filter((i) => windowKeyOf(i.project, l.hostKey) === key)
    .map((item) => ({ hostKey: l.hostKey, hostLabel: l.hostLabel, item, words: plannedWords(item, now) })));
}

export const placeWords = (i: ProjectItem, manyHosts: boolean): string =>
  capitalized([i.item.place === null ? i.item.state.replace(/-/g, ' ') : `place ${count(i.item.place)} in line`, i.item.agent || null, manyHosts ? `on ${hostInText(i.hostLabel)}` : null]
    .filter(Boolean).join(', '));

// ---- builds and tests ----------------------------------------------------------------------------------------------------------------------

export interface CheckWords { name: string; bars: Array<{ state: string; height: number }>; label: string; text: string; last: Say | null; direction: string | null }

const DIRECTIONS: Partial<Record<ProjectCheckTrend['direction'], string>> = { improving: 'getting better', worsening: 'getting worse' };

export function trendWords(t: ProjectCheckTrend): CheckWords {
  const longest = Math.max(1, ...t.durationsMs.map((d) => d ?? 0));
  const last = t.outcomes.at(-1);
  return {
    name: capitalized(t.tool ? `${t.kind}, ${t.tool}` : t.kind),
    bars: t.outcomes.map((state, i) => ({ state, height: Math.max(20, ((t.durationsMs[i] ?? 0) / longest) * 100) })),
    label: `Last ${plural(t.outcomes.length, 'run', 'runs')}, ${count(t.outcomes.filter((o) => o === 'failed').length)} found problems`,
    text: `${count(t.passedRuns)} of ${plural(t.runs, 'run', 'runs')} passed${t.medianDurationMs !== null ? `, half of them within ${shortSpan(t.medianDurationMs)}` : ''}`,
    last: last === 'failed' ? { text: 'The last run found problems', tone: 'trouble' } : last === 'passed' ? { text: 'The last run passed', tone: 'plain' } : last === 'running' ? { text: 'Running now', tone: 'plain' } : null,
    direction: DIRECTIONS[t.direction] ?? null
  };
}

type HostTrend = ProjectView['checks']['trends'][number];

/** A project's checks, each host's apart: two hosts can both run the same one. */
export function checksHere(trends: HostTrend[], manyHosts: boolean): Array<CheckWords & { id: string }> {
  return trends.map((t) => {
    const w = trendWords(t);
    return { ...w, id: `${t.hostKey} ${t.kind} ${t.tool ?? ''}`, text: manyHosts ? `${w.text}, ${onHost([hostLabelOf(t.hostKey, t.hostLabel)])}` : w.text };
  });
}

/** A build can take seconds, which `spanText` does not say. */
const shortSpan = (ms: number) => (ms < 90_000 ? `${count(Math.max(1, Math.round(ms / 1000)))} s` : spanText(ms));

// ---- agents and terminals ---------------------------------------------------------------------------------------------------------------------

export interface HereTerminal { processId: string; name: string; what: string; state: Say }

const STATES: Record<string, Say> = {
  'needs-input': { text: 'Needs you', tone: 'need' }, working: { text: 'Working', tone: 'plain' }, idle: { text: 'Idle', tone: 'quiet' }, ready: { text: 'Idle', tone: 'quiet' }, stalled: { text: 'Gone quiet', tone: 'quiet' }
};

/** Every terminal of the project, those that wait for the user first; the pieces' own where this window has no more of it. */
export function terminalsHere(view: Pick<ProjectView, 'terminals'> | null, pieces: PlanPiece[], now: number, manyHosts: boolean): HereTerminal[] {
  const pieceOf = (id: string) => pieces.find((p) => p.terminals.some((t) => t.processId === id));
  const rank = (s: string) => (s === 'needs-input' ? 0 : s === 'working' ? 1 : 2);
  const all = view && view.terminals.length > 0
    ? view.terminals.map((t) => ({ ...t, since: t.stateSinceMs }))
    : pieces.flatMap((p) => p.terminals.map((t) => ({ ...t, branch: p.branch, since: null as number | null })));
  return all.map((t) => {
    const s = STATES[t.state] ?? { text: 'State not known', tone: 'quiet' as PlanTone };
    return {
      rank: rank(t.state) + (t.agent ? 0 : 3), processId: t.processId, name: t.name,
      what: [pieceOf(t.processId)?.title ?? t.branch, t.agent && t.agent !== t.name ? t.agent : t.agent ? null : 'terminal', manyHosts ? onHost([hostLabelOf(t.hostKey, t.hostLabel)]) : null].filter(Boolean).join(', '),
      state: { text: t.since !== null && now - t.since >= 60_000 ? `${s.text}, ${spanText(now - t.since)}` : s.text, tone: s.tone }
    };
  }).sort((a, b) => a.rank - b.rank).map(({ rank: _rank, ...t }) => t);
}

/** How long an agent has worked and waited, and when it asked last. */
export function agentTimes(t: Pick<ProjectTerminal, 'workingMs' | 'needsInputMs' | 'idleMs' | 'lastNeedsInputAtMs'>, now: number): string {
  if (t.workingMs + t.needsInputMs + t.idleMs <= 0) return 'Its times are not measured yet';
  const span = (ms: number) => (ms < 60_000 ? 'less than a minute' : spanText(ms));
  return [
    t.workingMs > 0 ? `Worked ${span(t.workingMs)}` : 'Has not worked yet',
    t.needsInputMs > 0 ? `waited for you ${span(t.needsInputMs)}` : 'has not waited for you',
    ...(t.lastNeedsInputAtMs !== null ? [`last asked ${ageText(t.lastNeedsInputAtMs, now)}`] : [])
  ].join(', ');
}

/** The agents by what they do. Those that wait for the user are under "Needs you"; null when there are no others. */
export function agentCounts(c: ProjectCounts): string | null {
  const parts = [
    ...(c.agentsWorking > 0 ? [`${count(c.agentsWorking)} working`] : []),
    ...(c.agentsIdle > 0 ? [`${count(c.agentsIdle)} idle`] : []),
    ...(c.agentsUnknown > 0 ? [`${count(c.agentsUnknown)} in a state that is not known`] : [])
  ];
  return parts.length > 0 ? `Agents: ${parts.join(', ')}` : null;
}

export interface CountLine extends Say { id: 'notices' | 'checks' | 'operations' | 'failed' | 'findings' }

/** What else goes on in the project, as the daemon counts it. What is 0 is left out. */
export function countLines(c: ProjectCounts): CountLine[] {
  const line = (id: CountLine['id'], n: number, one: string, many: string, tone: PlanTone = 'plain'): CountLine[] => (n > 0 ? [{ id, text: plural(n, one, many), tone }] : []);
  return [
    ...line('notices', c.unreadNotices, 'unread notice', 'unread notices', 'need'),
    ...line('checks', c.checksRunning, 'check running', 'checks running'),
    ...line('operations', c.operationsRunning, 'operation running', 'operations running'),
    ...line('failed', c.operationsFailed, 'operation failed', 'operations failed', 'trouble'),
    ...line('findings', c.operationsWithFindings, 'operation with findings', 'operations with findings')
  ];
}

/** Checks whose last run failed. */
export const failingChecks = (view: Pick<ProjectView, 'checks'>): number => view.checks.trends.filter((t) => t.outcomes.at(-1) === 'failed').length;

// ---- finished lately ---------------------------------------------------------------------------------------------------------------------------------

export const mergedWords = (m: MergedPullRequest, now: number): string =>
  [`#${m.number}`, `merged ${ageText(m.mergedAt, now)}`, m.firstCommitAt !== null ? `took ${spanText(m.mergedAt - m.firstCommitAt)}` : null].filter(Boolean).join(', ');

/** What a pull request usually takes here, and how many say so. */
export const usualWords = (u: WorkResult['usual']): string | null =>
  u && `Half of the last ${count(u.samples)} took up to ${spanText(u.halfMs)}, 8 in 10 up to ${spanText(u.mostMs)}, from first commit to merge.`;

// ---- what belongs to a piece, and how that is known -----------------------------------------------------------------------------------------------------

const PROOF: Record<string, string> = {
  itself: 'the piece is about this', branch: 'it is on this branch', terminal: 'the backlog started this terminal for it',
  'pull-request': 'its pull request closes it', backlog: 'its backlog item came from it', seen: 'seen at work on this branch', user: 'you put it here'
};
export const proofWords = (by: LinkProof): string => PROOF[by] ?? 'how this is known is not said';

/** What a piece of work can have and this one has not, with the reason where a source is not there. */
export function missingLinks(p: PlanPiece, project: Pick<PlanProject, 'github' | 'tasks'>): Array<{ name: string; text: string }> {
  const github = project.github.state === 'ok' || project.github.readAt !== null ? null : (project.github.text ?? 'GitHub is not read yet');
  const tracker = project.tasks.state === 'ok' || project.tasks.readAt !== null ? null : (project.tasks.text ?? 'No task tracker is read yet');
  return [
    ...(p.terminals.length === 0 ? [{ name: 'Agent', text: 'Nobody is on it' }] : []),
    ...(p.branch === null ? [{ name: 'Branch', text: 'None yet' }] : []),
    ...(p.pullRequests.length === 0 ? [{ name: 'Pull request', text: github ?? 'None yet' }] : []),
    ...(p.issues.length === 0 && !p.issuesMore && !github ? [{ name: 'Issue', text: 'None that is known' }] : []),
    ...(p.tasks.length === 0 ? [{ name: 'Task', text: tracker ?? 'None that is known' }] : []),
    ...(p.backlog.length === 0 ? [{ name: 'Backlog', text: 'Not from the backlog' }] : [])
  ];
}
