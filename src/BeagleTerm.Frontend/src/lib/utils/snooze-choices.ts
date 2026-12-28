/**
 * The times a message can be put off to, on the reader's own clock (their zone and form: `formats.svelte.ts`). The page only turns a
 * choice into a moment; the daemon keeps it and brings the message back.
 */
import { clock, fieldTime, wallClock } from './formats.svelte';

export { fieldTime };

export interface SnoozeChoice {
  id: 'hour' | 'evening' | 'morning';
  label: string;
  at: number;
  /** The same moment as the reader's clock will show it. */
  when: string;
}

const MINUTE = 60_000;
/** An evening nearer than this is no longer a choice of its own. */
const SOON_MS = 30 * MINUTE;
/** Before this hour "tomorrow morning" would name the day after the one the reader means. */
const NIGHT_ENDS = 5;
const EVENING = '18:00';
const MORNING = '09:00';
/** The daemon's bound (`PostStore.MaxSnooze`), a little within it. */
const LONGEST_MS = 365 * 24 * 60 * MINUTE;

/** What a `datetime-local` field holds, as a moment; NaN while it is not whole. */
export function fieldMoment(text: string): number {
  return /^\d{4}-\d\d-\d\dT\d\d:\d\d/.test(text) ? wallClock(text.length === 16 ? `${text}:00` : text) : NaN;
}

function dayAfter(day: string): string {
  return new Date(Date.parse(`${day}T00:00:00Z`) + 24 * 60 * MINUTE).toISOString().slice(0, 10);
}

export function snoozeChoices(now: number): SnoozeChoice[] {
  const [today, time] = fieldTime(now).split('T');
  const night = Number(time.slice(0, 2)) < NIGHT_ENDS;
  const choice = (id: SnoozeChoice['id'], label: string, at: number): SnoozeChoice => ({ id, label, at, when: clock(at, now) });
  const evening = fieldMoment(`${today}T${EVENING}`);
  return [
    choice('hour', '1 hour', now + 60 * MINUTE),
    ...(evening - now >= SOON_MS ? [choice('evening', 'This evening', evening)] : []),
    choice('morning', night ? 'This morning' : 'Tomorrow morning', fieldMoment(`${night ? today : dayAfter(today)}T${MORNING}`))
  ].sort((a, b) => a.at - b.at);
}

/** Why a picked time cannot be used, or null. */
export function pickRefused(at: number, now: number): string | null {
  if (Number.isNaN(at)) return null;
  if (at <= now) return 'That time has passed.';
  return at - now > LONGEST_MS ? 'Pick a time within a year.' : null;
}
