import { describe, it, expect } from 'vitest';
import { formatAge, readWhy, whyAgeAlarming, whyText, type ActivityWhy } from './activity-why';

/**
 * The window only formats the daemon's why-line (ActivityWhy.cs decides it): the same age buckets as the daemon's
 * AgeText, the same text, and amber past the daemon's threshold — never one of its own.
 */
const NOW = Date.parse('2026-12-19T10:00:00Z');

describe('formatAge', () => {
  it.each([
    [0, 'now'], [9_999, 'now'], [10_000, '10s'], [49_000, '40s'], [60_000, '1m'], [3_599_000, '59m'],
    [3_600_000, '1h'], [3_600_000 + 5 * 60_000 + 59_000, '1h 5m'], [3_600_000 + 9 * 60_000, '1h 5m'], [9_000_000, '2h 30m']
  ])('%i ms reads %s', (ms, text) => {
    expect(formatAge(ms)).toBe(text);
  });

  it('never goes negative', () => {
    expect(formatAge(-5_000)).toBe('now');
  });
});

describe('whyText', () => {
  it('a working agent waiting on queued runs', () => {
    const why: ActivityWhy = {
      level: 'waiting', rank: 2, headline: 'Working', ageStyle: 'trailing', ageFrom: NOW - 3 * 60_000,
      detail: 'waiting on 2 fleet runs queued on build-a (memory full, #4 in line)'
    };
    expect(whyText(why, NOW)).toBe('Working · waiting on 2 fleet runs queued on build-a (memory full, #4 in line) · last activity 3m ago');
  });

  it('waiting on the user', () => {
    expect(whyText({ level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'permission prompt' }, NOW))
      .toBe('Waiting on you · permission prompt');
  });

  it('subagents running, active now', () => {
    expect(whyText({ level: 'working', rank: 3, headline: 'Working', detail: '2 subagents running', ageStyle: 'trailing', ageFrom: NOW - 2_000 }, NOW))
      .toBe('Working · 2 subagents running · active now');
  });

  it('quiet: the age follows the headline', () => {
    const why: ActivityWhy = {
      level: 'stuck', rank: 1, headline: 'Quiet', ageStyle: 'headline', ageFrom: NOW - 12 * 60_000, quietAfterMs: 0,
      detail: 'no tools running, no busy processes, nothing queued, so it may be stuck'
    };
    expect(whyText(why, NOW)).toBe('Quiet 12m · no tools running, no busy processes, nothing queued, so it may be stuck');
  });
});

describe('whyAgeAlarming', () => {
  it('turns amber only past the daemon\'s threshold', () => {
    const why: ActivityWhy = { level: 'working', rank: 3, headline: 'Working', ageStyle: 'trailing', ageFrom: NOW - 19_000, quietAfterMs: 20_000 };
    expect(whyAgeAlarming(why, NOW)).toBe(false);
    expect(whyAgeAlarming(why, NOW + 1_000)).toBe(true);
  });

  it('never without a threshold, however old', () => {
    expect(whyAgeAlarming({ level: 'waiting', rank: 2, headline: 'Working', ageFrom: NOW - 3_600_000 }, NOW)).toBe(false);
  });

  it('always when the daemon says it may be stuck', () => {
    expect(whyAgeAlarming({ level: 'stuck', rank: 1, headline: 'Quiet' }, NOW)).toBe(true);
  });
});

describe('readWhy', () => {
  it('reads the daemon\'s shape and drops what is not one', () => {
    expect(readWhy({ level: 'working', rank: 3, headline: 'Working', ageStyle: 'trailing', ageFrom: 5, quietAfterMs: 20000, text: 'x' }))
      .toEqual({ level: 'working', rank: 3, headline: 'Working', ageStyle: 'trailing', ageFrom: 5, quietAfterMs: 20000 });
    expect(readWhy({ level: 'bogus', headline: 'x' })).toBeUndefined();
    expect(readWhy({ level: 'idle' })).toBeUndefined();
    expect(readWhy(null)).toBeUndefined();
  });
});

describe('active', () => {
  it('reads "now" and "active now" with no time sent, and never alarms', () => {
    const why: ActivityWhy = { level: 'working', rank: 3, headline: 'Working', detail: '2 subagents running', ageStyle: 'active' };
    expect(whyText(why, NOW)).toBe('Working · 2 subagents running · active now');
    expect(whyAgeAlarming(why, NOW + 3_600_000)).toBe(false);
    expect(readWhy(why)?.ageStyle).toBe('active');
  });
});

describe('estimates', () => {
  it('words the daemon\'s estimate at now, and drops a spent one', async () => {
    const { estimateText } = await import('./activity-why');
    expect(estimateText({ kind: 'starts', at: NOW + 15 * 60_000 }, NOW)).toBe('next run starts in ~15m');
    expect(estimateText({ kind: 'ends', at: NOW + 6 * 60_000 }, NOW)).toBe('runs done in ~6m');
    expect(estimateText({ kind: 'ends', at: NOW + 3_000 }, NOW)).toBe('runs done in a moment');
    expect(estimateText({ kind: 'ends', at: NOW - 1 }, NOW)).toBeUndefined();
    expect(estimateText(undefined, NOW)).toBeUndefined();
  });

  it('puts it in the line before the age', () => {
    const why: ActivityWhy = {
      level: 'waiting', rank: 2, headline: 'Working', detail: 'waiting on 1 fleet run queued on build-a (#4 in line)',
      ageStyle: 'trailing', ageFrom: NOW - 60_000, estimate: { kind: 'starts', at: NOW + 15 * 60_000, basis: 'p90 of 32 runs' }
    };
    expect(whyText(why, NOW)).toBe('Working · waiting on 1 fleet run queued on build-a (#4 in line) · next run starts in ~15m · last activity 1m ago');
    expect(readWhy({ ...why, estimate: { kind: 'starts', at: NOW + 1, basis: 'p90 of 32 runs' } })?.estimate).toEqual({ kind: 'starts', at: NOW + 1, basis: 'p90 of 32 runs' });
    expect(readWhy({ ...why, estimate: { kind: 'soon', at: 5 } })?.estimate).toBeUndefined();
  });
});
