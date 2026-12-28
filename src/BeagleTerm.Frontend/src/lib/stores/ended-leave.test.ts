import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DesktopProcess } from '$lib/types/desktop';
import { createEndedLeave, SEEN_MS } from './ended-leave';

const proc = (id: string, p: Partial<DesktopProcess> = {}) =>
  ({ id, type: 'pty', name: id, command: id, state: 'running', startedAt: '', ...p }) as DesktopProcess;

describe('ended programs leave the lists by themselves', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  function setup(processes: DesktopProcess[]) {
    const state = { processes, onScreen: new Set<string>(), watched: true };
    const gone: string[] = [];
    const leave = createEndedLeave({
      desktops: () => [{ id: 'd', processes: state.processes }],
      onScreen: (_d, id) => state.onScreen.has(id),
      watched: () => state.watched,
      dismiss: (_d, id) => { gone.push(id); state.processes = state.processes.filter((p) => p.id !== id); }
    });
    return { state, gone, leave };
  }

  it('one that ended well goes at once; what runs stays', () => {
    const { gone, leave } = setup([proc('ok', { state: 'exited', exitCode: 0 }), proc('up')]);
    leave.sync();
    vi.advanceTimersByTime(1);
    expect(gone).toEqual(['ok']);
  });

  it('one ended on request goes at once, one the system killed stays to be seen', () => {
    const { gone, leave } = setup([
      proc('asked', { state: 'exited', exitCode: 129, exitOutcome: { outcome: 'cancelled', cancelledBy: 'owner', alerts: false } }),
      proc('killed', { state: 'exited', exitCode: 137, exitOutcome: { outcome: 'infra-failed', cause: 'killed-sigkill', alerts: true } })
    ]);
    leave.sync();
    vi.advanceTimersByTime(1);
    expect(gone).toEqual(['asked']);
  });

  it('one whose exit code nobody reported is not taken for a success', () => {
    const { gone, leave } = setup([proc('unknown', { state: 'exited' })]);
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS - 1);
    expect(gone).toEqual([]);
    vi.advanceTimersByTime(1);
    expect(gone).toEqual(['unknown']);
  });

  it('one that failed goes once it has been seen', () => {
    const { gone, leave } = setup([proc('bad', { state: 'exited', exitCode: 1 })]);
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS - 1);
    leave.sync();
    expect(gone).toEqual([]);
    vi.advanceTimersByTime(1);
    expect(gone).toEqual(['bad']);
  });

  it('one that failed while the user is away waits for them, however long', () => {
    const { state, gone, leave } = setup([proc('bad', { state: 'exited', exitCode: 1 })]);
    state.watched = false;
    leave.sync();
    vi.advanceTimersByTime(3_600_000);
    expect(gone).toEqual([]);
    state.watched = true;
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS - 1);
    // Looked away before it was seen: it starts over.
    state.watched = false;
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS);
    expect(gone).toEqual([]);
    state.watched = true;
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS);
    expect(gone).toEqual(['bad']);
  });

  it('the pane on screen is left alone until it is not, and one restarted in time is kept', () => {
    const { state, gone, leave } = setup([proc('front', { state: 'exited', exitCode: 0 }), proc('again', { state: 'exited', exitCode: 1 })]);
    state.onScreen.add('front');
    leave.sync();
    state.processes = state.processes.map((p) => (p.id === 'again' ? proc('again') : p));
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS * 2);
    expect(gone).toEqual([]);
    state.onScreen.clear();
    leave.sync();
    vi.advanceTimersByTime(1);
    expect(gone).toEqual(['front']);
  });

  it('a chat or a shell is never taken off for having ended', () => {
    const { gone, leave } = setup([proc('chat', { type: 'agent', state: 'exited' }), proc('ps', { type: 'powershell', state: 'exited' })]);
    leave.sync();
    vi.advanceTimersByTime(SEEN_MS);
    expect(gone).toEqual([]);
  });
});
