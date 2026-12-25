/**
 * The planning screens' time axis, pure: where a moment is on it, its marks, and the bars that a piece of work, an item of
 * the backlog and an account make. One axis for every row of a page: it begins now and is `spanMs` long.
 */
import { aheadOfUtc, time, weekday } from './formats.svelte';
import { emptyRefillsAt, likelyText, refillOf, spanText, whenText } from './project-plan';
import type { Account, LikelyRange, Machine, MachineRun, PlannedItem, WorkFinish, WorkStage } from '$lib/types/project-plan';

const MIN = 60_000;
const HOUR = 60 * MIN;

export interface PlanAxis { now: number; spanMs: number }

/**
 * `could`: from when half of the earlier pieces were done to when eight in ten were. `you`: waits for the user.
 * `reserved`: a start that is promised. `away`: a machine or an account is not there. `before`: where it was before a move.
 */
export type BarKind = 'running' | 'planned' | 'could' | 'you' | 'reserved' | 'away' | 'before';
export interface LaneBar { kind: BarKind; from: number; to: number; label: string }
export interface Lane {
  bars: LaneBar[];
  /** Said in the lane where no bar can: "end not known". `at`: where it begins. */
  note: { text: string; at: number } | null;
}

/** Where a moment is, 0 to 100. */
export function placeOf(at: number, axis: PlanAxis): number {
  return Math.max(0, Math.min(100, ((at - axis.now) / axis.spanMs) * 100));
}

export interface PlacedBar extends LaneBar { left: number; width: number; /** It goes on past the right edge. */ goesOn: boolean }

/** The bars that are on this axis, with where they are drawn. */
export function placedBars(bars: LaneBar[], axis: PlanAxis): PlacedBar[] {
  const end = axis.now + axis.spanMs;
  return bars.filter((b) => b.to > axis.now && b.from < end && b.to > b.from).map((b) => {
    const left = placeOf(b.from, axis);
    return { ...b, left, width: placeOf(b.to, axis) - left, goesOn: b.to > end };
  });
}

export interface AxisMark { at: number; left: number; label: string; midnight: boolean }

function stepHours(spanMs: number): number {
  const h = spanMs / HOUR;
  return h <= 8 ? 2 : h <= 12 ? 3 : h <= 24 ? 6 : h <= 72 ? 12 : 24;
}

/** Marks at round hours of the reader's clock, the day's name at midnight. */
export function axisMarks(axis: PlanAxis): AxisMark[] {
  const step = stepHours(axis.spanMs) * HOUR;
  const end = axis.now + axis.spanMs;
  const out: AxisMark[] = [];
  // Counted on the reader's clock and turned back, so the marks stay on round hours over a change to summer time.
  for (let wall = Math.ceil((axis.now + aheadOfUtc(axis.now)) / step) * step; out.length < 50; wall += step) {
    const guess = wall - aheadOfUtc(wall);
    const at = wall - aheadOfUtc(guess);
    if (at >= end) break;
    if (at <= axis.now) continue;
    const midnight = wall % (24 * HOUR) === 0;
    out.push({ at, left: placeOf(at, axis), label: midnight ? weekday(at) : time(at), midnight });
  }
  return out;
}

/** The marks that have room for their label when a label is `labelPct` of the axis wide and "Now 13:20" takes `nowPct`. */
export function labelledMarks(marks: AxisMark[], nowPct: number, labelPct: number): AxisMark[] {
  let free = nowPct;
  return marks.filter((m) => {
    if (m.left - labelPct / 2 < free || m.left + labelPct / 2 > 100) return false;
    free = m.left + labelPct / 2;
    return true;
  });
}

// ---- what makes which bars ------------------------------------------------------------------------------------------------

const known = (r: LikelyRange | null): { half: number; most: number } | null => {
  const half = r?.halfBy ?? r?.mostBy ?? null;
  return half === null ? null : { half, most: Math.max(half, r?.mostBy ?? half) };
};

function upTo(kind: 'running' | 'planned', from: number, r: { half: number; most: number }, label: string): LaneBar[] {
  const bars: LaneBar[] = r.half > from ? [{ kind, from, to: r.half, label }] : [];
  if (r.most > r.half) bars.push({ kind: 'could', from: Math.max(from, r.half), to: r.most, label });
  return bars;
}

/** A piece of work: what is under way runs from now, and what waits for the user stands at now. */
export function pieceLane(piece: { title: string; stage: WorkStage | null; finish: WorkFinish | null }, axis: PlanAxis): Lane {
  const { now } = axis;
  const state = piece.stage?.state;
  if (state === 'waits-for-user') {
    const since = piece.stage?.since;
    return { bars: [{ kind: 'you', from: now, to: now + axis.spanMs * 0.05, label: since ? `Waits for you, ${spanText(now - since)}` : 'Waits for you' }], note: null };
  }
  const going = state === 'working' || state === 'checks-running' || state === 'in-merge-queue';
  // An estimate counts on its going on: what stands still has none.
  if (piece.stage?.unattended || state === 'stalled') return { bars: [], note: null };
  const range = piece.finish?.state === 'estimated' ? known(piece.finish) : null;
  if (range && range.most > now) return { bars: upTo(going ? 'running' : 'planned', now, range, `${piece.title}: likely done ${likelyText(piece.finish, now)}`), note: null };
  return { bars: [], note: going ? { text: 'running, end not known', at: now } : null };
}

/** An item of the backlog, and in the preview of a move where it was before. */
export function plannedLane(item: PlannedItem, axis: PlanAxis): Lane {
  const { now } = axis;
  const running = item.place === null;
  const starts = running ? { half: now, most: now } : known(item.starts);
  const ends = known(item.ends);
  const bars: LaneBar[] = [];
  const was = item.effect && item.was ? known(item.was.starts) : null;
  if (was && item.was) bars.push({ kind: 'before', from: was.half, to: known(item.was.ends)?.half ?? was.half + HOUR, label: 'Before the change' });
  // A paused one has no place either.
  if (item.unknown === 'paused') return { bars, note: { text: 'paused', at: now } };
  if (!starts) return { bars, note: null };
  if (!ends) return { bars, note: { text: running ? 'running, end not known' : 'end not known', at: Math.max(now, starts.half) } };
  if (starts.half >= now + axis.spanMs) return { bars, note: { text: `starts ${whenText(starts.half, now)}`, at: now + axis.spanMs } };
  return { bars: [...bars, ...upTo(running ? 'running' : 'planned', Math.max(now, starts.half), ends, `${item.title}: likely done ${likelyText(item.ends, now)}`)], note: null };
}

/** What an account has room for until it refills. */
export function accountLane(a: Account, axis: PlanAxis): Lane {
  const { now } = axis;
  if (a.leftPct === null) return { bars: [], note: { text: 'limit not known', at: now } };
  if (a.emptyFrom === null && a.refillsAt === null && a.leftPct > 0) return { bars: [], note: { text: 'no refill time known', at: now } };
  const refillsAt = refillOf(a, now);
  if (a.emptyFrom === null && refillsAt !== null && refillsAt <= now) return { bars: [], note: { text: 'was to refill, not read since', at: now } };
  if (a.leftPct <= 0) {
    return refillsAt === null ? { bars: [], note: { text: 'empty, refill time not known', at: now } }
      : { bars: [{ kind: 'away', from: now, to: refillsAt, label: `Empty until it refills ${whenText(refillsAt, now)}` }], note: null };
  }
  // No time to run out in: it lasts, or its pace is not known. The daemon does not say which.
  if (a.emptyFrom === null) return { bars: [{ kind: 'running', from: now, to: a.refillsAt!, label: `Has room now, refills ${whenText(a.refillsAt!, now)}` }], note: null };
  const until = Math.max(a.emptyFrom, a.emptyUntil ?? a.emptyFrom);
  // The limit that runs out refills it, not the one with the least left now.
  const refills = emptyRefillsAt(a);
  return {
    bars: [
      { kind: 'running', from: now, to: a.emptyFrom, label: 'Has room' },
      { kind: 'could', from: Math.max(now, a.emptyFrom), to: until, label: 'Runs out in this time' },
      { kind: 'away', from: Math.max(now, until), to: refills ?? now + axis.spanMs, label: refills === null ? 'Empty, refill time not known' : `Empty until it refills ${whenText(refills, now)}` }
    ],
    note: null
  };
}

/** When a machine is not there. */
export function maintenanceLane(m: Pick<Machine, 'maintenance'>, now: number): Lane {
  return { bars: m.maintenance.map((x) => ({ kind: 'away', from: Math.max(now, x.from), to: x.until, label: `${x.what ?? 'Maintenance'} until ${whenText(x.until, now)}` })), note: null };
}

/** One run on a machine. A held start is drawn as the promise it is. */
export function runLane(r: MachineRun, axis: PlanAxis): Lane {
  const { now } = axis;
  if (r.state === 'running') {
    return r.expectedEndAt !== null && r.expectedEndAt > now
      ? { bars: [{ kind: 'running', from: now, to: r.expectedEndAt, label: `${r.label}: likely done ${whenText(r.expectedEndAt, now)}` }], note: null }
      : { bars: [], note: { text: 'running, end not known', at: now } };
  }
  if (r.state === 'held') {
    return r.expectedEndAt !== null && r.expectedEndAt > now
      ? { bars: [{ kind: 'reserved', from: now, to: r.expectedEndAt, label: `${r.label}: held until ${whenText(r.expectedEndAt, now)}` }], note: null }
      : { bars: [], note: { text: 'held, end not known', at: now } };
  }
  if (r.expectedStartAt === null) return { bars: [], note: { text: 'start not known', at: now } };
  const start = Math.max(now, r.expectedStartAt);
  if (r.expectedEndAt === null) return { bars: [], note: { text: 'end not known', at: start } };
  return { bars: [{ kind: r.holdsPlace ? 'reserved' : 'planned', from: start, to: r.expectedEndAt, label: `${r.label}: likely starts ${whenText(start, now)}` }], note: null };
}
