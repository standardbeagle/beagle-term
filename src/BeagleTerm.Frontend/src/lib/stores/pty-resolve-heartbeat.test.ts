import { describe, it, expect, vi, beforeAll, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

// Importing pty.svelte.ts costs ~6.3s on its own — measured, and it is the Svelte compiler
// processing a large runes module, not anything this file does (every step after the import
// measures 0ms). The default 5s budget therefore fails this file whenever the machine is busy,
// which is exactly how it failed under full-suite load while passing in isolation.
vi.setConfig({ testTimeout: 30_000, hookTimeout: 30_000 });

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** The requestId the store generated for its single in-flight resolve. */
function lastRequestId(): string {
  const call = mockSend.mock.calls.findLast(([type]) => type === 'pty:resolveCommand');
  return (call![1] as { requestId: string }).requestId;
}

/**
 * `resolveCommand` decides whether a command runs in a PTY or in PowerShell, so a failed resolve
 * does not degrade the command — it cancels it. Its deadline therefore has to mean "the backend
 * has gone silent", not "this is taking a while": a cold session build legitimately takes many
 * seconds, and under a fixed deadline every command typed in that window was silently dropped.
 */
describe('resolveCommand deadline', () => {
  let ptyStore: typeof import('./pty.svelte').ptyStore;

  // Imported ONCE, and never under fake timers. Re-importing per test (vi.resetModules) charged
  // every test the module-compile cost — 8.7s for the first and ~0.5s for each of the rest, for
  // tests whose own work is microseconds. Under full-suite load that exceeded the test timeout
  // and this file failed intermittently.
  //
  // Per-test isolation does not need a fresh module here: clearing the mock handler registry
  // drops the previous run's subscriptions, initialize() re-registers them, and every request is
  // keyed by its own generated requestId so nothing carries over.
  beforeAll(async () => {
    ptyStore = (await import('./pty.svelte')).ptyStore;
  });

  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    vi.useFakeTimers();
    ptyStore.initialize();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('resolves normally when the backend answers promptly', async () => {
    const pending = ptyStore.resolveCommand('htop', 'session-1', 'sm-1');
    emit('pty:resolveCommand:result', {
      requestId: lastRequestId(),
      command: 'htop',
      recommendPty: true
    });

    await expect(pending).resolves.toMatchObject({ recommendPty: true });
  });

  it('survives well past the deadline while progress keeps arriving', async () => {
    const pending = ptyStore.resolveCommand('htop', 'session-1', 'sm-1');
    const requestId = lastRequestId();

    // Four heartbeats at 6s spacing: 24s total, far beyond the 10s budget, but no single
    // gap reaches it.
    for (let i = 0; i < 4; i++) {
      await vi.advanceTimersByTimeAsync(6_000);
      emit('pty:resolveCommand:progress', { requestId });
    }

    emit('pty:resolveCommand:result', { requestId, command: 'htop', recommendPty: true });
    const outcome = await pending;
    expect(outcome.recommendPty).toBe(true);
    expect(outcome.failure).toBeUndefined();
  });

  it('still fails once the backend goes silent after a heartbeat', async () => {
    const pending = ptyStore.resolveCommand('htop', 'session-1', 'sm-1');

    await vi.advanceTimersByTimeAsync(6_000);
    emit('pty:resolveCommand:progress', { requestId: lastRequestId() });

    // ...and then nothing. The restarted deadline must still fire — and, a resolve being only a
    // question, it is asked once more before the command is given up on.
    await vi.advanceTimersByTimeAsync(10_001);
    await vi.advanceTimersByTimeAsync(10_001);

    const outcome = await pending;
    expect(outcome.recommendPty).toBe(false);
    expect(outcome.failure).toMatch(/no reply and no progress/);
  });

  it('asks again once after a silent first attempt, and the second answer is used', async () => {
    const pending = ptyStore.resolveCommand('htop', 'session-1', 'sm-1');
    const first = lastRequestId();

    await vi.advanceTimersByTimeAsync(10_001);
    const second = lastRequestId();
    expect(second).not.toBe(first);
    emit('pty:resolveCommand:result', { requestId: second, command: 'htop', recommendPty: true });

    const outcome = await pending;
    expect(outcome.recommendPty).toBe(true);
    expect(outcome.failure).toBeUndefined();
  });

  it('ignores progress for a request it is not tracking', async () => {
    const pending = ptyStore.resolveCommand('htop', 'session-1', 'sm-1');

    expect(() => emit('pty:resolveCommand:progress', { requestId: 'someone-else' })).not.toThrow();

    await vi.advanceTimersByTimeAsync(10_001);
    await vi.advanceTimersByTimeAsync(10_001);
    await expect(pending).resolves.toMatchObject({ recommendPty: false });
  });
});

/**
 * The store used to keep a per-session terminal mode, a buffer of every `pty:richOutput` chunk
 * (up to 10 000 per session) and iframe requests — with no reader anywhere, and no delete when a
 * session ended. Nothing it does now is keyed by a PTY session, so nothing can accumulate.
 */
describe('per-session PTY state', () => {
  beforeEach(async () => {
    handlers.clear();
    (await import('./pty.svelte')).ptyStore.initialize();
  });

  it('does not subscribe to per-session PTY streams it has no reader for', () => {
    for (const type of ['pty:richOutput', 'pty:modeChanged', 'pty:iframe:request', 'pty:iframe:release']) {
      expect(handlers.get(type)?.size ?? 0, type).toBe(0);
    }
  });
});
