/**
 * The one place the window turns an instant into words. Everything stored or sent stays ISO 8601 UTC; this reads the
 * user's own locale, zone and clock (the system's, or Settings → General → Dates and times) and is reactive, so text on
 * screen follows a changed setting or a computer that moved zones. `FormatOwnerInvariantTests` fails on a new
 * toLocale* / Intl use anywhere else. Twins: ViewerFormats.cs, bctl's formats.go (tests/fixtures/formats-vectors.json).
 */
export type HourCycle = 'h12' | 'h23';

export interface ViewerFormats {
  /** BCP 47. */
  readonly locale: string;
  /** IANA. */
  readonly timeZone: string;
  readonly hourCycle: HourCycle;
  /** ISO: 1 Monday … 7 Sunday. */
  readonly firstDay: number;
}

export interface FormatOverrides {
  /** Empty: the system's. */
  locale?: string;
  timeZone?: string;
  hourCycle?: HourCycle | '';
}

export function isLocale(tag: string): boolean {
  try {
    return Intl.DateTimeFormat.supportedLocalesOf(tag).length > 0;
  } catch {
    return false;
  }
}

export function isTimeZone(zone: string): boolean {
  try {
    new Intl.DateTimeFormat('en', { timeZone: zone });
    // An offset ("+05:30") is accepted by Intl and names no place: no daylight saving, and hosts refuse it.
    return /^[A-Za-z]/.test(zone);
  } catch {
    return false;
  }
}

function firstDayOf(locale: string): number {
  const l = new Intl.Locale(locale) as Intl.Locale & { getWeekInfo?: () => { firstDay: number }; weekInfo?: { firstDay: number } };
  return l.getWeekInfo?.().firstDay ?? l.weekInfo?.firstDay ?? 1;
}

/** The system's formats with the user's choices over them; a choice this browser does not know is left out. */
export function resolveFormats(o: FormatOverrides = {}): ViewerFormats {
  const system = new Intl.DateTimeFormat().resolvedOptions();
  const locale = o.locale && isLocale(o.locale) ? o.locale : system.locale;
  // As the browser names it: a typed "US/Eastern" or "europe/paris" is no zone to a host that has only the current names.
  const timeZone = o.timeZone && isTimeZone(o.timeZone)
    ? new Intl.DateTimeFormat('en', { timeZone: o.timeZone }).resolvedOptions().timeZone
    : system.timeZone;
  const h12 = new Intl.DateTimeFormat(locale, { hour: 'numeric' }).resolvedOptions().hour12 === true;
  return { locale, timeZone, hourCycle: o.hourCycle || (h12 ? 'h12' : 'h23'), firstDay: firstDayOf(locale) };
}

export function sameFormats(a: ViewerFormats, b: ViewerFormats): boolean {
  return a.locale === b.locale && a.timeZone === b.timeZone && a.hourCycle === b.hourCycle && a.firstDay === b.firstDay;
}

let current = $state.raw<ViewerFormats>(resolveFormats());

export function viewerFormats(): ViewerFormats {
  return current;
}

/** viewer-formats.svelte.ts and tests only. */
export function useFormats(f: ViewerFormats): void {
  if (!sameFormats(f, current)) current = f;
}

const made = new Map<string, Intl.DateTimeFormat>();

function say(at: number, o: Intl.DateTimeFormatOptions): string {
  const f = current;
  const key = JSON.stringify([f, o]);
  let d = made.get(key);
  if (!d) made.set(key, (d = new Intl.DateTimeFormat(f.locale, { ...o, timeZone: f.timeZone })));
  return d.format(at);
}

function hourMinute(): Intl.DateTimeFormatOptions {
  // "numeric" alone gives "5:00" on a 24-hour clock.
  return { hour: current.hourCycle === 'h12' ? 'numeric' : '2-digit', minute: '2-digit', hourCycle: current.hourCycle };
}

const DAY: Intl.DateTimeFormatOptions = { year: 'numeric', month: 'numeric', day: 'numeric' };
/** From here on a weekday alone could be read as the wrong week's. */
const FAR_MS = 6 * 86_400_000;

/** "1:55 PM", "13:55". */
export function time(at: number): string {
  return say(at, hourMinute());
}

/** The calendar day, in the user's short form. */
export function day(at: number): string {
  return say(at, DAY);
}

/** The time while it is today, else the weekday and time, else (six days away or more) the date too. */
export function clock(at: number, now: number): string {
  if (day(at) === day(now)) return time(at);
  return Math.abs(at - now) < FAR_MS
    ? say(at, { weekday: 'short', ...hourMinute() })
    : say(at, { weekday: 'short', day: 'numeric', month: 'short', ...hourMinute() });
}

/** Everything, with the zone: what a relative or shortened time says on hover and tap. */
export function full(at: number): string {
  return say(at, { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric', ...hourMinute(), timeZoneName: 'short' });
}
