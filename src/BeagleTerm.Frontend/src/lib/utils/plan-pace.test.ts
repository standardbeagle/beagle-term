import { describe, expect, it } from 'vitest';
import { HOUR, NOW, SECOND, host, scenes } from '$lib/components/plan/plan-fixtures';
import type { OverviewResult } from '$lib/types/project-plan';
import { CALM, nextPace, readingOf } from './plan-pace';

/** The waits after answers that say how many are still being read. */
const waits = (...answers: Array<Record<string, number>>) => {
  let pace = CALM;
  return answers.map((a) => (pace = nextPace(pace, a, 3, 15)).waitMs);
};

describe('asking again while a host reads', () => {
  it('is quick while the number goes down, and over when nothing is read', () => {
    expect(waits({ a: 5 }, { a: 3 }, { a: 1 }, {})).toEqual([3, 3, 3, 0]);
  });
  it('slows down to the poll where the number stays, or only goes up and down', () => {
    expect(waits({ a: 5 }, { a: 5 }, { a: 5 }, { a: 5 }, { a: 5 })).toEqual([3, 6, 12, 15, 15]);
    expect(waits({ a: 5 }, { a: 4 }, { a: 5 }, { a: 4 }, { a: 5 })).toEqual([3, 3, 6, 12, 15]);
  });
  it('is quick again when one more is read, whatever another host does', () => {
    expect(waits({ a: 5 }, { a: 5 }, { a: 5 }, { a: 4 })).toEqual([3, 6, 12, 3]);
    expect(waits({ a: 1 }, { a: 1 }, { a: 1, b: 40 }, { a: 1, b: 38 })).toEqual([3, 6, 3, 3]);
  });
  it('leaves out who is silent, done or held back', () => {
    const o = scenes.firstRead().overview[0].result!;
    expect(readingOf([host(o)])).toEqual({ 'local daemon-a': 3 });
    expect(readingOf([host({ ...o, reading: 0 }), host(o, { hostKey: SECOND, error: 'gone' }), host<OverviewResult>(null)])).toEqual({});
    const held = { state: 'rate-limited', text: null, readAt: NOW - HOUR, resumesAt: null };
    expect(readingOf([host({ ...o, projects: o.projects.map((p, i) => (i === 0 ? { ...p, github: held } : p)) })])).toEqual({});
  });
});
