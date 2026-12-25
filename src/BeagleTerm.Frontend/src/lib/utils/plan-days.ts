/**
 * The page "Next days", pure: the backlog's line in its parts, where an item can be moved to, what a previewed move does in
 * words, and what a machine, a run and an account come to. Places and times are the daemon's; a move is only ever described
 * from its answer.
 */
import { count } from './formats.svelte';
import { machineRoom } from './plan-overview';
import { capitalized, coresText, joined, plural } from './plan-words';
import {
  ageText, effectWords, emptyRefillsAt, likelyText, OLD_AFTER_MS, plannedWords, rangeText, refillOf, spanText, whenText, type PlanAccount, type PlanLine, type PlanMachine, type WhenWords
} from './project-plan';
import type { BacklogMove, BacklogPlan, MachineRun, PlannedItem } from '$lib/types/project-plan';

export const SPANS = [{ id: 8, name: '8 hours' }, { id: 24, name: '24 hours' }, { id: 72, name: '3 days' }] as const;
export type SpanHours = (typeof SPANS)[number]['id'];

// ---- the line ---------------------------------------------------------------------------------------------------------------

export interface LineParts { running: PlannedItem[]; queued: PlannedItem[]; paused: PlannedItem[] }

/** An item without a place runs or is paused; the others are in line, first to last. */
export function lineParts(items: PlannedItem[]): LineParts {
  return {
    running: items.filter((i) => i.place === null && i.unknown !== 'paused'),
    queued: items.filter((i) => i.place !== null).sort((a, b) => a.place! - b.place!),
    paused: items.filter((i) => i.place === null && i.unknown === 'paused')
  };
}

/** What holds a whole line, or some of its projects. Null: nothing does. */
export function pausedWords(plan: BacklogPlan): string | null {
  const all = plan.paused.global ? 'This line is paused: nothing more starts until it goes on.' : null;
  const n = plan.paused.projects.length;
  if (n === 0) return all;
  const names = [...new Set(plan.items.filter((i) => plan.paused.projects.includes(i.project)).map((i) => i.projectName))];
  const them = names.length === n ? joined(names) : null;
  // Going on with the line does not go on with these, so they are named beside it.
  if (all) return `${all} Also paused separately: ${them ?? plural(n, 'project', 'projects')}.`;
  return them ? `Paused: ${them}. Nothing more of ${n === 1 ? 'it' : 'them'} starts until it goes on.` : `${plural(n, 'project is', 'projects are')} paused here.`;
}

/** The quiet half of a row: "claude, high priority". */
export const itemWords = (i: PlannedItem): string => capitalized([i.agent || null, i.priority === 'normal' ? null : `${i.priority} priority`].filter(Boolean).join(', '));

// ---- where an item can go -----------------------------------------------------------------------------------------------------

export interface MoveChoice { id: 'first-of-all' | 'first' | 'earlier' | 'later' | 'last' | 'behind-others'; label: string; move: BacklogMove }

/**
 * What the daemon can do with an item: another place among its own project's (it then has the priority of the one it stands
 * before), or another priority, which is what decides between projects. `line` is the one on screen; the other items stand
 * in it as they do in the real one, so a choice made from a preview is a move of the real line too.
 */
export function moveChoices(line: PlannedItem[], item: PlannedItem): MoveChoice[] {
  const { queued } = lineParts(line);
  const mine = queued.filter((i) => i.project === item.project);
  const at = mine.findIndex((i) => i.id === item.id);
  if (at < 0) return [];
  const { id } = item;
  const last = mine[mine.length - 1];
  const before = mine[at - 1];
  const after = mine[at + 1];
  // An item before one of another priority would get that one.
  const beyond = mine[at + 2];
  return [
    ...(item.place! > 1 ? [{ id: 'first-of-all' as const, label: `Ahead of all projects${item.priority === 'urgent' ? '' : ' (makes it urgent)'}`, move: { id, position: 'top' as const, priority: 'urgent' } }] : []),
    ...(at > 1 ? [{ id: 'first' as const, label: `First in ${item.projectName}`, move: { id, beforeId: mine[0].id } }] : []),
    ...(before ? [{ id: 'earlier' as const, label: `Before "${before.title}"`, move: { id, beforeId: before.id } }] : []),
    ...(after ? [{ id: 'later' as const, label: `After "${after.title}"`, move: beyond?.priority === after.priority ? { id, beforeId: beyond.id } : { id, position: 'bottom' as const, priority: after.priority } }] : []),
    ...(beyond ? [{ id: 'last' as const, label: `Last in ${item.projectName}`, move: { id, position: 'bottom' as const, priority: last.priority } }] : []),
    ...(item.priority !== 'low' && queued.some((i) => i.project !== item.project)
      ? [{ id: 'behind-others' as const, label: 'Let other projects go first (makes it low priority)', move: { id, position: 'top' as const, priority: 'low' } }] : [])
  ];
}

/** Alt and an arrow, or Home. One step earlier at the front of its project is one ahead of the other projects. */
export function moveByKey(choices: MoveChoice[], key: string): BacklogMove | null {
  const pick = (...ids: MoveChoice['id'][]) => ids.map((id) => choices.find((c) => c.id === id)).find(Boolean)?.move ?? null;
  if (key === 'ArrowUp') return pick('earlier', 'first-of-all');
  if (key === 'ArrowDown') return pick('later', 'behind-others');
  return key === 'Home' ? pick('first', 'earlier', 'first-of-all') : null;
}

// ---- what a move does -----------------------------------------------------------------------------------------------------------

export interface EffectRow {
  id: string; title: string; project: string;
  before: string; after: string;
  change: string;
  effect: 'earlier' | 'later' | null;
  moved: boolean;
}

export interface MoveEffect {
  id: string; title: string;
  /** Places in the whole line; null where the daemon gives none. */
  from: number | null;
  to: number | null;
  /** The moved item first, then what gets later, then what gets earlier. */
  rows: EffectRow[];
  /** Without the moved item. */
  later: number;
  earlier: number;
  elsewhere: number;
  /** The priority it gets, where the move changes that. */
  priority: string | null;
  /** The whole of it in a line, for a narrow screen and a screen reader. */
  summary: string;
}

const UNKNOWN = 'not known';
const doneWords = (r: PlannedItem['ends'], starts: PlannedItem['starts'], now: number): string => {
  const ends = likelyText(r, now);
  if (ends) return ends;
  const begins = likelyText(starts, now);
  return begins ? `starts ${begins}` : UNKNOWN;
};

/** `real`: the line as it is now, for the place of an item whose times the move leaves alone. */
export function moveEffect(preview: BacklogPlan, real: BacklogPlan | null, id: string, now: number): MoveEffect | null {
  const item = preview.items.find((i) => i.id === id);
  if (!item) return null;
  const row = (i: PlannedItem): EffectRow => {
    const words = effectWords(i);
    const after = doneWords(i.ends, i.starts, now);
    return {
      id: i.id, title: i.title, project: i.projectName, after, before: words && i.was ? doneWords(i.was.ends, i.was.starts, now) : after,
      change: words ? capitalized(words.text) : 'Same time', effect: words?.effect ?? null, moved: i.id === id
    };
  };
  const others = lineParts(preview.items).queued.filter((i) => i.id !== id).map(row);
  const later = others.filter((r) => r.effect === 'later');
  const earlier = others.filter((r) => r.effect === 'earlier');
  const mine = row(item);
  const asItIs = real?.items.find((i) => i.id === id);
  const from = asItIs?.place ?? item.was?.place ?? null;
  const priority = asItIs && asItIs.priority !== item.priority ? item.priority : null;
  const elsewhere = preview.affectedElsewhere;
  return {
    id, title: item.title, from, to: item.place, rows: [mine, ...later, ...earlier], later: later.length, earlier: earlier.length, elsewhere, priority,
    summary: [
      ownTime(mine),
      priority ? `Its priority becomes ${priority}.` : '',
      later.length > 0 ? `${count(later.length)} later${whose(later)}.` : elsewhere > 0 ? '' : 'Nothing else gets later.',
      earlier.length > 0 ? `${count(earlier.length)} earlier.` : '',
      elsewhere > 0 ? `${plural(elsewhere, 'item that is', 'items that are')} not listed here ${elsewhere === 1 ? 'changes' : 'change'} too.` : ''
    ].filter(Boolean).join(' ')
  };
}

function ownTime(r: EffectRow): string {
  if (!r.effect) return 'Its own time stays the same.';
  if (r.after === UNKNOWN) return 'Its time is not known.';
  return `${r.after.startsWith('starts') ? capitalized(r.after) : `Done ${r.after}`}${r.before === UNKNOWN ? '' : `, was ${r.before.replace(/^starts /, 'to start ')}`}.`;
}

/** Which projects wait for it: ", in tidepool", ": 2 in tidepool, 1 in paperkite". */
function whose(rows: EffectRow[]): string {
  const by = new Map<string, number>();
  for (const r of rows) by.set(r.project, (by.get(r.project) ?? 0) + 1);
  return by.size === 1 ? `, in ${rows[0].project}` : `: ${[...by].sort((a, b) => b[1] - a[1]).map(([name, n]) => `${count(n)} in ${name}`).join(', ')}`;
}

/** "from 3 to 1 in line", and that it stays where it is. */
export function placeChange(e: Pick<MoveEffect, 'from' | 'to'>): string {
  if (e.to === null) return 'not in line';
  if (e.from === null || e.from === e.to) return `stays ${count(e.to)} in line`;
  return `from ${count(e.from)} to ${count(e.to)} in line`;
}

/** After it was done, beside Undo. `e` null: it was made before this page was opened. */
export function madeWords(title: string, e: Pick<MoveEffect, 'from' | 'to' | 'later' | 'earlier'> | null): string {
  if (!e || e.to === null) return `${title} was moved.`;
  const change = [e.later > 0 ? `${count(e.later)} later` : null, e.earlier > 0 ? `${count(e.earlier)} earlier` : null].filter(Boolean).join(', ');
  const place = e.from === null || e.from === e.to ? `is ${count(e.to)} in line` : `is now ${count(e.to)} in line, it was ${count(e.from)}`;
  return `${title} ${place}.${change ? ` Others: ${change}.` : ' Nothing else changed.'}`;
}

/** An item's time; in a preview, what the move does to it. */
export function itemWhen(i: PlannedItem, now: number): WhenWords {
  const words = plannedWords(i, now);
  const effect = effectWords(i);
  return effect ? { ...words, basis: capitalized(effect.text), tone: effect.effect === 'later' ? 'trouble' : words.tone } : words;
}

// ---- machines ------------------------------------------------------------------------------------------------------------------------

export interface MachineWords {
  name: string;
  text: string;
  /** Said where nothing is known of it now: it is not to be taken for a free one. */
  unread: string | null;
  notes: string[];
  /** Nothing runs, waits or is planned there, and that is known. */
  idle: boolean;
}

export function machineWords(m: PlanMachine, now: number): MachineWords {
  const room = machineRoom(m, now);
  const known = m.state === 'ok' && !room.old;
  const ahead = m.maintenance.filter((x) => x.until > now);
  return {
    name: m.name, text: room.text, idle: known && m.runsTotal === 0 && ahead.length === 0 && m.scheduled,
    unread: known ? null : m.state === 'ok' ? 'This is an old reading, so it is not counted as free.' : 'It is not read now, so it is not counted as free.',
    notes: [
      ...ahead.map((x) => `${x.what ?? 'Maintenance'} ${x.from <= now ? `until ${whenText(x.until, now)}` : `${whenText(x.from, now)} to ${whenText(x.until, now)}`}.`),
      ...(known && m.text ? [m.text.endsWith('.') ? m.text : `${m.text}.`] : []),
      ...(known && !m.scheduled ? ['Nothing here decides what runs when, so no run is listed.'] : [])
    ]
  };
}

/** Running and held first, then the line in its order. */
export function runsInOrder(m: PlanMachine): MachineRun[] {
  const rank = (r: MachineRun) => (r.state === 'waiting' ? 1 : 0);
  return [...m.runs].sort((a, b) => rank(a) - rank(b) || (a.place ?? 0) - (b.place ?? 0));
}

/** The quiet half of a run's row. */
export function runNote(r: MachineRun, now: number): string {
  const size = r.cores !== null ? coresText(r.cores) : null;
  const doing = r.state === 'running' ? (r.startedAt !== null ? `running for ${spanText(now - r.startedAt)}` : 'running')
    : r.state === 'held' ? 'held, nothing runs in it'
    : `${r.place !== null ? `${count(r.place)} in line` : 'in line'}${r.waitingOn ? `, waiting: ${r.waitingOn}` : ''}`;
  return [r.project, r.project ? doing : capitalized(doing), size].filter(Boolean).join(', ');
}

/** Only a start that is held for it is said as one; any other is expected, since a later run can start before it. */
export function runWhen(r: MachineRun, now: number): WhenWords {
  const basis = r.basisRuns !== null && r.basisRuns > 0 ? `from ${plural(r.basisRuns, 'earlier run', 'earlier runs')}` : 'no earlier runs to go by';
  if (r.state === 'held') return { main: r.expectedEndAt !== null && r.expectedEndAt > now ? `Held until ${whenText(r.expectedEndAt, now)}` : 'Until it is let go', basis: null, tone: 'plain' };
  if (r.state === 'running') {
    return r.expectedEndAt !== null && r.expectedEndAt > now ? { main: `Done about ${whenText(r.expectedEndAt, now)}`, basis, tone: 'plain' } : { main: 'End not known', basis: r.expectedSeconds !== null ? 'runs longer than before' : basis, tone: 'quiet' };
  }
  const start = r.expectedStartAt === null ? null : r.expectedStartAt > now ? whenText(r.expectedStartAt, now) : 'any time now';
  if (r.holdsPlace) {
    return {
      main: start ? `Reserved, starts ${start}` : 'Its start is reserved',
      basis: r.holdsPlaceUntil !== null && r.holdsPlaceUntil > now ? `later work is held back until ${whenText(r.holdsPlaceUntil, now)}` : 'later work is held back for it', tone: 'plain'
    };
  }
  return start ? { main: `Expected ${start}`, basis, tone: 'plain' } : { main: 'Start not known', basis: null, tone: 'quiet' };
}

// ---- accounts ----------------------------------------------------------------------------------------------------------------------------

/** What is left, and as of when. `withHost`: several hosts list accounts (`namesRepeat`), so each is told with its own. */
export function accountNote(a: PlanAccount, now: number, withHost = false): string {
  const on = withHost ? `${a.hostLabel}: ` : '';
  if (a.leftPct === null) return on ? `${on}what is left is not known, so it is not counted as free` : 'What is left is not known, so it is not counted as free';
  return `${on}${count(Math.round(a.leftPct))}% left${a.asOf !== null && now - a.asOf > OLD_AFTER_MS ? `, as of ${ageText(a.asOf, now)}` : ''}`;
}

export function accountWhen(a: PlanAccount, now: number): WhenWords {
  if (a.leftPct === null) return { main: 'Not known', basis: 'its limit is not reported', tone: 'quiet' };
  // One with nothing left is empty now, also when its week has room and is said to run out later.
  const emptyFrom = a.leftPct > 0 ? a.emptyFrom : null;
  // The limit that runs out refills it, not the one with the least left now.
  const at = emptyFrom !== null ? emptyRefillsAt(a) : refillOf(a, now);
  const refills = at !== null && at > now ? `refills ${whenText(at, now)}` : null;
  if (emptyFrom !== null) {
    const until = a.emptyUntil ?? emptyFrom;
    if (until <= now) return { main: 'May be empty by now', basis: refills, tone: 'trouble' };
    return {
      main: emptyFrom > now ? `Empty ${rangeText(emptyFrom, until, now)}` : `Empty by ${whenText(until, now)}`,
      basis: `at today's pace${refills ? `, ${refills}` : ''}`, tone: 'trouble'
    };
  }
  return refills ? { main: capitalized(refills), basis: a.leftPct <= 0 ? 'nothing is left until then' : 'nothing says that it runs out before', tone: 'plain' } : { main: 'Refill time not known', basis: null, tone: 'quiet' };
}

// ---- what it all rests on ---------------------------------------------------------------------------------------------------------------------

/** The page's own part of what it assumes, then the hosts' for their lines. */
export function assumptions(lines: PlanLine[], manyHosts: boolean): string[] {
  const runs = lines.reduce((n, l) => n + l.plan.runs, 0);
  return [
    runs > 0
      ? `Times are measured from ${plural(runs, 'earlier piece of backlog work', 'earlier pieces of backlog work')}: half was done by the first time given, 8 in 10 by the second.`
      : 'No earlier backlog work has been measured here yet, so most times are not known.',
    'Machines count as they are now. One that is not read is never counted as free.',
    'A reserved start is kept. Every other start is expected and not promised: a later run can start before an earlier one.',
    'AI accounts are taken to go on at today\'s pace.',
    ...lines.flatMap((l) => l.plan.assumptions.map((a) => `${manyHosts ? `${l.hostLabel}: ${a}` : capitalized(a)}${a.endsWith('.') ? '' : '.'}`))
  ];
}
