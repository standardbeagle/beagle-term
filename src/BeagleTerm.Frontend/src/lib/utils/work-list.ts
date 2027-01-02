/**
 * The backlog as the planning pages list it, pure: what runs, what is ready to run, what is entered and why it is not ready,
 * and what has ended. The items are the hosts' own (`backlog.list`), their places and times the plan's (`backlog.plan`), and
 * every reason is the daemon's. Nothing here decides an order or a state.
 */
import { hostInText } from './host-name';
import { dayTime } from './formats.svelte';
import {
  backlogAsk, backlogDetail, canRetry, closeText, compareBacklog, hasTerminal, moveTarget, parseBacklogItem, idleText, type BacklogHostState, type BacklogItem,
  type BacklogStart, type ReorderTarget
} from './backlog';
import type { ItemPlan, PlanUsage } from './backlog-planning';
import { itemWhen, moveByKey, moveChoices } from './plan-days';
import { plannedLane, type Lane, type PlanAxis } from './plan-time';
import { capitalized, coresText, plural } from './plan-words';
import { likelyText, plannedWords, spanText, type PlanLine, type WhenWords } from './project-plan';
import { windowKeyOf } from './rail-projects';
import type { BacklogMove, PlannedItem } from '$lib/types/project-plan';

export interface WorkRow {
  /** `<host> <id>`. */
  key: string;
  hostKey: string;
  hostLabel: string;
  item: BacklogItem;
  /** Its place and times. Null: the plan has none for it (it is entered or ended, or the plan is not read). */
  planned: PlannedItem | null;
}

/** `queued`: on a host that starts its items without a plan. */
export type WorkPart = 'running' | 'ready' | 'queued' | 'entered' | 'finished' | 'failed';
export type WorkParts = Record<WorkPart, WorkRow[]>;

export interface WorkHost extends BacklogHostState { hostKey: string; items: Record<string, BacklogItem> }

export const partOf = (i: Pick<BacklogItem, 'state'>): WorkPart => (i.state === 'starting' ? 'running' : i.state);

/** An item of a host whose backlog is not listed (yet): what its plan says of it. */
function fromPlan(p: PlannedItem): BacklogItem | null {
  return parseBacklogItem({ ...p, startedAt: p.startedAt === null ? null : new Date(p.startedAt).toISOString() });
}

/**
 * Every host's items in their parts, in the order they are listed: `hosts` first to last, each in the order of its plan (the
 * previewed one while a move is looked at). `project`: the window's key of the only one wanted.
 */
export function workParts(hosts: WorkHost[], lines: PlanLine[], labelOf: (hostKey: string) => string, project: string | null = null): WorkParts {
  const parts: WorkParts = { running: [], ready: [], queued: [], entered: [], finished: [], failed: [] };
  const keys = [...hosts.map((h) => h.hostKey), ...lines.map((l) => l.hostKey).filter((k) => !hosts.some((h) => h.hostKey === k))];
  for (const hostKey of keys) {
    const listed = hosts.find((h) => h.hostKey === hostKey);
    const planned = new Map((lines.find((l) => l.hostKey === hostKey)?.plan.items ?? []).map((i) => [i.id, i]));
    const items = listed ? Object.values(listed.items) : [...planned.values()].map(fromPlan).filter((i) => i !== null);
    const rows = items.filter((i) => project === null || windowKeyOf(i.project, hostKey) === project)
      .map((item): WorkRow => ({ key: `${hostKey} ${item.id}`, hostKey, hostLabel: labelOf(hostKey), item, planned: planned.get(item.id) ?? null }));
    const place = (r: WorkRow) => r.planned?.place ?? Number.MAX_SAFE_INTEGER;
    const late = (r: WorkRow) => Date.parse(r.item.endedAt ?? '') || 0;
    rows.sort((a, b) => place(a) - place(b) || compareBacklog(a.item, b.item));
    for (const r of rows) parts[partOf(r.item)].push(r);
    for (const ended of [parts.finished, parts.failed]) ended.sort((a, b) => late(b) - late(a));
  }
  return parts;
}

export const allRows = (p: WorkParts): WorkRow[] => [...p.running, ...p.ready, ...p.queued, ...p.entered, ...p.failed, ...p.finished];

// ---- words ------------------------------------------------------------------------------------------------------------------

const AGENT_NAMES: Record<string, string> = { claude: 'Claude', agy: 'Antigravity' };
export const agentName = (agent: string | null): string => (agent === null ? 'Agent unassigned' : AGENT_NAMES[agent] ?? capitalized(agent));
/** "Antigravity, gemini-helium-high", "Claude, opus, high effort". */
export const runsWith = (s: BacklogStart): string => [agentName(s.agent), s.model, s.effort ? `${s.effort} effort` : null].filter(Boolean).join(', ');
const onHost = (label: string) => `on ${hostInText(label)}`;

/** "4 cores, 8 GB". Null: the plan names nothing. */
export function needsWords(n: ItemPlan['needs']): string | null {
  const gb = n?.memMb ? Math.max(1, Math.round(n.memMb / 1024)) : null;
  return [n?.cores ? coresText(n.cores) : null, gb ? `${gb} GB` : null, n?.kind ?? null].filter(Boolean).join(', ') || null;
}

/** When its plan was last held against the code. A project without git has no main to fit. */
export function checkedWords(p: ItemPlan, now: number): string | null {
  if (p.checkedAt === null) return null;
  return `${p.commit ? 'Plan fits main as of' : 'Plan last checked:'} ${dayTime(p.checkedAt, now)}`;
}

export interface RowNote { text: string; tone: 'need' | 'trouble' | 'quiet' }
const quiet = (text: string): RowNote => ({ text, tone: 'quiet' });

/** The second line of a row. `plans`: what its host does about plans as a whole, for an item that has none. */
export function rowNote({ item, hostLabel }: WorkRow, now: number, manyHosts: boolean, plans?: BacklogHostState['plans']): RowNote {
  const agent = `${runsWith(item)}${item.unassignedHost ? '' : manyHosts ? ` ${onHost(hostLabel)}` : ''}`;
  const p = item.planning;
  switch (partOf(item)) {
    case 'running': {
      if (item.state === 'starting') return quiet(`${agent}, starting`);
      if (item.notBegun) return { text: `Not begun: ${item.notBegun}`, tone: 'need' };
      const ask = backlogAsk(item);
      if (ask) return { text: `Asks you: ${ask}`, tone: 'need' };
      if (item.unclosed) return { text: capitalized(item.unclosed), tone: 'need' };
      const idle = idleText(item, now);
      const words = idle ? `${agent}, ${idle}` : agent;
      return quiet(item.unsolved ? `${words}. Not solved, as was said` : words);
    }
    case 'ready': {
      const plan = p?.plan;
      const fits = plan ? checkedWords(plan, now) : null;
      const started = p?.startAsked ? 'You started it; it runs as soon as there is a place' : null;
      return quiet([[agent, needsWords(plan?.needs ?? null)].filter(Boolean).join(', '), started ?? fits].filter(Boolean).join('. '));
    }
    case 'queued': return quiet([agent, backlogDetail(item)].filter(Boolean).map((s) => capitalized(s!)).join('. '));
    case 'entered': {
      const note = enteredNote(item, now, plans);
      const behind = p?.waitsBehind;
      // Nothing that is said in place of the daemon's reason may hide it.
      return behind && !note.text.includes(behind) ? { ...note, text: `${note.text}${/[.?!]$/.test(note.text) ? '' : '.'} ${behind}` } : note;
    }
    case 'failed': return { text: item.reason ?? 'No reason given', tone: 'trouble' };
    case 'finished': return item.unclosed ? { text: capitalized(item.unclosed), tone: 'need' } : quiet(item.unsolved ? `${agent}. Ended, not solved` : p?.landing === 'waiting' && !p.changesNoFile ? `${agent}. Its work is not on main yet, so others wait for the same files` : item.close ? `${agent}, ${closeText(item.close, now)}` : agent);
  }
}

function enteredNote({ planning: p, waitingText }: BacklogItem, now: number, plans?: BacklogHostState['plans']): RowNote {
  if (p?.now) return quiet(`An agent is writing its plan${p.since !== null && now - p.since >= 60_000 ? `, ${spanText(now - p.since)} so far` : ''}`);
  const why = p?.why;
  if (p?.asks && why) {
    const [first, ...others] = p?.plan?.questions ?? [];
    return { text: first ? `Question for you: ${first}${others.length > 0 ? ` And ${plural(others.length, 'more', 'more')}.` : ''}` : why.text, tone: 'need' };
  }
  if (why?.code === 'question' && p?.problem) return { text: `You answered. The last try at a new plan gave none: ${p.problem}`, tone: 'trouble' };
  if (why?.code !== 'no-plan') return quiet(why?.text ?? waitingText ?? 'Being checked');
  if (p?.asked) return quiet('No plan yet, next to be planned');
  if (p?.problem) return { text: `No plan yet. The last try gave none: ${p.problem}`, tone: 'trouble' };
  if (plans && !plans.writer) return quiet('No plan yet. No agent on its computer can write one');
  if (plans?.accountShort) return quiet('No plan yet. Planning rests, because an AI account would run out before it refills');
  if (plans && !plans.onItsOwn) return quiet('No plan yet. Plans are written here only when you ask');
  return quiet('No plan yet. An agent writes it when there is room');
}

/** When it is likely to end, or to start; in a preview, what the move does to it. */
export function rowWhen({ item, planned }: WorkRow, now: number): WhenWords | null {
  const part = partOf(item);
  if (part !== 'running' && part !== 'ready' && part !== 'queued') return null;
  if (planned && (planned.effect || planned.unknown === 'paused')) return itemWhen(planned, now);
  if (part === 'running') {
    const ends = planned && likelyText(planned.ends, now);
    return ends ? { main: ends, basis: 'expected end', tone: 'plain' } : planned ? plannedWords(planned, now) : { main: 'End not known', basis: null, tone: 'quiet' };
  }
  const starts = planned && likelyText(planned.starts, now);
  return starts ? { main: starts === 'by now' ? 'Any time now' : capitalized(starts), basis: 'expected start', tone: 'plain' } : { main: 'When a place frees', basis: 'no basis for a time yet', tone: 'quiet' };
}

export function rowLane({ planned }: WorkRow, axis: PlanAxis): Lane {
  return planned && planned.unknown !== 'paused' ? plannedLane(planned, axis) : { bars: [], note: null };
}

/** "2 tries, 4 min, 120,000 tokens, about $0.40 at list prices". */
export function usageWords(u: PlanUsage, number: (n: number) => string, money: (n: number) => string): string {
  const tokens = u.inputTokens + u.cachedTokens + u.outputTokens;
  return [
    plural(u.tries, 'try', 'tries'), u.seconds >= 60 ? spanText(u.seconds * 1000) : null, tokens > 0 ? `${number(tokens)} tokens` : null,
    u.listCostUsd !== null && u.listCostUsd > 0 ? `about ${money(u.listCostUsd)} at list prices` : null
  ].filter(Boolean).join(', ');
}

/** "2 of 3 agents running", and what keeps others from starting. */
export function hostWords(h: WorkHost): string {
  const running = h.maxRunning > 0 && !h.limitOpen ? `${h.running} of ${plural(h.maxRunning, 'agent', 'agents')} running` : `${plural(h.running, 'agent', 'agents')} running`;
  return [
    running, h.threads ? `${h.threads} of them in chat threads` : null, h.finishedWaiting ? `${h.finishedWaiting} done and waiting for you` : null,
    h.paused.global ? 'paused, so nothing new starts' : null, h.capacity?.text ?? null
  ].filter(Boolean).join(', ');
}

/** How many of a part: "4 ready to run, 6 entered". */
export function countWords(p: WorkParts): string {
  return [
    p.running.length > 0 ? `${p.running.length} running` : null, p.ready.length > 0 ? `${p.ready.length} ready to run` : null,
    p.queued.length > 0 ? `${p.queued.length} in line` : null, p.entered.length > 0 ? `${p.entered.length} entered` : null
  ].filter(Boolean).join(', ');
}

// ---- what can be done with one ----------------------------------------------------------------------------------------------------

export type WorkAct = 'terminal' | 'start' | 'answer' | 'see-plan' | 'plan' | 'go-on' | 'reopen' | 'retry';
export const ACT_LABEL: Record<WorkAct, string> = {
  terminal: 'Terminal', start: 'Start now', answer: 'Answer', 'see-plan': 'See the plan', plan: 'Plan now', 'go-on': 'Let it go on', reopen: 'Reopen', retry: 'Try again'
};

/** What the row itself offers; the rest is in its detail. `mayStart`: this device may start agents. `mayManage`: it is the window. */
export function rowActs({ item }: WorkRow, may: { start: boolean; manage: boolean }, plans?: BacklogHostState['plans']): WorkAct[] {
  const p = item.planning;
  const terminal: WorkAct[] = hasTerminal(item) ? ['terminal'] : [];
  switch (partOf(item)) {
    case 'running': return terminal;
    case 'finished': case 'failed': return [...(may.start && item.canReopen ? ['reopen' as const] : []), ...(may.manage && canRetry(item) ? ['retry' as const] : []), ...terminal];
    case 'ready': return may.start && p && !p.startAsked ? ['start'] : [];
    case 'queued': return [];
    case 'entered': {
      if (!p) return may.start && item.waitingFor === 'held' ? ['go-on'] : [];
      if (p.now) return [];
      const see: WorkAct[] = p.plan ? ['see-plan'] : [];
      // A question is answered like any other, also by a device that starts nothing.
      if (p.asks) return ['answer'];
      if (!may.start) return see;
      const plan: WorkAct[] = p.asked || plans?.writer === false ? [] : ['plan'];
      switch (p.why?.code) {
        case 'question': return p.problem && plan.length > 0 ? plan : see;
        case 'held': return ['go-on'];
        case 'no-plan': case 'keeps-changing': return plan;
        case 'code-changed': case 'planned-again': return [];
        default: return see;
      }
    }
  }
}

/** One place earlier or later in its host's line. Null: it is at that end, or has no place. */
export function stepMove(line: PlannedItem[], { item, planned }: WorkRow, direction: 'up' | 'down'): BacklogMove | null {
  if (planned === null || planned.place === null || (item.state !== 'ready' && item.state !== 'queued')) return null;
  return moveByKey(moveChoices(line, planned), direction === 'up' ? 'ArrowUp' : 'ArrowDown');
}

/**
 * One place earlier or later among its project's items of the same state and priority, for one without a time (entered, paused,
 * or on a host that starts work without plans). It never changes the priority: that has its own control. Null: it is at that
 * end, or a move of it has an effect to show first and its host's line is not here.
 */
export function placeBeside(onHost: BacklogItem[], { item, planned }: Pick<WorkRow, 'item' | 'planned'>, direction: 'up' | 'down'): ReorderTarget | null {
  if (planned?.place != null || (item.state !== 'entered' && !planned && item.planning)) return null;
  return moveTarget(onHost.filter((i) => i.project === item.project && i.priority === item.priority), item.id, direction);
}

/**
 * Where a row dropped among the others of its list goes. `list`: the whole list, `order`: the keys of the rows on screen as they
 * are after the drop. Between two priorities it keeps its own when it has one of them, else it takes that of the row it was
 * carried past last. Null: nothing changed on its host, or it is ready and its host's line, which says what a move does, is not here.
 */
export function dropTarget(list: WorkRow[], key: string, order: readonly string[]): ReorderTarget | null {
  const row = list.find((r) => r.key === key);
  if (!row || row.item.state === 'ready' && !row.planned) return null;
  const mine = list.filter((r) => r.hostKey === row.hostKey);
  const at = (k: string) => { const i = order.indexOf(k); return i < 0 ? Number.MAX_SAFE_INTEGER : i; };
  const now = [...mine].sort((a, b) => at(a.key) - at(b.key));
  const [from, to] = [mine.indexOf(row), now.indexOf(row)];
  if (from === to) return null;
  const [before, after] = [now[to - 1]?.item, now[to + 1]?.item];
  const own = row.item.priority;
  const takes = own === before?.priority || own === after?.priority ? own : (to > from ? before : after)!.priority;
  if (after?.priority === takes) return { beforeId: after.id };
  return takes === own ? { position: 'bottom' } : { position: 'bottom', priority: takes };
}
