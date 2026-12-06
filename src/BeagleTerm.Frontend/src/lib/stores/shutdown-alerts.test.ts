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

  it('reports a refusal and lets the user choose again', async () => {
    emit('sm:shutdown-pending', pending());
    request.mockResolvedValueOnce({ ok: false, error: { message: 'too late' } });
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
