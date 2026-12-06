import { describe, it, expect } from 'vitest';
import {
  checkRunLine, fleetRunLine, selectRunLines, MAX_FINISHED_RUN_LINES, MAX_RUN_LINES, PASSED_RUN_LINE_MS, type RunLine
} from './project-runs';
import { parseCheckRun } from './checks';
import type { FleetAllocation } from '$lib/types/fleet';

const now = Date.parse('2026-12-06T12:00:00Z');
const min = 60_000;

function line(id: string, over: Partial<RunLine> = {}): RunLine {
  return {
    id, source: 'check', kind: 'test', name: id, state: 'passed', detail: 'passed',
    startedAt: now - 10 * min, endedAt: now - 9 * min, open: { to: 'fleet', host: 'h' }, ...over
  };
}

const ids = (r: { lines: RunLine[] }) => r.lines.map((l) => l.id);

describe('selectRunLines (§6.6)', () => {
  it('shows every running run, then at most three finished ones, newest first', () => {
    const runs = [
      line('r1', { state: 'running', startedAt: now - 2 * min }),
      line('r2', { state: 'waiting', startedAt: now - min }),
      line('p1', { startedAt: now - 50 * min }),
      line('p2', { startedAt: now - 40 * min }),
      line('p3', { startedAt: now - 30 * min }),
      line('p4', { startedAt: now - 20 * min })
    ];
    const got = selectRunLines(runs, now);
    expect(ids(got)).toEqual(['r2', 'r1', 'p4', 'p3', 'p2']);
    expect(got.lines.filter((l) => l.state === 'passed')).toHaveLength(MAX_FINISHED_RUN_LINES);
  });

  it('a failure stays, ahead of newer passes of other tools, until a newer run of the same kind and name', () => {
    const failed = line('vitest-1', { name: 'vitest', state: 'failed', detail: '2 failed', startedAt: now - 5 * 60 * min });
    const others = ['a', 'b', 'c'].map((n, i) => line(n, { startedAt: now - (i + 1) * min }));
    expect(ids(selectRunLines([failed, ...others], now))).toEqual(['vitest-1', 'a', 'b']);
    // Superseded by a newer vitest that passed: the failure goes, the pass takes its place.
    const passed = line('vitest-2', { name: 'vitest', startedAt: now - 30 * min });
    expect(ids(selectRunLines([failed, passed], now))).toEqual(['vitest-2']);
    // Superseded by one still running: running is the news.
    const running = line('vitest-3', { name: 'vitest', state: 'running', startedAt: now - min });
    expect(ids(selectRunLines([failed, running], now))).toEqual(['vitest-3']);
    // Same name, other kind, is another series: both stay.
    const build = line('vitest-b', { name: 'vitest', kind: 'build', startedAt: now - min });
    expect(ids(selectRunLines([failed, build], now))).toEqual(['vitest-1', 'vitest-b']);
  });

  it('several failures are all kept even past the finished bound, inside the overall cap, and the rest is counted', () => {
    const failures = Array.from({ length: 5 }, (_, i) => line(`f${i}`, { state: 'failed', startedAt: now - (i + 1) * min }));
    const running = Array.from({ length: 3 }, (_, i) => line(`r${i}`, { state: 'running', startedAt: now - i * 1000 }));
    const got = selectRunLines([...failures, ...running, line('p', { startedAt: now })], now);
    expect(got.lines).toHaveLength(MAX_RUN_LINES);
    expect(ids(got)).toEqual(['r0', 'r1', 'r2', 'f0', 'f1', 'f2']);
    expect(got.more).toBe(2);
  });

  it('a pass older than a day is dropped; a failure is not', () => {
    const old = now - PASSED_RUN_LINE_MS - min;
    const got = selectRunLines([
      line('p', { startedAt: old - min, endedAt: old }),
      line('f', { state: 'failed', startedAt: old - min, endedAt: old })
    ], now);
    expect(ids(got)).toEqual(['f']);
  });

  it('only the newest finished run of a series is shown', () => {
    expect(ids(selectRunLines([
      line('old', { name: 'tsc', kind: 'build', startedAt: now - 20 * min }),
      line('new', { name: 'tsc', kind: 'build', startedAt: now - 10 * min })
    ], now))).toEqual(['new']);
  });
});

describe('the sources', () => {
  it('a check run is a line that opens its checks: kind, tool, counts', () => {
    const run = parseCheckRun({
      id: 'c1', kind: 'test', tool: 'vitest', state: 'failed', startedAt: '2026-12-06T11:50:00Z', endedAt: '2026-12-06T11:55:00Z',
      cwd: '/w/app', counts: { failed: 2, passed: 10 }
    })!;
    const l = checkRunLine(run)!;
    expect(l).toMatchObject({ id: 'check:c1', source: 'check', kind: 'test', name: 'vitest', state: 'failed', detail: '2 failed · 10 passed' });
    expect(l.open).toEqual({ to: 'check', run });
    expect(l.endedAt).toBe(Date.parse('2026-12-06T11:55:00Z'));
    expect(checkRunLine(parseCheckRun({ id: 'c2', kind: 'build', tool: 'tsc', state: 'running', startedAt: '2026-12-06T11:59:00Z' })!)!.detail)
      .toBe('running');
  });

  it('a fleet run is a line only when it is a build, test or CI run that names its repository', () => {
    const a = (over: Partial<FleetAllocation>): FleetAllocation =>
      ({ id: 'a1', machine: 'build3', kind: 'test', state: 'running', name: 'proj-info', group: 'test', repo: 'beagle-term', admittedAt: now / 1000, ...over });
    expect(fleetRunLine(a({}), 'build3')).toMatchObject({
      id: 'fleet:a1', source: 'fleet', kind: 'test', name: 'proj-info', state: 'running', repoName: 'beagle-term',
      startedAt: now, open: { to: 'fleet', host: 'build3' }
    });
    expect(fleetRunLine(a({ state: 'waiting', queuedAt: now, group: 'ci' }), 'h')).toMatchObject({ state: 'waiting', kind: 'ci' });
    expect(fleetRunLine(a({ group: 'other' }), 'h')).toBeNull();
    expect(fleetRunLine(a({ group: undefined }), 'h')).toBeNull();
    expect(fleetRunLine(a({ repo: undefined }), 'h')).toBeNull();
  });
});
