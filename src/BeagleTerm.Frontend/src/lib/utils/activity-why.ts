/**
 * The daemon's answer to "is it stuck, and on what?" for a terminal (`ActivityWhy.cs`), as the window reads and shows
 * it. The daemon DECIDES the line — its level, headline, detail, which time it is measured from, and the threshold past
 * which that time itself means it may be stuck. This file only formats: the age at human scale (the same buckets as
 * the daemon's `AgeText`, so `bctl` and the window read alike) and whether the age has passed the daemon's threshold.
 */

/** needs-you · stuck · waiting · working · idle · unknown, in the order the Agents view sorts them. */
export type WhyLevel = 'needs-you' | 'stuck' | 'waiting' | 'working' | 'idle' | 'unknown';

export interface ActivityWhy {
  level: WhyLevel;
  /** Sort order (0 first): the daemon's, so every list agrees. */
  rank: number;
  headline: string;
  detail?: string;
  /**
   * `headline`: the age follows the headline ("Quiet 12m"); `trailing`: it ends the line ("last activity 3m ago");
   * `active`: a sign of life within the daemon's quiet threshold — "active now", and no time is sent.
   */
  ageStyle?: 'headline' | 'trailing' | 'active';
  /** Epoch ms the age is measured from. */
  ageFrom?: number;
  /** Past this many ms of age, the silence itself is the sign it may be stuck (0: it is already). Absent: never. */
  quietAfterMs?: number;
  /**
   * When what it waits on is expected to move, from the reporter's history (the daemon picks which): the soonest
   * queued run's start, or the last running run's end, and what that rests on. Absent where there is no basis.
   */
  estimate?: WhyEstimate;
}

export interface WhyEstimate {
  kind: 'starts' | 'ends';
  /** Epoch ms. */
  at: number;
  basis?: string;
}

const LEVELS = new Set<WhyLevel>(['needs-you', 'stuck', 'waiting', 'working', 'idle', 'unknown']);
const MAX_TEXT = 200;

function text(v: unknown): string | undefined {
  return typeof v === 'string' && v.trim() ? v.trim().slice(0, MAX_TEXT) : undefined;
}

function finite(v: unknown): number | undefined {
  return typeof v === 'number' && Number.isFinite(v) ? v : undefined;
}

/** The daemon's `why`, checked field by field; undefined when it is absent or not one. */
export function readWhy(raw: unknown): ActivityWhy | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const r = raw as Record<string, unknown>;
  const headline = text(r.headline);
  if (!headline || typeof r.level !== 'string' || !LEVELS.has(r.level as WhyLevel)) return undefined;
  const detail = text(r.detail);
  const ageFrom = finite(r.ageFrom);
  const quietAfterMs = finite(r.quietAfterMs);
  const ageStyle = r.ageStyle === 'headline' || r.ageStyle === 'trailing' || r.ageStyle === 'active' ? r.ageStyle : undefined;
  const e = r.estimate as Record<string, unknown> | null | undefined;
  const estimateAt = e && typeof e === 'object' ? finite(e.at) : undefined;
  const estimate: WhyEstimate | undefined = e && estimateAt !== undefined && (e.kind === 'starts' || e.kind === 'ends')
    ? { kind: e.kind, at: estimateAt, ...(text(e.basis) ? { basis: text(e.basis) } : {}) }
    : undefined;
  return {
    level: r.level as WhyLevel,
    rank: finite(r.rank) ?? 5,
    headline,
    ...(detail ? { detail } : {}),
    ...(ageStyle ? { ageStyle } : {}),
    ...(ageFrom !== undefined ? { ageFrom } : {}),
    ...(quietAfterMs !== undefined && quietAfterMs >= 0 ? { quietAfterMs } : {}),
    ...(estimate ? { estimate } : {})
  };
}

/** Said of an agent the daemon has no state for, until its own line arrives (`ActivityWhy.NoStatus`). */
export const NO_STATUS_WORD = 'No status';

/**
 * The daemon's word for an agent whose state it does not know; null for one it does, and for a program that is no
 * agent. An agent that reports nothing is neither working nor idle, and every list says so with this one word.
 */
export function noStatusWord(agent: string | null | undefined, state: string | null | undefined, why?: ActivityWhy): string | null {
  if (!agent || (state && state !== 'unknown')) return null;
  return why?.level === 'unknown' ? why.headline : NO_STATUS_WORD;
}

export function sameWhy(a: ActivityWhy | undefined, b: ActivityWhy | undefined): boolean {
  if (a === b) return true;
  if (!a || !b) return false;
  return a.level === b.level && a.rank === b.rank && a.headline === b.headline && a.detail === b.detail
    && a.ageStyle === b.ageStyle && a.ageFrom === b.ageFrom && a.quietAfterMs === b.quietAfterMs
    && a.estimate?.kind === b.estimate?.kind && a.estimate?.at === b.estimate?.at && a.estimate?.basis === b.estimate?.basis;
}

export const AGE_NOW = 'now';

/**
 * An age at human scale: under 10 s "now", under a minute in tens of seconds ("40s"), under an hour in minutes
 * ("3m"), then hours and five-minute steps ("1h 5m"). The daemon's `ActivityWhy.AgeText` is the same table.
 */
export function formatAge(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  if (s < 10) return AGE_NOW;
  if (s < 60) return `${Math.floor(s / 10) * 10}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  const rest = Math.floor((m % 60) / 5) * 5;
  return rest === 0 ? `${h}h` : `${h}h ${rest}m`;
}

/** The age the line is measured from, at `now`; undefined when it names none. */
export function whyAge(why: ActivityWhy | undefined, now: number): string | undefined {
  if (why?.ageStyle === 'active') return AGE_NOW;
  return why?.ageFrom === undefined ? undefined : formatAge(now - why.ageFrom);
}

/** Whether the age has passed the daemon's "may be stuck" threshold. */
export function whyAgeAlarming(why: ActivityWhy | undefined, now: number): boolean {
  if (!why) return false;
  if (why.level === 'stuck') return true;
  return why.quietAfterMs !== undefined && why.ageFrom !== undefined && now - why.ageFrom >= why.quietAfterMs;
}

/**
 * "next run starts in ~15m" / "runs done in ~6m", as the daemon's `EstimateText` renders it; undefined once the time
 * has passed (a spent estimate says nothing) or when there is none.
 */
export function estimateText(estimate: WhyEstimate | undefined, now: number): string | undefined {
  if (!estimate || estimate.at <= now) return undefined;
  const age = formatAge(estimate.at - now);
  const left = age === AGE_NOW ? 'a moment' : `~${age}`;
  return estimate.kind === 'starts' ? `next run starts in ${left}` : `runs done in ${left}`;
}

/** The one-line answer, as `ActivityWhy.Why.Text` renders it: "Working · 2 subagents running · last activity 40s ago". */
export function whyText(why: ActivityWhy, now: number): string {
  let head = why.headline;
  let tail: string | undefined;
  const age = whyAge(why, now);
  if (age !== undefined) {
    if (why.ageStyle === 'headline') head = `${why.headline} ${age}`;
    else if (why.ageStyle === 'trailing') tail = age === AGE_NOW ? 'active now' : `last activity ${age} ago`;
    else if (why.ageStyle === 'active') tail = 'active now';
  }
  return [head, why.detail, estimateText(why.estimate, now), tail].filter((p): p is string => !!p).join(' · ');
}
