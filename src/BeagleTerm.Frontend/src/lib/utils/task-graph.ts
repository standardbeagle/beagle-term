/**
 * The task picture's page side, pure: several hosts' graphs made into the window's one, the groups, and the words. What a task is doing, what it
 * waits for and which chain holds up the most are the daemon's (`backlog.graph`); tasks of two hosts never wait for each other.
 */
import { clock, compareNames, count, day } from './formats.svelte';
import { capitalized, plural } from './plan-words';
import { from, rangeText, whenText, type FromHost } from './project-plan';
import { windowKeyOf } from './rail-projects';
import { agentName } from './work-list';
import type { GraphTask, GraphWait, TaskGraphResult } from '$lib/types/task-graph';
import type { PlanHost } from '$lib/types/project-plan';

/** `key` is `<host> <id>`, as in the backlog's rows; `projectKey` the window's key of its project. */
export interface TaskNode extends GraphTask, FromHost { key: string; projectKey: string }
/** `from` and `to` are keys. */
export type TaskLink = GraphWait;
export interface TaskChain { holds: number; keys: string[] }
export interface TaskPicture { tasks: TaskNode[]; links: TaskLink[]; /** Null: nothing holds up more than one. */ chain: TaskChain | null }

/** `project`: the window's key of the only one wanted. What its tasks wait for in another project comes with them. */
export function pictureOf(hosts: PlanHost<TaskGraphResult>[], project: string | null = null): TaskPicture {
  const out: TaskPicture = { tasks: [], links: [], chain: null };
  for (const h of hosts) {
    if (!h.result) continue;
    const keyOf = (id: string) => `${h.hostKey} ${id}`;
    const nodes = h.result.tasks.map((t): TaskNode => ({ ...t, ...from(h), key: keyOf(t.id), projectKey: windowKeyOf(t.project, h.hostKey) }));
    const own = new Set(nodes.filter((t) => project === null || t.projectKey === project).map((t) => t.id));
    const shown = new Set([...own, ...h.result.waits.filter((w) => w.open && own.has(w.to)).map((w) => w.from)]);
    out.tasks.push(...nodes.filter((t) => shown.has(t.id)));
    out.links.push(...h.result.waits.filter((w) => shown.has(w.from) && shown.has(w.to)).map((w) => ({ ...w, from: keyOf(w.from), to: keyOf(w.to) })));
    for (const c of h.result.chains) {
      const isIts = project === null ? c.project === null : c.project !== null && windowKeyOf(c.project, h.hostKey) === project;
      if (isIts && c.holds > (out.chain?.holds ?? 0)) out.chain = { holds: c.holds, keys: c.ids.map(keyOf) };
    }
  }
  return out;
}

// ---- groups ----------------------------------------------------------------------------------------------------------------

export type GroupBy = 'none' | 'project' | 'kind' | 'machine' | 'state' | 'agent';
export const GROUP_NAMES: Record<GroupBy, string> = { none: 'No groups', project: 'Project', kind: 'Type', machine: 'Machine', state: 'State', agent: 'Agent' };

export const STATE_NAMES: Record<string, string> = {
  'needs-you': 'Needs you', running: 'Running', ready: 'Ready to start', landing: 'Being merged', waits: 'Waits', finished: 'Finished'
};
const STATE_ORDER = Object.keys(STATE_NAMES);
export const stateName = (t: Pick<GraphTask, 'state'>) => STATE_NAMES[t.state] ?? capitalized(t.state);

const KIND_NAMES: Record<string, string> = { fix: 'Fixes', feature: 'Features', refactoring: 'Refactoring', docs: 'Docs', test: 'Tests', other: 'Other' };
export const kindName = (kind: string) => KIND_NAMES[kind] ?? capitalized(kind);

/** Where it runs now, or is to run. */
export const machineOf = (t: TaskNode): string => t.run?.machine ?? t.host ?? 'No computer chosen';
/** "Claude, opus": agents of one kind on two models do not do the same work. */
export const agentOf = (t: TaskNode): string => [agentName(t.agent), t.model].filter(Boolean).join(', ');

const GROUP_OF: Record<GroupBy, (t: TaskNode) => string> = {
  none: () => '', project: (t) => t.projectName || t.project, kind: (t) => kindName(t.kind), machine: machineOf, state: stateName, agent: agentOf
};

export interface TaskGroup { key: string; name: string; open: TaskNode[]; finished: TaskNode[] }

/** Two projects can have one name. */
const keyIn = (by: GroupBy, t: TaskNode) => (by === 'project' ? t.projectKey : GROUP_OF[by](t));

/** Finished ones apart, the latest first; the groups with the most open work first, states in the order of a task's way. */
export function groupTasks(tasks: TaskNode[], by: GroupBy, isOpen: (t: TaskNode) => boolean = (t) => t.state !== 'finished'): TaskGroup[] {
  const groups = new Map<string, TaskGroup>();
  for (const t of tasks) {
    const key = keyIn(by, t);
    const g = groups.get(key) ?? { key, name: GROUP_OF[by](t), open: [], finished: [] };
    groups.set(key, g);
    (isOpen(t) ? g.open : g.finished).push(t);
  }
  for (const g of groups.values()) g.finished.sort((a, b) => (b.endedAt ?? 0) - (a.endedAt ?? 0));
  const rank = (g: TaskGroup) => (by === 'state' ? STATE_ORDER.findIndex((s) => STATE_NAMES[s] === g.name) : 0);
  return [...groups.values()].sort((a, b) => rank(a) - rank(b) || b.open.length - a.open.length || b.finished.length - a.finished.length || compareNames(a.name, b.name));
}

/** "2 need you, 3 running, 8 wait". */
export function countsOf(tasks: TaskNode[]): string {
  const WORDS: Array<[string, string, string]> = [
    ['needs-you', 'needs you', 'need you'], ['running', 'running', 'running'], ['ready', 'ready', 'ready'], ['landing', 'being merged', 'being merged'], ['waits', 'waits', 'wait']
  ];
  return WORDS.flatMap(([state, one, many]) => {
    const n = tasks.filter((t) => t.state === state).length;
    return n > 0 ? [`${count(n)} ${n === 1 ? one : many}`] : [];
  }).join(', ');
}

export const isHit = (t: TaskNode, search: string): boolean => {
  const text = `${t.title} ${t.projectName} ${kindName(t.kind)} ${stateName(t)} ${machineOf(t)}`.toLowerCase();
  return search.toLowerCase().split(/\s+/).every((w) => text.includes(w));
};

// ---- words -----------------------------------------------------------------------------------------------------------------

/** What it still waits for. */
export const blockersOf = (key: string, links: TaskLink[]) => links.filter((l) => l.to === key && l.open);

/** Why it waits: the daemon's reason, which names one task at most, then the other tasks it waits for. */
export function whyLine(t: TaskNode, picture: TaskPicture): string {
  const titleOf = new Map(picture.tasks.map((x) => [x.key, x.title]));
  const others = blockersOf(t.key, picture.links).map((l) => ({ ...l, title: titleOf.get(l.from) ?? 'another task' })).filter((l) => !t.reason?.includes(l.title))
    .map((l) => `${l.kind === 'files' ? 'changes the same files as' : 'needs the result of'} “${l.title}”`).join(', and ');
  if (!t.reason) return others && `It ${others}`;
  return others ? `${t.reason.replace(/\.$/, '')}. It also ${others}` : t.reason;
}

/** Where it stands, in one line under its title. */
export function taskLine(t: TaskNode, now: number): string {
  switch (t.state) {
    case 'running':
      if (t.run?.state === 'waiting') return `${capitalized(t.run.label)} waits on ${t.run.machine}${t.run.waitingOn ? ` for ${t.run.waitingOn}` : ''}${t.run.startsAt ? `, likely from ${whenText(t.run.startsAt, now)}` : ''}`;
      if (t.run) return `${capitalized(t.run.label)} runs on ${t.run.machine}${t.run.endsAt && t.run.endsAt > now ? `, likely until ${rangeText(t.run.endsAt, t.run.endsAt, now)}` : ''}`;
      return `${t.host ? `At work on ${t.host}` : 'At work'}${t.startedAt ? `, since ${clock(t.startedAt, now)}` : ''}`;
    case 'finished': return `${t.solved === false ? 'Ended without being solved' : 'Finished'}${t.endedAt ? ` ${clock(t.endedAt, now)}` : ''}`;
    case 'landing': return t.reason ?? 'Waits to reach main';
    default: return t.reason ?? (t.state === 'ready' ? 'Starts when a place is free' : t.state === 'needs-you' ? 'Waits for your answer' : '');
  }
}

/** What a screen reader gets of a task in the picture after its state and title, where the lines say nothing to it. */
export function spokenTask(t: TaskNode, picture: TaskPicture, now: number): string {
  return [t.projectName, blockersOf(t.key, picture.links).length > 0 ? whyLine(t, picture) : taskLine(t, now),
    t.holds > 0 && t.state !== 'finished' ? `${capitalized(plural(t.holds, 'task waits', 'tasks wait'))} for it` : null].filter(Boolean).map((s) => s!.replace(/\.$/, '')).join('. ');
}

export const finishedToday = (tasks: TaskNode[], now: number): TaskNode[] =>
  tasks.filter((t) => t.state === 'finished' && t.endedAt !== null && day(t.endedAt) === day(now)).sort((a, b) => b.endedAt! - a.endedAt!);
