import { beforeEach, describe, expect, it } from 'vitest';
import { useFormats, viewerFormats } from './formats.svelte';
import { fieldMoment, fieldTime, pickRefused, snoozeChoices } from './snooze-choices';

const system = viewerFormats();
const inZone = (timeZone: string) => useFormats({ ...system, locale: 'en-US', hourCycle: 'h12', timeZone });
const at = (iso: string) => Date.parse(iso);
const offered = (now: string) => snoozeChoices(at(now)).map((c) => [c.id, c.label, new Date(c.at).toISOString()]);

describe('snooze choices', () => {
  beforeEach(() => inZone('America/Chicago'));

  it('are times on the reader\'s own clock', () => {
    // 1:30 PM in Chicago.
    expect(offered('2026-12-24T19:30:00Z')).toEqual([
      ['hour', '1 hour', '2026-12-24T20:30:00.000Z'],
      ['evening', 'This evening', '2026-12-25T00:00:00.000Z'],
      ['morning', 'Tomorrow morning', '2026-12-25T15:00:00.000Z']
    ]);
    inZone('Asia/Kolkata');
    expect(offered('2026-12-24T19:30:00Z').slice(1)).toEqual([
      ['morning', 'This morning', '2026-12-25T03:30:00.000Z'],
      ['evening', 'This evening', '2026-12-25T12:30:00.000Z']
    ]);
  });

  it('leave out an evening that is here, and call the coming morning by its day', () => {
    expect(offered('2026-12-24T23:45:00Z').map((c) => c[0])).toEqual(['hour', 'morning']);
    // 11 PM, then 2 AM.
    expect(offered('2026-12-25T05:00:00Z').at(-1)).toEqual(['morning', 'Tomorrow morning', '2026-12-25T15:00:00.000Z']);
    expect(offered('2026-12-25T08:00:00Z').at(1)).toEqual(['morning', 'This morning', '2026-12-25T15:00:00.000Z']);
  });

  it('keep the hour over a change of the clocks', () => {
    // Saturday noon; the clocks go forward that night.
    expect(offered('2027-03-13T18:00:00Z').at(-1)?.[2]).toBe('2027-03-14T14:00:00.000Z');
  });

  it('a picked time is read on the same clock, and a past or far one refused', () => {
    const now = at('2026-12-24T19:30:00Z');
    expect(fieldTime(now)).toBe('2026-12-24T13:30');
    expect(fieldMoment('2026-12-24T18:15')).toBe(at('2026-12-25T00:15:00Z'));
    expect(fieldMoment('')).toBeNaN();
    expect(pickRefused(NaN, now)).toBeNull();
    expect(pickRefused(now + 60_000, now)).toBeNull();
    expect(pickRefused(now, now)).toContain('passed');
    expect(pickRefused(at('2028-01-01T00:00:00Z'), now)).toContain('year');
  });
});
