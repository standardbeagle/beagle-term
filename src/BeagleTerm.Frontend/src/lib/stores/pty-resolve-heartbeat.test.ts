import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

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
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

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

  beforeEach(async () => {
    vi.useFakeTimers();
    handlers.clear();
    mockSend.mockClear();
    vi.resetModules();
    ptyStore = (await import('./pty.svelte')).ptyStore;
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

    // ...and then nothing. The restarted deadline must still fire.
    await vi.advanceTimersByTimeAsync(10_001);

    const outcome = await pending;
    expect(outcome.recommendPty).toBe(false);
    expect(outcome.failure).toMatch(/No response/);
  });

  it('ignores progress for a request it is not tracking', async () => {
    const pending = ptyStore.resolveCommand('htop', 'session-1', 'sm-1');

    expect(() => emit('pty:resolveCommand:progress', { requestId: 'someone-else' })).not.toThrow();

    await vi.advanceTimersByTimeAsync(10_001);
    await expect(pending).resolves.toMatchObject({ recommendPty: false });
  });
});
