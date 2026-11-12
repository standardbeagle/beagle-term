import { describe, it, expect, vi, beforeEach } from 'vitest';
import { createProcessAttention, MIN_TURN_MS, type DaemonProcessLocation } from './process-attention';
import type { ProcessActivity, ProcessActivityListener } from './process-activity.svelte';

let listener: ProcessActivityListener;
let clock = 0;
const request = vi.fn();
const clear = vi.fn();
const where = new Map<string, DaemonProcessLocation>();

function make() {
  const watcher = createProcessAttention({
    locate: (id) => where.get(id),
    request,
    clear,
    subscribe: (l) => {
      listener = l;
      return () => { listener = {}; };
    },
    now: () => clock
  });
  watcher.start();
  return watcher;
}

const act = (id: string, a: ProcessActivity | undefined) => listener.activity?.(id, a);

beforeEach(() => {
  request.mockClear();
  clear.mockClear();
  where.clear();
  clock = 0;
  // `claude` typed at the command bar: a block's live terminal on Desktop 2.
  where.set('dp-1', { desktopId: 'd2', desktopName: 'Desktop 2', label: 'claude' });
});

describe('process attention (a command-bar claude, a tile, a docked card alike)', () => {
  it('raises a durable "waiting" on the desktop showing a terminal that asks a question', () => {
    make();
    act('dp-1', { state: 'needs-input', evidence: 'Do you want to proceed?' });
    expect(request).toHaveBeenCalledExactlyOnceWith('d2', 'process:dp-1', 'Do you want to proceed?',
      // The origin is what lets the drawer entry this records go to the terminal, not just the tab.
      { desktopName: 'Desktop 2', kind: 'needs-input', origin: { daemonProcessId: 'dp-1' } });
  });

  it('does not re-raise a question it already raised', () => {
    make();
    act('dp-1', { state: 'needs-input' });
    act('dp-1', { state: 'needs-input' });
    expect(request).toHaveBeenCalledTimes(1);
    expect(request.mock.calls[0][2]).toBe('claude is waiting for you');
  });

  it('clears the question when it is answered, or when the process goes', () => {
    make();
    act('dp-1', { state: 'needs-input' });
    act('dp-1', { state: 'working' });
    expect(clear).toHaveBeenCalledExactlyOnceWith('d2', 'process:dp-1');

    act('dp-1', { state: 'needs-input' });
    act('dp-1', undefined); // exited
    expect(clear).toHaveBeenCalledTimes(2);
  });

  it('clears where it raised, even if the terminal has since moved', () => {
    make();
    act('dp-1', { state: 'needs-input' });
    where.set('dp-1', { desktopId: 'd3', label: 'claude' });
    act('dp-1', { state: 'idle' });
    expect(clear).toHaveBeenCalledWith('d2', 'process:dp-1');
  });

  it('says a turn finished, non-durably, after a real stretch of work', () => {
    make();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS;
    act('dp-1', { state: 'working' });
    act('dp-1', { state: 'idle' });
    expect(request).toHaveBeenCalledExactlyOnceWith('d2', 'process-done:dp-1', 'claude finished',
      { desktopName: 'Desktop 2', durable: false, kind: 'finished', origin: { daemonProcessId: 'dp-1' } });
  });

  it('says nothing for a short burst (the echo of typing)', () => {
    make();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS - 1;
    act('dp-1', { state: 'idle' });
    act('dp-1', { state: 'idle' });
    expect(request).not.toHaveBeenCalled();
  });

  it('says nothing for an idle it never saw working', () => {
    make();
    act('dp-1', { state: 'idle' });
    expect(request).not.toHaveBeenCalled();
  });

  it('relays a program notification non-durably', () => {
    make();
    listener.notify?.('dp-1', { seq: 1, title: 'Build', body: 'Finished' });
    expect(request).toHaveBeenCalledExactlyOnceWith('d2', 'process-notify:dp-1', 'Build: Finished',
      { desktopName: 'Desktop 2', durable: false, kind: 'notice' });
  });

  it('stays quiet for a process no open desktop shows', () => {
    make();
    act('elsewhere', { state: 'needs-input' });
    listener.notify?.('elsewhere', { seq: 1, title: '', body: 'x' });
    expect(request).not.toHaveBeenCalled();
  });

  it('puts every raised light down when stopped', () => {
    const watcher = make();
    act('dp-1', { state: 'needs-input' });
    watcher.stop();
    expect(clear).toHaveBeenCalledExactlyOnceWith('d2', 'process:dp-1');
  });
});
