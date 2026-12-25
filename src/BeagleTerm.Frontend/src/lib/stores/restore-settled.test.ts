import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * `window.__beagleRestoreSettled`: the signal the E2E suite waits on instead of a fixed sleep
 * after every reload. It must not read true while the layout is still being asked for, nor while
 * any connect or liveness list the restore started is still out — and it must come back to true
 * on every way those can end, or a waiter hangs until its own timeout.
 */

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

const mockCreateSessionManager = vi.fn((..._args: any[]) =>
  Promise.resolve({ sessionManagerId: 'sm-1' })
);
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: () => ({ id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A' }),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
    disconnect: vi.fn(() => Promise.resolve({ retained: false }))
  }
}));

vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: vi.fn(),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {})
  }
}));

import { desktopStore } from './desktop.svelte';
import { interruptions } from './interruptions.svelte';
import { restoreStatus } from './restore-status.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { restoreSettled } from './restore-settled';
import { RESTORE_MAX_ATTEMPTS, RESTORE_TIMEOUT_MS, RESTORE_RETRY_DELAYS_MS } from './desktop-restore';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
}

/** The page's `window`, stubbed: these run in node, and the flag is all that is read from it. */
const fakeWindow: { __beagleRestoreSettled?: boolean } = {};

function flag(): unknown {
  return fakeWindow.__beagleRestoreSettled;
}

async function drain() {
  for (let i = 0; i < 10; i++) await Promise.resolve();
}

function deferred<T>() {
  let resolve!: (v: T) => void;
  let reject!: (e: Error) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

/** A local process with a recorded inline PTY: restore connects, then lists processes to verify. */
function desktopWithInlinePty() {
  return {
    id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: 'proc-1',
    processes: [{
      id: 'proc-1', name: 'PowerShell', type: 'powershell',
      state: 'running', isForeground: true, sourceKind: 'local'
    }],
    attachments: [{
      id: 'pty-1', kind: 'pty', ownerProcessId: 'proc-1', command: 'htop', daemonInstanceId: 'daemon-A'
    }]
  };
}

/** Answers every correlated request sent so far of `type` with `replyType`. */
function answerAll(type: string, replyType: string, payload: Record<string, unknown>) {
  for (const req of sent(type)) {
    emit(replyType, { ...payload, correlationId: req.correlationId });
  }
}

beforeEach(() => {
  vi.stubGlobal('window', fakeWindow);
  handlers.clear();
  mockSend.mockClear();
  mockCreateSessionManager.mockReset();
  mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-1' });
  interruptions.reset();
  desktopStore.cleanup();
  restoreSettled.reset();
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('window.__beagleRestoreSettled', () => {
  it('is false from the start of a boot until the layout has arrived', async () => {
    desktopStore.initialize();
    expect(flag()).toBe(false);
    emit('sm:active-list', { sessionManagers: [] });
    expect(flag()).toBe(false);

    const [req] = sent('desktop:restore');
    emit('desktop:restored', { correlationId: req.correlationId, desktops: [] });
    await drain();
    expect(flag()).toBe(true);
  });

  it('stays false while a process connect is out, and while the liveness list behind it is', async () => {
    const connect = deferred<{ sessionManagerId: string }>();
    mockCreateSessionManager.mockReturnValueOnce(connect.promise);

    desktopStore.initialize();
    emit('sm:active-list', { sessionManagers: [] });
    const [req] = sent('desktop:restore');
    emit('desktop:restored', { correlationId: req.correlationId, desktops: [desktopWithInlinePty()] });
    expect(flag(), 'the layout is rendered but its connect has not answered').toBe(false);

    connect.resolve({ sessionManagerId: 'sm-1' });
    await drain();
    expect(sent('sm:list-processes').length, 'the inline PTY is verified after the connect').toBeGreaterThan(0);
    expect(flag(), 'the verify list is still out').toBe(false);

    answerAll('sm:list-processes', 'sm:processes', { sessionManagerId: 'sm-1', processes: [], verdicts: {} });
    // Whatever else the connect started (history, agent lists) is answered in kind.
    answerAll('sm:get-history', 'sm:history', { sessionManagerId: 'sm-1', entries: [] });
    answerAll('acp:list', 'acp:sessions', { sessions: [] });
    await drain();
    expect(flag()).toBe(true);
  });

  it('settles when a connect fails, which is an outcome too', async () => {
    const connect = deferred<{ sessionManagerId: string }>();
    mockCreateSessionManager.mockReturnValueOnce(connect.promise);

    desktopStore.initialize();
    emit('sm:active-list', { sessionManagers: [] });
    const [req] = sent('desktop:restore');
    emit('desktop:restored', { correlationId: req.correlationId, desktops: [desktopWithInlinePty()] });
    expect(flag()).toBe(false);

    connect.reject(new Error('no daemon'));
    await drain();
    expect(flag()).toBe(true);
  });

  it('settles on silence: an unanswered liveness list ends at its deadline, not never', async () => {
    vi.useFakeTimers();
    desktopStore.initialize();
    emit('sm:active-list', { sessionManagers: [] });
    const [req] = sent('desktop:restore');
    emit('desktop:restored', { correlationId: req.correlationId, desktops: [desktopWithInlinePty()] });
    await vi.advanceTimersByTimeAsync(0);
    expect(sent('sm:list-processes').length).toBeGreaterThan(0);
    expect(flag()).toBe(false);

    await vi.advanceTimersByTimeAsync(60_000);
    expect(flag()).toBe(true);
  });

  it('a cleanup drops the liveness list still out: nothing acts on it later', async () => {
    vi.useFakeTimers();
    const listeners = () => handlers.get('sm:complete')?.size ?? 0;
    const before = listeners();
    desktopStore.initialize();
    emit('sm:active-list', { sessionManagers: [] });
    const [req] = sent('desktop:restore');
    emit('desktop:restored', { correlationId: req.correlationId, desktops: [desktopWithInlinePty()] });
    await vi.advanceTimersByTimeAsync(0);
    expect(sent('sm:get-history').length, 'the history is asked for too, with a listener beside it').toBeGreaterThan(0);
    expect(sent('sm:list-processes').length).toBeGreaterThan(0);
    const lists = [...sent('sm:list-processes'), ...sent('sm:get-history')].map((p) => p.correlationId);
    vi.mocked(sessionManagerStore.disconnect).mockClear();
    const reported = vi.spyOn(restoreStatus, 'reportVerifyFailure');

    desktopStore.cleanup();
    expect(sent('rpc:cancel').map((p) => p.correlationId), 'the requests are ended, not only ignored')
      .toEqual(expect.arrayContaining(lists));
    expect(listeners(), 'the history request leaves no listener').toBe(before);
    expect(restoreSettled.settled, 'its work is over with the layout').toBe(true);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(reported).not.toHaveBeenCalled();
    expect(sessionManagerStore.disconnect).not.toHaveBeenCalled();
    reported.mockRestore();
  });

  it.each(['answered', 'refused'])('a connect %s after a cleanup starts nothing', async (how) => {
    const connect = deferred<{ sessionManagerId: string }>();
    mockCreateSessionManager.mockReturnValueOnce(connect.promise);
    desktopStore.initialize();
    emit('sm:active-list', { sessionManagers: [] });
    const [req] = sent('desktop:restore');
    emit('desktop:restored', { correlationId: req.correlationId, desktops: [desktopWithInlinePty()] });
    await drain();
    expect(mockCreateSessionManager, 'the connect is out').toHaveBeenCalledTimes(1);
    const reported = vi.spyOn(restoreStatus, 'reportConnectFailure');

    desktopStore.cleanup();
    expect(restoreSettled.settled, 'the next layout does not wait for it').toBe(true);
    mockSend.mockClear();
    if (how === 'answered') connect.resolve({ sessionManagerId: 'sm-1' });
    else connect.reject(new Error('no daemon'));
    await drain();
    expect(mockSend.mock.calls.map((c) => c[0])).toEqual([]);
    expect(reported).not.toHaveBeenCalled();
    reported.mockRestore();
  });

  it('settles when the layout request is given up on, with the retry surface up', async () => {
    vi.useFakeTimers();
    desktopStore.initialize();
    emit('sm:active-list', { sessionManagers: [] });
    expect(flag()).toBe(false);

    const total = RESTORE_TIMEOUT_MS * RESTORE_MAX_ATTEMPTS
      + RESTORE_RETRY_DELAYS_MS.reduce((a, b) => a + b, 0) + 1_000;
    await vi.advanceTimersByTimeAsync(total);
    expect(flag()).toBe(true);
  });
});

describe('restoreSettled counter', () => {
  it('counts work until each unit ends, and an end called twice counts once', () => {
    restoreSettled.beginBootstrap();
    restoreSettled.endBootstrap();
    expect(restoreSettled.settled).toBe(true);

    const a = restoreSettled.begin();
    const b = restoreSettled.begin();
    expect(restoreSettled.settled).toBe(false);
    a();
    a();
    expect(restoreSettled.settled, 'b is still out').toBe(false);
    b();
    expect(restoreSettled.settled).toBe(true);
  });

  it('tracks a promise through rejection as well as resolution', async () => {
    restoreSettled.endBootstrap();
    const p = deferred<void>();
    const tracked = restoreSettled.track(p.promise);
    expect(restoreSettled.settled).toBe(false);
    p.reject(new Error('x'));
    await tracked.catch(() => {});
    await Promise.resolve();
    expect(restoreSettled.settled).toBe(true);
  });
});
