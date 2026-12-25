import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { resolveFormats, useFormats } from './formats.svelte';
import { accountLane, axisMarks, labelledMarks, maintenanceLane, pieceLane, placedBars, plannedLane, runLane } from './plan-time';
import { WEEK_RUNS_OUT, DAY, HOUR, MIN, NOW, account, finish, piece, planned, range, run, stage } from '$lib/components/plan/plan-fixtures';

const zone = (timeZone: string) => useFormats({ locale: 'en-GB', timeZone, hourCycle: 'h23', firstDay: 1 });
beforeEach(() => zone('UTC'));
afterEach(() => useFormats(resolveFormats()));
const axis = { now: NOW, spanMs: 12 * HOUR };
const kinds = (l: { bars: Array<{ kind: string }> }) => l.bars.map((b) => b.kind);

describe('the axis', () => {
  it('marks round hours of the reader\'s clock and names the day at midnight', () => {
    expect(axisMarks(axis).map((m) => m.label)).toEqual(['18:00', '21:00', 'Thu', '03:00']);
    zone('Asia/Kolkata');
    expect(axisMarks(axis).map((m) => m.label)).toEqual(['21:00', 'Thu', '03:00', '06:00']);
    expect(axisMarks({ now: NOW, spanMs: 3 * DAY }).filter((m) => m.midnight).map((m) => m.label)).toEqual(['Thu', 'Fri', 'Sat']);
  });

  it('stays on round hours over a change to summer time', () => {
    zone('Europe/Berlin');
    const now = Date.UTC(2026, 2, 28, 20);
    expect(axisMarks({ now, spanMs: DAY }).map((m) => m.label)).toEqual(['Sun', '06:00', '12:00', '18:00']);
  });

  it('labels only the marks that have room', () => {
    const marks = axisMarks(axis);
    expect(labelledMarks(marks, 24, 10).map((m) => m.label)).toEqual(['21:00', 'Thu']);
    expect(labelledMarks(marks, 24, 40).map((m) => m.label)).toEqual(['21:00']);
  });

  it('cuts a bar at the edge and says that it goes on', () => {
    const [a, b] = placedBars([
      { kind: 'running', from: NOW - HOUR, to: NOW + 6 * HOUR, label: '' }, { kind: 'planned', from: NOW + 6 * HOUR, to: NOW + DAY, label: '' }, { kind: 'planned', from: NOW + DAY, to: NOW + 2 * DAY, label: '' }
    ], axis);
    expect(a).toMatchObject({ left: 0, width: 50, goesOn: false });
    expect(b).toMatchObject({ left: 50, width: 50, goesOn: true });
  });
});

describe('what is drawn', () => {
  it('a piece: under way with how long it could take, or waiting, or nothing at all', () => {
    expect(kinds(pieceLane(piece('a', 'A', { stage: stage('checks', 'checks-running'), finish: finish() }), axis))).toEqual(['running', 'could']);
    expect(kinds(pieceLane(piece('a', 'A', { stage: stage('checks', 'passed'), finish: finish() }), axis))).toEqual(['planned', 'could']);
    expect(kinds(pieceLane(piece('a', 'A', { stage: stage('branch', 'waits-for-user') }), axis))).toEqual(['you']);
    expect(pieceLane(piece('a', 'A', { stage: stage('branch', 'working') }), axis)).toEqual({ bars: [], note: { text: 'running, end not known', at: NOW } });
    expect(pieceLane(piece('a', 'A', { stage: stage('checks', 'conflicts', { unattended: true }), finish: finish() }), axis)).toEqual({ bars: [], note: null });
    expect(pieceLane(piece('a', 'A', { stage: stage('checks', 'stalled'), finish: finish() }), axis)).toEqual({ bars: [], note: null });
  });

  it('an item in line, and where it was before a move', () => {
    expect(kinds(plannedLane(planned('a', 'A'), axis))).toEqual(['planned', 'could']);
    const moved = planned('a', 'A', { effect: 'later', was: { place: 1, starts: range(NOW, NOW + HOUR), ends: range(NOW + 2 * HOUR, NOW + 3 * HOUR) } });
    expect(kinds(plannedLane(moved, axis))).toEqual(['before', 'planned', 'could']);
    expect(plannedLane(planned('a', 'A', { ends: null }), axis).note).toEqual({ text: 'end not known', at: NOW + HOUR });
    expect(plannedLane(planned('a', 'A', { starts: range(NOW + 20 * HOUR, null), ends: range(NOW + 22 * HOUR, null) }), axis).note?.text).toBe('starts tomorrow 11:20');
  });

  it('an account: room, the time it runs out in, and empty until it refills', () => {
    const a = account('a', 'claude', 'A', { refillsAt: NOW + 8 * HOUR, emptyFrom: NOW + HOUR, emptyUntil: NOW + 3 * HOUR });
    expect(kinds(accountLane(a, axis))).toEqual(['running', 'could', 'away']);
    expect(accountLane(account('a', 'claude', 'A', { leftPct: null }), axis).note?.text).toBe('limit not known');
    expect(accountLane(account('a', 'claude', 'A', { emptyFrom: null, refillsAt: NOW - MIN }), axis).note?.text).toBe('was to refill, not read since');
    // No refill time of the limit that runs out: to the edge, and nothing is claimed.
    expect(accountLane(a, axis).bars[2]).toMatchObject({ to: NOW + 12 * HOUR, label: 'Empty, refill time not known' });
  });

  it('an account stays empty until the limit that ran out refills, not until the tightest one does', () => {
    const week = { now: NOW, spanMs: 7 * DAY };
    expect(accountLane(WEEK_RUNS_OUT, week).bars.map((b) => [b.kind, b.from, b.to])).toEqual([
      ['running', NOW, NOW + 2 * HOUR], ['could', NOW + 2 * HOUR, NOW + 5 * HOUR], ['away', NOW + 5 * HOUR, NOW + 3 * DAY]]);
    expect(accountLane(WEEK_RUNS_OUT, week).bars[2].label).toMatch(/^Empty until it refills /);
  });

  it('an account that is used up is empty, and one of unknown pace has room now', () => {
    const refillsAt = NOW + 2 * HOUR;
    expect(kinds(accountLane(account('a', 'claude', 'A', { leftPct: 0, refillsAt }), axis))).toEqual(['away']);
    expect(accountLane(account('a', 'claude', 'A', { leftPct: 0, refillsAt: null }), axis)).toEqual({ bars: [], note: { text: 'empty, refill time not known', at: NOW } });
    expect(accountLane(account('a', 'claude', 'A', { leftPct: 0, refillsAt: NOW - MIN }), axis).note?.text).toBe('was to refill, not read since');
    expect(accountLane(account('a', 'claude', 'A', { refillsAt }), axis).bars).toMatchObject([{ kind: 'running', to: refillsAt, label: expect.stringMatching(/^Has room now, refills /) }]);
  });

  it('an account with two used-up limits is empty until the later one refills', () => {
    const limit = (name: string, refillsAt: number | null, o = {}) => ({ name, leftPct: 0, refillsAt, oneModel: false as boolean | null, ...o });
    const lane = (...limits: ReturnType<typeof limit>[]) => accountLane(account('a', 'claude', 'A', { leftPct: 0, refillsAt: NOW + HOUR, limits }), axis);
    expect(lane(limit('5h', NOW + HOUR), limit('week', NOW + 2 * DAY)).bars).toMatchObject([{ kind: 'away', to: NOW + 2 * DAY }]);
    expect(lane(limit('5h', NOW + HOUR), limit('week', null)).note?.text).toBe('empty, refill time not known');
    expect(lane(limit('5h', NOW + HOUR), limit('week of one model', NOW + 2 * DAY, { oneModel: true })).bars).toMatchObject([{ to: NOW + HOUR }]);
    expect(lane(limit('5h', NOW + HOUR), limit('week', NOW + 2 * DAY, { leftPct: 5 })).bars).toMatchObject([{ to: NOW + HOUR }]);
    // An account that could not be read now does not say which limits are of one model.
    const unsaid = { oneModel: null };
    expect(lane(limit('5h', NOW + HOUR, unsaid), limit('week', NOW + 2 * DAY, unsaid), limit('some model', NOW + 3 * DAY, unsaid)).bars).toMatchObject([{ to: NOW + 2 * DAY }]);
    expect(lane(limit('day', NOW + HOUR, unsaid), limit('month', NOW + 2 * DAY, unsaid)).bars).toMatchObject([{ to: NOW + 2 * DAY }]);
  });

  it('a paused item is not drawn as running', () => {
    expect(plannedLane(planned('a', 'A', { place: null, starts: null, ends: null, unknown: 'paused' }), axis)).toEqual({ bars: [], note: { text: 'paused', at: NOW } });
  });

  it('a run, and a start that is held for it', () => {
    expect(kinds(runLane(run('r', 'Tests'), axis))).toEqual(['running']);
    expect(runLane(run('r', 'Tests', { expectedEndAt: NOW - MIN }), axis).note?.text).toBe('running, end not known');
    expect(kinds(runLane(run('r', 'Tests', { state: 'waiting', holdsPlace: true, expectedStartAt: NOW + HOUR, expectedEndAt: NOW + 2 * HOUR }), axis))).toEqual(['reserved']);
    expect(runLane(run('r', 'Kept free', { state: 'held', expectedEndAt: null }), axis).note?.text).toBe('held, end not known');
    expect(kinds(runLane(run('r', 'Kept free', { state: 'held', expectedEndAt: NOW + HOUR }), axis))).toEqual(['reserved']);
  });

  it('a machine that goes away', () => {
    expect(maintenanceLane({ maintenance: [{ from: NOW - HOUR, until: NOW + HOUR, what: null }] }, NOW).bars)
      .toEqual([{ kind: 'away', from: NOW, to: NOW + HOUR, label: 'Maintenance until 16:20' }]);
  });
});
