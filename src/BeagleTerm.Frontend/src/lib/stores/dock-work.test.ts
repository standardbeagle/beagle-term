import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { sent } = vi.hoisted(() => ({ sent: vi.fn() }));
vi.mock('./background-commands.svelte', () => ({ backgroundCommands: { markSeen: (ref: string) => sent('command', ref) } }));
vi.mock('./background-jobs.svelte', () => ({ backgroundJobs: { markSeen: (ref: string) => sent('job', ref) } }));
import { dockWork, WORK_SETTLE_MS } from './dock-work.svelte';
import { SEEN_MS } from './ended-leave';
import type { WorkEntry } from './work-items.svelte';

const entry = (id: string, item: Partial<WorkEntry['item']> = {}): WorkEntry => ({
  source: 'command', command: {} as never,
  item: { id, source: 'command', ref: id, running: true, failed: false, seen: false, endedAt: null, ...item } as WorkEntry['item']
});
const failed = (id: string, item: Partial<WorkEntry['item']> = {}) => entry(id, { running: false, failed: true, endedAt: 1, ...item });
const ended = (id: string, endedAt = 1) => entry(id, { running: false, endedAt });
const ids = (es: WorkEntry[]) => es.map((e) => e.item.id);

/** Notes the work, lets it settle, and draws it for someone who is, or is not, looking. */
function show(entries: WorkEntry[], watched: boolean, open: string | null = null) {
  dockWork.note(entries);
  vi.advanceTimersByTime(WORK_SETTLE_MS);
  dockWork.note(entries);
  dockWork.look({ drawn: new Set(ids(dockWork.drawn(entries))), open, watched });
}

beforeEach(() => { vi.useFakeTimers(); sent.mockClear(); dockWork.reset(); });
afterEach(() => { dockWork.reset(); vi.useRealTimers(); });

describe('dockWork', () => {
  it('draws work once it has stayed, never a terminal that was background for a moment', () => {
    const work = [entry('a')];
    dockWork.note(work);
    vi.advanceTimersByTime(WORK_SETTLE_MS - 1);
    expect(dockWork.drawn(work)).toEqual([]);
    dockWork.note([]);
    dockWork.note(work);
    vi.advanceTimersByTime(WORK_SETTLE_MS - 1);
    expect(dockWork.drawn(work)).toEqual([]);
    vi.advanceTimersByTime(1);
    expect(ids(dockWork.drawn(work))).toEqual(['a']);
  });

  it('work that ended well goes at once and is listed as finished, the latest first', () => {
    show([entry('a'), entry('b')], true);
    const now = [ended('a', 5), ended('b', 9)];
    dockWork.note(now);
    expect(dockWork.drawn(now)).toEqual([]);
    expect(ids(dockWork.finished(now))).toEqual(['b', 'a']);
  });

  it('work that failed stays while nobody looks, and goes once it was in front of the user long enough', () => {
    const now = [failed('a')];
    show(now, false);
    vi.advanceTimersByTime(SEEN_MS * 10);
    expect(ids(dockWork.drawn(now))).toEqual(['a']);
    expect(sent).not.toHaveBeenCalled();
    dockWork.look({ drawn: new Set(['a']), open: null, watched: true });
    vi.advanceTimersByTime(SEEN_MS);
    expect(sent.mock.calls).toEqual([['command', 'a']]);
  });

  it('a failure its record says was seen is never drawn, only listed as finished', () => {
    const now = [failed('a', { seen: true }), failed('b')];
    show(now, true);
    expect(ids(dockWork.drawn(now))).toEqual(['b']);
    expect(ids(dockWork.finished(now))).toEqual(['a']);
    vi.advanceTimersByTime(SEEN_MS);
    expect(sent.mock.calls).toEqual([['command', 'b']]);
  });

  it('a failed item in a column that is not drawn was not seen', () => {
    const now = [failed('a')];
    show(now, false);
    dockWork.look({ drawn: new Set(), open: null, watched: true });
    vi.advanceTimersByTime(SEEN_MS * 10);
    expect(ids(dockWork.drawn(now))).toEqual(['a']);
  });

  it('it stays while its output is open, however long the user reads', () => {
    const now = [failed('a')];
    show(now, true, 'a');
    vi.advanceTimersByTime(SEEN_MS * 10);
    expect(ids(dockWork.drawn(now))).toEqual(['a']);
    expect(sent).not.toHaveBeenCalled();
  });

  it('seen is told to whoever holds the record', () => {
    dockWork.markSeen(failed('a').item);
    dockWork.markSeen(failed('j', { source: 'job' }).item);
    expect(sent.mock.calls).toEqual([['command', 'a'], ['job', 'j']]);
  });
});
