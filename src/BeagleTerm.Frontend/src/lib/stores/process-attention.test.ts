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
    expect(request).toHaveBeenCalledExactlyOnceWith('d2', 'process:dp-1', 'claude: Do you want to proceed?',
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

  it('puts "waiting for your next prompt" down when the agent works again (a prompt sent from any client)', () => {
    make();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS;
    act('dp-1', { state: 'idle' });
    expect(request).toHaveBeenCalledTimes(1);
    expect(clear).not.toHaveBeenCalled();
    // The phone (or another window) sent the next prompt: the daemon reports it working, and every window hears it.
    act('dp-1', { state: 'working' });
    expect(clear).toHaveBeenCalledExactlyOnceWith('d2', 'process-done:dp-1');
    act('dp-1', { state: 'working' });
    expect(clear).toHaveBeenCalledTimes(1);
  });

  it('puts "finished" down when the agent asks instead, or goes', () => {
    make();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS;
    act('dp-1', { state: 'idle' });
    act('dp-1', { state: 'needs-input' });
    expect(clear).toHaveBeenCalledWith('d2', 'process-done:dp-1');
    clear.mockClear();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS;
    act('dp-1', { state: 'idle' });
    act('dp-1', undefined);
    expect(clear).toHaveBeenCalledWith('d2', 'process-done:dp-1');
  });

  it('a cleared ask puts the light down and claims nothing finished; the next ask raises it again', () => {
    make();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS;
    // What the store makes of `needs-input` once the user cleared it (`ask-attention.ts`).
    act('dp-1', { state: 'idle', attention: { ask: 1, cleared: true, ignored: false } });
    expect(request).not.toHaveBeenCalled();
    act('dp-1', { state: 'needs-input', attention: { ask: 2, cleared: false, ignored: false } });
    expect(request).toHaveBeenCalledTimes(1);
    act('dp-1', { state: 'idle', attention: { ask: 2, cleared: true, ignored: false } });
    expect(clear).toHaveBeenCalledExactlyOnceWith('d2', 'process:dp-1');
    expect(request).toHaveBeenCalledTimes(1);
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
    expect(request).toHaveBeenCalledExactlyOnceWith('d2', 'process-notify:dp-1', 'claude: Build: Finished',
      { desktopName: 'Desktop 2', durable: false, kind: 'notice', origin: { daemonProcessId: 'dp-1' } });
  });

  it('names what the terminal is about and what it finished with, not only its command', () => {
    make();
    act('dp-1', { state: 'working', title: 'Fix the login flow' });
    clock += MIN_TURN_MS;
    act('dp-1', { state: 'idle', title: 'Fix the login flow', evidence: 'Done. All 14 tests pass.' });
    expect(request.mock.calls[0][2]).toBe('claude (Fix the login flow) finished: Done. All 14 tests pass.');

    act('dp-1', { state: 'needs-input', title: 'Fix the login flow', evidence: 'Do you want to proceed?' });
    expect(request.mock.calls[1][2]).toBe('claude (Fix the login flow): Do you want to proceed?');

    // A notification carries no title of its own: the terminal's last one is used.
    listener.notify?.('dp-1', { seq: 1, title: '', body: 'Build green' });
    expect(request.mock.calls[2][2]).toBe('claude (Fix the login flow): Build green');
  });

  it('leaves out a title that is only the program\'s own name', () => {
    make();
    act('dp-1', { state: 'needs-input', title: 'claude' });
    expect(request.mock.calls[0][2]).toBe('claude is waiting for you');
  });

  it('says nothing while background agents keep the session working past its turn', () => {
    // The daemon reports a Claude whose turn ended with agents still running as working, so the
    // one "finished" comes when the work it handed off is done, not when it handed it off.
    make();
    act('dp-1', { state: 'working' });
    clock += MIN_TURN_MS;
    act('dp-1', { state: 'working', evidence: '2 background agents running' });
    clock += 60_000;
    expect(request).not.toHaveBeenCalled();
    act('dp-1', { state: 'idle' });
    expect(request).toHaveBeenCalledTimes(1);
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

describe('ended turns for the Inbox', () => {
  const file = vi.fn();
  const retract = vi.fn();
  const settle = vi.fn();
  const filed = new Map<string, number>();

  function makeWithOutcomes() {
    const watcher = createProcessAttention({
      locate: (id) => where.get(id),
      request,
      clear,
      subscribe: (l) => {
        listener = l;
        return () => { listener = {}; };
      },
      now: () => clock,
      outcomes: {
        has: (id, at) => filed.get(id) === at,
        file: (o) => { filed.set(o.daemonProcessId, o.at); file(o); },
        retract: (id) => { filed.delete(id); retract(id); },
        settle
      }
    });
    watcher.start();
    return watcher;
  }

  beforeEach(() => {
    file.mockClear();
    retract.mockClear();
    settle.mockClear();
    filed.clear();
  });

  it('files the turn the daemon says ended, once, and a question it ended on as asked', () => {
    makeWithOutcomes();
    const outcome = { at: 1_000, said: 'Want me to push it?', sessionManagerId: 'sm-1' };
    act('dp-1', { state: 'idle', outcome });
    expect(file).toHaveBeenCalledExactlyOnceWith({
      daemonProcessId: 'dp-1', sessionManagerId: 'sm-1', kind: 'asked', said: 'Want me to push it?', at: 1_000
    });
    // Re-reported with every change of the process until read: still one row.
    act('dp-1', { state: 'idle', title: 'other', outcome });
    expect(file).toHaveBeenCalledOnce();
    act('dp-1', { state: 'idle', outcome: { at: 2_000, said: 'Done.' } });
    expect(file.mock.calls[1][0].kind).toBe('finished');
  });

  it('comes back after a reload: an outcome reported to a fresh page is filed without a turn seen', () => {
    makeWithOutcomes();
    act('dp-9', { state: 'idle', outcome: { at: 5, said: 'Finished the migration.' } });
    expect(file).toHaveBeenCalledOnce();
  });

  it('retracts it when the daemon stops reporting it — a read by looking or typing is the daemon\'s call, never settled here', () => {
    makeWithOutcomes();
    act('dp-1', { state: 'idle', outcome: { at: 1, said: 'Done.' } });
    // The daemon settled it (the user looked at the pane, or typed into it): the next report drops it.
    act('dp-1', { state: 'idle' });
    expect(retract).toHaveBeenCalledWith('dp-1');
    act('dp-1', { state: 'idle', outcome: { at: 2, said: 'Done again.' } });
    expect(settle).not.toHaveBeenCalled();
    expect(file).toHaveBeenCalledTimes(2);
  });

  it('takes the daemon\'s kind over its own reading of the reply', () => {
    makeWithOutcomes();
    act('dp-2', { state: 'idle', outcome: { at: 3, said: 'Shall I?', kind: 'finished' } });
    expect(file).toHaveBeenCalledWith(expect.objectContaining({ daemonProcessId: 'dp-2', kind: 'finished' }));
  });
});
