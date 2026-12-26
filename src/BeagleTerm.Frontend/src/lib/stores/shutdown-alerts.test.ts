import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, request } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  request: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  send: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  discardQueued: vi.fn()
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => request(...a) }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (id: string) =>
      id === 'sm-local' ? { connectionKey: 'local' } : id === 'sm-wsl' ? { connectionKey: 'Ubuntu' } : undefined
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

import { shutdownAlerts, PROCEEDING_SHOWN_MS } from './shutdown-alerts.svelte';

const pending = (over: Record<string, unknown> = {}) => ({
  sessionId: 'sm-wsl',
  id: 'sd-1',
  action: 'replace',
  reason: 'newer build',
  state: 'pending',
  whenIdle: false,
  remainingMs: 30_000,
  working: 2,
  terminals: [
    { processId: 'p1', name: 'claude', state: 'working' },
    { processId: 'p2', name: 'codex', state: 'working' },
    { processId: 'p3', name: 'bash', state: 'idle' }
  ],
  ...over
});

beforeEach(() => {
  shutdownAlerts.reset();
  request.mockReset();
  request.mockResolvedValue({ ok: true, value: {} });
});
afterEach(() => vi.useRealTimers());

describe('the host alert', () => {
  it('shows one alert per host from the daemon\'s pending notice, with the terminals', () => {
    emit('sm:shutdown-pending', pending());
    const alert = shutdownAlerts.get('Ubuntu')!;
    expect(alert.sessionId).toBe('sm-wsl');
    expect(alert.working).toBe(2);
    expect(alert.terminals).toHaveLength(3);
    expect(shutdownAlerts.alerts).toHaveLength(1);
  });

  it('replaces the plan in place when a terminal\'s readiness changes (no second alert)', () => {
    emit('sm:shutdown-pending', pending());
    emit('sm:shutdown-pending', pending({ update: true, working: 1, terminals: [{ processId: 'p1', name: 'claude', state: 'working' }] }));
    expect(shutdownAlerts.alerts).toHaveLength(1);
    expect(shutdownAlerts.get('Ubuntu')!.working).toBe(1);
  });

  it('ends on cancelled, and on the daemon stopping', () => {
    emit('sm:shutdown-pending', pending());
    emit('sm:shutdown-cancelled', { sessionId: 'sm-wsl', id: 'sd-1' });
    expect(shutdownAlerts.alerts).toHaveLength(0);

    emit('sm:shutdown-pending', pending());
    emit('sm:daemon-stopped', { sessionId: 'sm-wsl', reason: 'x' });
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('does not end a newer plan on an older plan\'s cancel', () => {
    emit('sm:shutdown-pending', pending({ id: 'sd-2' }));
    emit('sm:shutdown-cancelled', { sessionId: 'sm-wsl', id: 'sd-1' });
    expect(shutdownAlerts.get('Ubuntu')!.id).toBe('sd-2');
  });

  it('keeps a proceeding plan visible, then forgets it', () => {
    vi.useFakeTimers();
    emit('sm:shutdown-pending', pending());
    emit('sm:shutdown-proceeding', { sessionId: 'sm-wsl', id: 'sd-1', trigger: 'deadline' });
    expect(shutdownAlerts.get('Ubuntu')!.state).toBe('proceeding');
    vi.advanceTimersByTime(PROCEEDING_SHOWN_MS + 1);
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('shows nothing for a notice it cannot place on a host', () => {
    emit('sm:shutdown-pending', pending({ sessionId: 'sm-unknown' }));
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });
});

describe('the three choices', () => {
  it('Replace now asks the daemon to proceed immediately', async () => {
    emit('sm:shutdown-pending', pending());
    await shutdownAlerts.choose('Ubuntu', 'now');
    expect(request).toHaveBeenCalledWith('shutdown:announce', expect.objectContaining({ sessionId: 'sm-wsl', immediately: true, action: 'replace' }));
  });

  it('Replace when all idle asks the daemon to wait for every terminal', async () => {
    emit('sm:shutdown-pending', pending());
    await shutdownAlerts.choose('Ubuntu', 'idle');
    expect(request).toHaveBeenCalledWith('shutdown:announce', expect.objectContaining({ untilIdle: true }));
    expect(request.mock.calls[0][1]).not.toHaveProperty('immediately');
  });

  it('Cancel cancels that plan', async () => {
    emit('sm:shutdown-pending', pending());
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(request).toHaveBeenCalledWith('shutdown:cancel', { sessionId: 'sm-wsl', id: 'sd-1' });
  });

  it('Keep older server is remembered by the window, as on the host\'s own row, and the alert goes with the plan', async () => {
    request.mockResolvedValue({ ok: true, value: { cancelled: true } });
    emit('sm:shutdown-pending', pending());
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(request.mock.calls).toEqual([['connection:cancelReplace', { connectionKey: 'Ubuntu', planId: 'sd-1' }]]);
    expect(shutdownAlerts.get('Ubuntu')!.busy).toBeNull();
    emit('sm:shutdown-cancelled', { sessionId: 'sm-wsl', id: 'sd-1' });
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('Keep older server for a host the window does not know asks its daemon, unless the plan goes ahead by then', async () => {
    let meanwhile = () => {};
    request.mockImplementation(async (type: string) => {
      if (type === 'connection:cancelReplace') meanwhile();
      return { ok: true, value: { cancelled: false } };
    });
    emit('sm:shutdown-pending', pending());
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(request).toHaveBeenLastCalledWith('shutdown:cancel', { sessionId: 'sm-wsl', id: 'sd-1' });

    request.mockClear();
    meanwhile = () => emit('sm:shutdown-proceeding', { sessionId: 'sm-wsl', id: 'sd-1' });
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(request).toHaveBeenCalledTimes(1);
    expect(shutdownAlerts.get('Ubuntu')!.state).toBe('proceeding');
  });

  it('Keep older server leaves a newer plan of the host alone', async () => {
    emit('sm:shutdown-pending', pending());
    request.mockImplementation(async () => {
      emit('sm:shutdown-pending', pending({ id: 'sd-2' }));
      return { ok: true, value: { cancelled: true } };
    });
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(shutdownAlerts.get('Ubuntu')!.id).toBe('sd-2');
  });

  it('Cancel of a stop is no choice about the older server', async () => {
    emit('sm:shutdown-pending', pending({ action: 'stop' }));
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(request.mock.calls).toEqual([['shutdown:cancel', { sessionId: 'sm-wsl', id: 'sd-1' }]]);
  });

  it('Going on names the plan and the unsaved shells the user read about', async () => {
    emit('sm:shutdown-pending', pending({ unsaved: [{ processId: 'p2', name: 'bash', state: 'idle' }] }));
    await shutdownAlerts.choose('Ubuntu', 'goOn');
    expect(request).toHaveBeenCalledWith('shutdown:goOn', { sessionId: 'sm-wsl', id: 'sd-1', processIds: ['p2'] });
  });

  it('Keep trying sends nothing and stays chosen for that plan', () => {
    const unsaved = [{ processId: 'p2', name: 'bash', state: 'idle' }];
    emit('sm:shutdown-pending', pending({ unsaved }));
    shutdownAlerts.keepTrying('Ubuntu');
    emit('sm:shutdown-pending', pending({ update: true, unsaved }));
    expect(shutdownAlerts.get('Ubuntu')!.waitsFor).toEqual(['p2']);
    expect(request).not.toHaveBeenCalledWith('shutdown:goOn', expect.anything());
    emit('sm:shutdown-pending', pending({ id: 'sd-2', unsaved }));
    expect(shutdownAlerts.get('Ubuntu')!.waitsFor).toEqual([]);
  });

  it('reports a refusal and lets the user choose again', async () => {
    emit('sm:shutdown-pending', pending());
    request.mockImplementation(async (type: string) =>
      type === 'shutdown:cancel' ? { ok: false, error: { message: 'too late' } } : { ok: true, value: { cancelled: false } });
    await shutdownAlerts.choose('Ubuntu', 'cancel');
    expect(shutdownAlerts.get('Ubuntu')!.error).toBe('too late');
    expect(shutdownAlerts.get('Ubuntu')!.busy).toBeNull();
  });
});

describe('a window that connects mid-plan', () => {
  it('learns the plan from the daemon\'s status', async () => {
    request.mockResolvedValueOnce({ ok: true, value: { plan: pending({ sessionId: undefined }) } });
    emit('sm:connected', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu' });
    await vi.waitFor(() => expect(shutdownAlerts.get('Ubuntu')?.id).toBe('sd-1'));
  });

  it('shows nothing from a daemon that predates plans', async () => {
    request.mockResolvedValueOnce({ ok: false, error: { message: 'Method not found' } });
    emit('sm:connected', { sessionManagerId: 'sm-wsl' });
    await Promise.resolve();
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });
});

/**
 * An alert is one daemon's plan, live: it goes when that plan ends, whichever way it ends. These are the ways it used to
 * stay on screen after the plan was over (the tablet's four stuck banners).
 */
describe('the alert ends with its plan', () => {
  const fromOld = (over: Record<string, unknown> = {}) => pending({ instanceId: 'd-old', ...over });

  it('a proceeding frame that overtook its pending frame still wins: no choices come back, and it is forgotten', () => {
    vi.useFakeTimers();
    emit('sm:shutdown-proceeding', { sessionId: 'sm-wsl', id: 'sd-1', trigger: 'idle' });
    emit('sm:shutdown-pending', fromOld({ untilIdle: true, working: 0, needsInput: 0, terminals: [] }));
    expect(shutdownAlerts.get('Ubuntu')!.state).toBe('proceeding');
    vi.advanceTimersByTime(PROCEEDING_SHOWN_MS + 1);
    expect(shutdownAlerts.alerts).toHaveLength(0);
    // A further late frame of the same plan does not bring it back.
    emit('sm:shutdown-pending', fromOld());
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('a pending frame never takes a proceeding plan back to pending, nor restarts its timer', () => {
    vi.useFakeTimers();
    emit('sm:shutdown-pending', fromOld());
    emit('sm:shutdown-proceeding', { sessionId: 'sm-wsl', id: 'sd-1' });
    vi.advanceTimersByTime(PROCEEDING_SHOWN_MS - 1000);
    emit('sm:shutdown-pending', fromOld({ update: true }));
    expect(shutdownAlerts.get('Ubuntu')!.state).toBe('proceeding');
    vi.advanceTimersByTime(1001);
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('a cancelled plan is not revived by a late pending frame', () => {
    emit('sm:shutdown-pending', fromOld());
    emit('sm:shutdown-cancelled', { sessionId: 'sm-wsl', id: 'sd-1' });
    emit('sm:shutdown-pending', fromOld({ update: true }));
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('ends when the host connects on another daemon (replaced by the flow, the installer, a restart)', () => {
    emit('sm:shutdown-pending', fromOld());
    request.mockReturnValue(new Promise(() => {}));
    emit('sm:connected', { sessionManagerId: 'sm-wsl-2', connectionKey: 'Ubuntu', daemonInstanceId: 'd-new' });
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('is kept when the host connects again to the SAME daemon (a network blip)', () => {
    emit('sm:shutdown-pending', fromOld());
    request.mockReturnValue(new Promise(() => {}));
    emit('sm:connected', { sessionManagerId: 'sm-wsl-2', connectionKey: 'Ubuntu', daemonInstanceId: 'd-old' });
    expect(shutdownAlerts.get('Ubuntu')?.id).toBe('sd-1');
  });

  it('ends when the daemon says it holds no plan — an alert from before the question is stale', async () => {
    emit('sm:shutdown-pending', pending()); // no instance id on the wire: only the daemon's answer can end it
    request.mockResolvedValueOnce({ ok: true, value: { pending: false, instanceId: 'd-old' } });
    emit('sm:connected', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu' });
    await vi.waitFor(() => expect(shutdownAlerts.alerts).toHaveLength(0));
  });

  it('keeps a plan that arrived while the question was in flight', async () => {
    let answer!: (v: unknown) => void;
    request.mockReturnValueOnce(new Promise((r) => { answer = r; }));
    emit('sm:connected', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu', daemonInstanceId: 'd-old' });
    emit('sm:shutdown-pending', fromOld());
    answer({ ok: true, value: { pending: false, instanceId: 'd-old' } });
    await new Promise((r) => setTimeout(r, 0));
    expect(shutdownAlerts.get('Ubuntu')?.id).toBe('sd-1');
  });

  it('shows the new daemon\'s own plan in place of the old one', async () => {
    emit('sm:shutdown-pending', fromOld());
    request.mockResolvedValueOnce({ ok: true, value: { plan: pending({ sessionId: undefined, id: 'sd-9' }), instanceId: 'd-new' } });
    emit('sm:connected', { sessionManagerId: 'sm-wsl-2', connectionKey: 'Ubuntu', daemonInstanceId: 'd-new' });
    await vi.waitFor(() => expect(shutdownAlerts.get('Ubuntu')?.id).toBe('sd-9'));
    expect(shutdownAlerts.get('Ubuntu')!.instanceId).toBe('d-new');
  });

  it('ends on connection:daemonRestarted', () => {
    emit('sm:shutdown-pending', fromOld());
    emit('connection:daemonRestarted', { connectionKey: 'Ubuntu', daemonInstanceId: 'd-new', previousDaemonInstanceId: 'd-old' });
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('ends when its manager is retired with the daemon that held the plan, not with another', () => {
    emit('sm:shutdown-pending', fromOld());
    emit('sm:retired', { sessionManagerId: 'sm-other', connectionKey: 'Ubuntu', previousDaemonInstanceId: 'd-older' });
    expect(shutdownAlerts.get('Ubuntu')?.id).toBe('sd-1');
    emit('sm:retired', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu', previousDaemonInstanceId: 'd-old' });
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('a choice is sent through a live manager on the host, never one retired with its daemon', async () => {
    request.mockReturnValue(new Promise(() => {}));
    emit('sm:connected', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu', daemonInstanceId: 'd-new' });
    emit('sm:connected', { sessionManagerId: 'sm-wsl-2', connectionKey: 'Ubuntu', daemonInstanceId: 'd-new' });
    emit('sm:shutdown-pending', pending({ instanceId: 'd-new' }));
    // The alert's own manager goes (its daemon instance was not the plan's: the alert stays).
    emit('sm:retired', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu', previousDaemonInstanceId: 'd-gone' });
    request.mockReset();
    request.mockResolvedValue({ ok: true, value: {} });
    await shutdownAlerts.choose('Ubuntu', 'now');
    expect(request).toHaveBeenCalledWith('shutdown:announce', expect.objectContaining({ sessionId: 'sm-wsl-2' }));
  });

  it('with no live manager left on the host, a choice sends nothing and the alert goes', async () => {
    emit('sm:shutdown-pending', pending({ instanceId: 'd-new' }));
    emit('sm:retired', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu', previousDaemonInstanceId: 'd-gone' });
    request.mockClear();
    await shutdownAlerts.choose('Ubuntu', 'now');
    expect(request).not.toHaveBeenCalled();
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });

  it('ends when the window lets go of the last manager on the host (the host was removed)', () => {
    request.mockReturnValue(new Promise(() => {}));
    emit('sm:connected', { sessionManagerId: 'sm-wsl', connectionKey: 'Ubuntu', daemonInstanceId: 'd-old' });
    emit('sm:connected', { sessionManagerId: 'sm-wsl-2', connectionKey: 'Ubuntu', daemonInstanceId: 'd-old' });
    emit('sm:shutdown-pending', fromOld());
    emit('sm:disconnected', { sessionManagerId: 'sm-wsl' });
    expect(shutdownAlerts.get('Ubuntu')?.id).toBe('sd-1');
    emit('sm:disconnected', { sessionManagerId: 'sm-wsl-2' });
    expect(shutdownAlerts.alerts).toHaveLength(0);
  });
});
