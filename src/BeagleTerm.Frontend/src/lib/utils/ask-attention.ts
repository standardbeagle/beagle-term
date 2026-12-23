/**
 * Whether a terminal that waits on the user still asks for their attention, as its daemon decided it (`WaitAttention.cs`):
 * the user can clear one ask, or ignore the terminal until they turn it back on. The daemon keeps the terminal's true
 * state (`needs-input`) and says this beside it. Here, once, at the point a report comes in, the two become the state
 * every view reads, so the Inbox, the dock, the tab, the sidebar and the phone cannot disagree.
 */
import type { ActivityWhy } from './activity-why';

export interface AskAttention {
  /** The ask it waits on, which a clear names; null while it does not wait. */
  ask: number | null;
  cleared: boolean;
  ignored: boolean;
}

/** The wire's `attention`, checked; undefined when absent (an older daemon, or nothing to say). */
export function readAttention(raw: unknown): AskAttention | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const r = raw as Record<string, unknown>;
  const ask = typeof r.ask === 'number' && Number.isFinite(r.ask) ? r.ask : null;
  const ignored = r.ignored === true;
  return ask === null && !ignored ? undefined : { ask, cleared: ask !== null && r.cleared === true, ignored };
}

/** The user has put it away: nothing about its wait is raised. */
export function silenced(a: AskAttention | undefined): boolean {
  return !!a && (a.ignored || a.cleared);
}

export function sameAttention(a: AskAttention | undefined, b: AskAttention | undefined): boolean {
  return a?.ask === b?.ask && a?.cleared === b?.cleared && a?.ignored === b?.ignored;
}

/** The state to show: a wait the user put away is drawn as an idle terminal's. Any other state is untouched. */
export function shownState<S extends string>(state: S, a: AskAttention | undefined): S | 'idle' {
  return state === 'needs-input' && silenced(a) ? 'idle' : state;
}

/** The daemon's line for it: one that says the terminal needs the user, once put away, says so quietly instead. */
export function shownWhy(why: ActivityWhy | undefined, a: AskAttention | undefined): ActivityWhy | undefined {
  if (why?.level !== 'needs-you' || !silenced(a)) return why;
  const { quietAfterMs: _never, ...rest } = why;
  return { ...rest, level: 'idle', rank: 4, headline: a!.ignored ? 'Waiting on you (ignored)' : 'Waiting on you (cleared)' };
}
