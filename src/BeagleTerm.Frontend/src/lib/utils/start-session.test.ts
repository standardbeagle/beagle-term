import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { desktops, managers, executeOn, createDesktop, createOn } = vi.hoisted(() => {
  const desktops: Array<{ id: string; foregroundProcessId: string | null; processes: Array<{ id: string; sessionManagerId?: string }> }> = [];
  const managers = new Map<string, { state: string }>();
  const add = (id: string) => { desktops.push({ id, foregroundProcessId: 'p1', processes: [{ id: 'p1' }] }); return id; };
  return {
    desktops,
    managers,
    executeOn: vi.fn(() => true),
    createDesktop: vi.fn(() => add('dLocal')),
    createOn: vi.fn(() => add('dRemote'))
  };
});

vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { get desktops() { return desktops; }, createDesktop, executeOn } }));
vi.mock('$lib/stores/host-desktops.svelte', () => ({ hostDesktopsStore: { createOn } }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: (id: string) => managers.get(id) } }));

import { cdCommand, psLiteral, startSessionRunning } from './start-session';

function connect(desktopId: string, state = 'connected') {
  desktops.find((d) => d.id === desktopId)!.processes[0].sessionManagerId = 'sm1';
  managers.set('sm1', { state });
}

beforeEach(() => {
  vi.useFakeTimers();
  desktops.length = 0;
  managers.clear();
  executeOn.mockClear().mockReturnValue(true);
  createDesktop.mockClear();
  createOn.mockClear();
});

afterEach(() => vi.useRealTimers());

describe('cdCommand', () => {
  it('quotes the path literally, doubling single quotes', () => {
    expect(psLiteral("it's")).toBe("'it''s'");
    expect(cdCommand("C:\\w\\o'brien [x]")).toBe("Set-Location -LiteralPath 'C:\\w\\o''brien [x]'");
  });
});

describe('startSessionRunning', () => {
  it('runs the command on the new desktop once its shell connects', async () => {
    const outcome = startSessionRunning('wsl://Ubuntu', 'make test');
    expect(createOn).toHaveBeenCalledWith('wsl://Ubuntu');
    await vi.advanceTimersByTimeAsync(1000);
    expect(executeOn).not.toHaveBeenCalled();
    connect('dRemote');
    await vi.advanceTimersByTimeAsync(250);
    await expect(outcome).resolves.toEqual({ ok: true, desktopId: 'dRemote' });
    expect(executeOn).toHaveBeenCalledWith({ desktopId: 'dRemote', processId: 'p1' }, 'make test', true);
  });

  it('a null uri starts on this PC; bashMode is passed through', async () => {
    const outcome = startSessionRunning(null, cdCommand('/w'), { bashMode: false });
    expect(createDesktop).toHaveBeenCalled();
    connect('dLocal');
    await vi.advanceTimersByTimeAsync(250);
    await expect(outcome).resolves.toMatchObject({ ok: true });
    expect(executeOn).toHaveBeenCalledWith(expect.anything(), "Set-Location -LiteralPath '/w'", false);
  });

  it('says why it gave up: a failed connect, a closed desktop, the budget', async () => {
    const failed = startSessionRunning(null, 'x');
    connect('dLocal', 'failed');
    await vi.advanceTimersByTimeAsync(250);
    await expect(failed).resolves.toEqual({ ok: false, reason: 'could not connect' });

    desktops.length = 0;
    const closed = startSessionRunning(null, 'x');
    desktops.length = 0;
    await vi.advanceTimersByTimeAsync(250);
    await expect(closed).resolves.toEqual({ ok: false, reason: 'the desktop was closed' });

    const slow = startSessionRunning(null, 'x', { budgetMs: 1000 });
    await vi.advanceTimersByTimeAsync(1500);
    await expect(slow).resolves.toEqual({ ok: false, reason: 'the connection did not come up in time' });
    expect(executeOn).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('an abort stops waiting', async () => {
    const ac = new AbortController();
    const outcome = startSessionRunning(null, 'x', { signal: ac.signal });
    ac.abort();
    await expect(outcome).resolves.toEqual({ ok: false, reason: 'cancelled' });
    expect(vi.getTimerCount()).toBe(0);
  });
});
