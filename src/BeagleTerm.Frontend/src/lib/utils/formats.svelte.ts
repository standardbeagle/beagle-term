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

/** viewer-formats.svelte.ts, followSystem and tests only. */
export function useFormats(f: ViewerFormats): void {
  if (!sameFormats(f, current)) current = f;
}

/**
 * For a page with no settings of its own (the phone): the system's formats, looked at again each time the page is shown,
 * because nothing tells a page that its device moved to another zone. Returns the stop.
 */
export function followSystem(): () => void {
  const look = () => { if (document.visibilityState === 'visible') useFormats(resolveFormats()); };
  look();
  document.addEventListener('visibilitychange', look);
  window.addEventListener('languagechange', look);
  return () => {
    document.removeEventListener('visibilitychange', look);
    window.removeEventListener('languagechange', look);
  };
}

const made = new Map<string, Intl.DateTimeFormat>();

/** A moment a date can hold; past it, formatting throws. */
export function isMoment(at: number): boolean {
  return Math.abs(at) <= 8.64e15;
}

function say(at: number, o: Intl.DateTimeFormatOptions): string {
  if (!isMoment(at)) return '';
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
export function time(at: number, seconds = false): string {
  return say(at, { ...hourMinute(), ...(seconds ? { second: '2-digit' } : {}) });
}

/** "2026". */
export function yearText(at: number): string {
  return say(at, { year: 'numeric' });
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

/** "Fri": a day on an axis. */
export function weekday(at: number): string {
  return say(at, { weekday: 'short' });
}

/** Everything, with the zone: what a relative or shortened time says on hover and tap. */
export function full(at: number): string {
  return say(at, { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric', ...hourMinute(), timeZoneName: 'short' });
}

/** "Fri, Dec 18, 2:14 PM", and the year when it is not `now`'s: a moment in a text that is read on any later day. */
export function moment(at: number, now: number): string {
  const year = yearText(at) === yearText(now) ? {} : ({ year: 'numeric' } as const);
  return say(at, { weekday: 'short', day: 'numeric', month: 'short', ...year, ...hourMinute() });
}

/** "Dec 18, 2026"; without the year where the reader knows it. */
export function dateText(at: number, year = true): string {
  return say(at, { month: 'short', day: 'numeric', ...(year ? { year: 'numeric' } : {}) });
}

/** "Dec 18, 2026, 2:14 PM": a column of times on any day. */
export function stamp(at: number, seconds = false): string {
  return say(at, { year: 'numeric', month: 'short', day: 'numeric', ...hourMinute(), ...(seconds ? { second: '2-digit' } : {}) });
}

/** "Dec 18, 2:14 PM": where the reader knows the year. */
export function dateTime(at: number): string {
  return say(at, { month: 'short', day: 'numeric', ...hourMinute() });
}

/** The time while it is today, else the date with it ("Dec 18, 2:14 PM"), and the year once it is another. */
export function dayTime(at: number, now: number): string {
  if (day(at) === day(now)) return time(at);
  return yearText(at) === yearText(now) ? dateTime(at) : stamp(at);
}

/**
 * A clock reading that names no zone ("2026-12-18T14:14:00", a host's own), as the moment at which the READER's
 * clock shows it: formatted, it says the host's hour in the reader's form. Never show it with a zone name.
 */
export function wallClock(text: string): number {
  const utc = Date.parse(`${text}Z`);
  if (Number.isNaN(utc)) return NaN;
  return utc - aheadOfUtc(utc - aheadOfUtc(utc));
}

/** A moment for the wire, written as the reader's clock shows it with its distance from UTC: a host can tell their days from it. */
export function isoHere(at: number): string {
  const ahead = Math.round(aheadOfUtc(at) / 60_000);
  const two = (n: number) => String(n).padStart(2, '0');
  return new Date(at + ahead * 60_000).toISOString().replace('Z', `${ahead < 0 ? '-' : '+'}${two(Math.floor(Math.abs(ahead) / 60))}:${two(Math.abs(ahead) % 60)}`);
}

/** How far the reader's clock is ahead of UTC at a moment: `at` plus this, read as UTC, is what their clock shows. */
export function aheadOfUtc(at: number): number {
  let f = made.get(current.timeZone);
  if (!f) made.set(current.timeZone, (f = new Intl.DateTimeFormat('en-u-nu-latn', {
    timeZone: current.timeZone, hourCycle: 'h23', year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric', second: 'numeric',
  })));
  const p = Object.fromEntries(f.formatToParts(at).map((x) => [x.type, Number(x.value)]));
  return Date.UTC(p.year, p.month - 1, p.day, p.hour, p.minute, p.second) - Math.floor(at / 1000) * 1000;
}

/** A moment as a `datetime-local` field holds it, on the reader's clock: "2026-12-24T18:00". */
export function fieldTime(at: number): string {
  const parts = new Intl.DateTimeFormat('en-u-nu-latn', {
    timeZone: current.timeZone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit'
  }).formatToParts(at);
  const p = Object.fromEntries(parts.map((x) => [x.type, x.value]));
  return `${p.year}-${p.month}-${p.day}T${p.hour}:${p.minute}`;
}

/** A calendar day that names no zone ("2026-12-18", a day the daemon counted) in the reader's form: "Dec 18, 2026". */
export function calendarDay(date: string): string {
  return dateText(wallClock(`${date}T12:00:00`)) || date;
}

const numbers = new Map<string, Intl.NumberFormat>();

/** "12,345", "12.345", "12 345"; `digits`: exactly that many decimals. */
export function count(n: number, digits?: number): string {
  return written(n, digits, digits);
}

/** At most `digits` decimals, and none that are zero: a chart's ticks. */
export function upTo(n: number, digits: number): string {
  return written(n, 0, digits);
}

function written(n: number, least?: number, most?: number): string {
  const key = `${current.locale} ${least ?? ''} ${most ?? ''}`;
  let f = numbers.get(key);
  if (!f) numbers.set(key, (f = new Intl.NumberFormat(current.locale, most === undefined ? {} : { minimumFractionDigits: least, maximumFractionDigits: most })));
  // What rounds to nothing is 0, not "-0".
  return f.format(Math.abs(n) < 0.5 * 10 ** -(most ?? 3) ? 0 : n);
}

/** An amount in US dollars, what providers charge in, written the reader's way. */
export function dollars(amount: number, digits = 2): string {
  return new Intl.NumberFormat(current.locale, { style: 'currency', currency: 'USD', minimumFractionDigits: digits, maximumFractionDigits: digits }).format(amount);
}

/** "3 minutes ago", "yesterday". English like the words around it: the interface is not translated. */
export function relativeWords(n: number, unit: Intl.RelativeTimeFormatUnit): string {
  return new Intl.RelativeTimeFormat('en', { numeric: 'auto' }).format(n, unit);
}

let names: { locale: string; compare: (a: string, b: string) => number } | null = null;

/** The order of names in a list: the reader's alphabet, "file2" before "file10", case and accents aside. */
export function compareNames(a: string, b: string): number {
  if (names?.locale !== current.locale) names = { locale: current.locale, compare: new Intl.Collator(current.locale, { numeric: true, sensitivity: 'base' }).compare };
  return names.compare(a, b);
}
