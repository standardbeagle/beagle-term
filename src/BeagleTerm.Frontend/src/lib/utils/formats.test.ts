import { afterEach, describe, expect, it, vi } from 'vitest';
import vectors from '../../../../../tests/fixtures/formats-vectors.json';
import { aheadOfUtc, calendarDay, clock, count, day, full, upTo, wallClock, weekday, followSystem, viewerFormats, isLocale, isTimeZone, resolveFormats, time, useFormats, isoHere, type HourCycle } from './formats.svelte';

const words = (s: string) => s.replace(/[\u202f\u00a0]/g, ' ');
const set = (locale: string, timeZone: string, hourCycle: HourCycle) => useFormats({ locale, timeZone, hourCycle, firstDay: 1 });

afterEach(() => useFormats(resolveFormats()));

describe('the window\'s formats', () => {
  it.each(vectors.cases)('shared vector: $name', (c) => {
    set(c.locale, c.timeZone, c.hourCycle as HourCycle);
    expect(words(time(Date.parse(c.at)))).toBe(c.time);
    expect(words(clock(Date.parse(c.at), Date.parse(c.now)))).toBe(c.clock);
  });

  const at = Date.parse('2026-12-21T19:55:00Z');

  it('says the whole date and the zone on hover', () => {
    set('en-GB', 'America/Chicago', 'h23');
    expect(words(full(at))).toMatch(/Mon,? 21 Dec 2026.*13:55.*(CST|GMT-6)/);
  });

  it('says nothing for a moment no date can hold', () => {
    expect(full(9e15)).toBe('');
    expect(time(NaN)).toBe('');
  });

  it('writes no minus before a zero', () => {
    set('en-US', 'UTC', 'h23');
    expect([upTo(-0.001, 2), count(-0.4, 0), upTo(-0.04, 1), upTo(-0.05, 1), upTo(-1.25, 2)]).toEqual(['0', '0', '0', '-0.1', '-1.25']);
  });

  it.each(['Asia/Kolkata', 'America/Chicago', 'Pacific/Chatham', 'UTC'])('keeps the hour of a clock that names no zone, for a reader in %s', (zone) => {
    set('en-US', zone, 'h23');
    for (const text of ['2026-03-08T09:30:15', '2026-07-01T00:00:00', '2026-11-01T23:59:59']) {
      expect(time(wallClock(text), true)).toBe(text.slice(11));
      expect(day(wallClock(text))).toBe(`${Number(text.slice(5, 7))}/${Number(text.slice(8, 10))}/2026`);
    }
    expect(wallClock('no time')).toBeNaN();
  });

  it('knows how far the clock is ahead of UTC on that day, and names the day', () => {
    set('en-US', 'America/Chicago', 'h23');
    expect(aheadOfUtc(Date.UTC(2026, 0, 15))).toBe(-6 * 3_600_000);
    expect(aheadOfUtc(Date.UTC(2026, 6, 15))).toBe(-5 * 3_600_000);
    expect(weekday(Date.UTC(2026, 2, 11, 3))).toBe('Tue');
  });

  it.each(['Pacific/Kiritimati', 'America/Los_Angeles', 'UTC'])('names a counted day in the reader\'s form, the same day in %s', (zone) => {
    set('en-US', zone, 'h12');
    expect(calendarDay('2026-12-18')).toBe('Dec 18, 2026');
    set('de-DE', zone, 'h23');
    expect(calendarDay('2026-12-18')).toBe('18. Dez. 2026');
    expect(calendarDay('total')).toBe('total');
  });

  it('writes the digits of the locale', () => {
    set('ar-EG', 'Africa/Cairo', 'h23');
    expect(day(at)).toMatch(/[\u0660-\u0669]/);
  });

  it('leaves out a choice this browser does not know', () => {
    const system = resolveFormats();
    expect(resolveFormats({ locale: 'not a tag', timeZone: 'Mars/Base' })).toEqual(system);
    expect(resolveFormats({ locale: 'de-DE' }).hourCycle).toBe('h23');
    expect(isLocale('x')).toBe(false);
    expect(isTimeZone('+05:30')).toBe(false);
  });

  it('reports a typed zone by the name a host knows', () => {
    expect(resolveFormats({ timeZone: 'US/Eastern' }).timeZone).toBe('America/New_York');
    expect(resolveFormats({ timeZone: 'europe/paris' }).timeZone).toBe('Europe/Paris');
  });

  it('looks at the system again when the page is shown, until stopped', () => {
    const page = Object.assign(new EventTarget(), { visibilityState: 'visible' });
    vi.stubGlobal('document', page);
    vi.stubGlobal('window', new EventTarget());
    try {
      const system = resolveFormats();
      const elsewhere = { ...system, timeZone: 'Pacific/Chatham' };
      const stop = followSystem();
      useFormats(elsewhere);
      page.visibilityState = 'hidden';
      page.dispatchEvent(new Event('visibilitychange'));
      expect(viewerFormats()).toEqual(elsewhere);
      page.visibilityState = 'visible';
      page.dispatchEvent(new Event('visibilitychange'));
      expect(viewerFormats()).toEqual(system);
      stop();
      useFormats(elsewhere);
      page.dispatchEvent(new Event('visibilitychange'));
      expect(viewerFormats()).toEqual(elsewhere);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('writes a moment for a host with the reader\'s distance from UTC', () => {
    const at = Date.parse('2026-12-31T18:30:00Z');
    set('en-US', 'Asia/Kolkata', 'h23');
    expect(isoHere(at)).toBe('2027-01-01T00:00:00.000+05:30');
    set('en-US', 'America/New_York', 'h23');
    expect(isoHere(at)).toBe('2026-12-31T13:30:00.000-05:00');
  });
});
