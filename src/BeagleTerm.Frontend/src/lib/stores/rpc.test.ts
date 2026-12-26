import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend, mockDiscardQueued, connectionListeners } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockDiscardQueued: vi.fn(),
  connectionListeners: new Set<(change: unknown) => void>()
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
  discardQueued: (...args: unknown[]) => mockDiscardQueued(...args),
  onConnectionChange: vi.fn((handler: (change: unknown) => void) => {
    connectionListeners.add(handler);
    return () => connectionListeners.delete(handler);
  })
}));

import {
  request,
  tryRequest,
  correlationOf,
  matchesCorrelation,
  inFlightCount,
  RpcError,
  DEFAULT_RPC_TIMEOUT_MS,
  MIN_SCALED_SILENCE_MS,
  scaledSilenceMs,
  silenceDeadline
} from './rpc';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function drop() {
  connectionListeners.forEach((l) => l({ status: 'disconnected', reconnected: false }));
}

/** The correlationId the module minted for the most recent send of `method`. */
function lastCorrelationId(method: string): string {
  const call = mockSend.mock.calls.findLast(([type]) => type === method);
  return (call![1] as { correlationId: string }).correlationId;
}

beforeEach(() => {
  vi.useFakeTimers();
  mockSend.mockClear();
  mockDiscardQueued.mockClear();
});

afterEach(() => {
  vi.useRealTimers();
});

describe('correlation matching', () => {
  it('never matches an id-less payload — a missing id must not equal a missing id', () => {
    expect(correlationOf({})).toBeNull();
    expect(correlationOf({ correlationId: '' })).toBeNull();
    expect(correlationOf({ correlationId: '   ' })).toBeNull();
    expect(correlationOf(null)).toBeNull();
    expect(correlationOf('nope')).toBeNull();
  });

  it('accepts requestId as an inbound alias for correlationId', () => {
    expect(correlationOf({ requestId: 'abc' })).toBe('abc');
    expect(matchesCorrelation({ requestId: 'abc' }, 'abc')).toBe(true);
    expect(matchesCorrelation({ requestId: 'abc' }, 'other')).toBe(false);
  });

  it('prefers correlationId when both spellings are present', () => {
    expect(correlationOf({ correlationId: 'canonical', requestId: 'legacy' })).toBe('canonical');
  });
});

describe('request', () => {
  it('sends both id spellings so handlers reading either one still match', async () => {
    const promise = tryRequest('demo:thing', { path: '/work' });
    const [type, payload] = mockSend.mock.calls.at(-1)!;
    expect(type).toBe('demo:thing');
    const sent = payload as Record<string, string>;
    expect(sent.path).toBe('/work');
    expect(sent.correlationId).toBeTruthy();
    expect(sent.requestId).toBe(sent.correlationId);

    emit('demo:thing:result', { correlationId: sent.correlationId, value: 1 });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });

  it('resolves only the request whose id matches', async () => {
    const first = tryRequest('demo:thing', {});
    const firstId = lastCorrelationId('demo:thing');
    const second = tryRequest('demo:thing', {});
    const secondId = lastCorrelationId('demo:thing');
    expect(firstId).not.toBe(secondId);

    emit('demo:thing:result', { correlationId: secondId, which: 'second' });
    await expect(second).resolves.toEqual({ ok: true, value: { correlationId: secondId, which: 'second' } });

    // The first is still outstanding — it was not settled by the other request's reply.
    expect(inFlightCount()).toBe(1);
    emit('demo:thing:result', { correlationId: firstId, which: 'first' });
    await expect(first).resolves.toMatchObject({ ok: true });
  });

  it('ignores a reply that carries no correlation id', async () => {
    const promise = tryRequest('demo:thing', {});
    emit('demo:thing:result', { value: 'broadcast' });
    expect(inFlightCount()).toBe(1);

    emit('demo:thing:result', { correlationId: lastCorrelationId('demo:thing'), value: 'mine' });
    await expect(promise).resolves.toEqual({
      ok: true,
      value: { correlationId: expect.any(String), value: 'mine' }
    });
  });

  it('fails on an error field carried by a result-typed reply', async () => {
    const promise = tryRequest('demo:thing', {});
    emit('demo:thing:result', {
      correlationId: lastCorrelationId('demo:thing'),
      error: 'Session not found'
    });
    const outcome = await promise;
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: RpcError }).error.code).toBe('backend');
    expect((outcome as { error: RpcError }).error.message).toBe('Session not found');
  });

  /**
   * `git:mergeState` returns the merge message in a top-level `message`. Reading that as the
   * failure text failed every merge-state load during a real merge, so the conflict view never
   * opened. On a result type a bare `message` is data.
   */
  it('treats a bare message on a result-typed reply as data, not as a failure', async () => {
    const promise = tryRequest('git:mergeState', {});
    const id = lastCorrelationId('git:mergeState');
    emit('git:mergeState:result', {
      correlationId: id,
      isMerging: true,
      message: "Merge branch 'feature' into main",
      conflictedFiles: []
    });
    const outcome = await promise;
    expect(outcome.ok).toBe(true);
    expect((outcome as { value: { message: string } }).value.message)
      .toBe("Merge branch 'feature' into main");
  });

  it('ignores an empty or null error beside a message on a result-typed reply', async () => {
    const promise = tryRequest('demo:thing', {});
    emit('demo:thing:result', {
      correlationId: lastCorrelationId('demo:thing'),
      error: null,
      message: 'all good'
    });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });

  it('fails on an explicit failure flag, taking the text from message when error is absent', async () => {
    const flagged = tryRequest('demo:thing', {});
    emit('demo:thing:result', {
      correlationId: lastCorrelationId('demo:thing'),
      success: false,
      message: 'nothing to commit'
    });
    const first = await flagged;
    expect(first.ok).toBe(false);
    expect((first as { error: RpcError }).error.code).toBe('backend');
    expect((first as { error: RpcError }).error.message).toBe('nothing to commit');

    // A flag with no text at all is still a failure — never a silent success.
    const bare = tryRequest('demo:thing', {});
    emit('demo:thing:result', { correlationId: lastCorrelationId('demo:thing'), ok: false });
    const second = await bare;
    expect(second.ok).toBe(false);
    expect((second as { error: RpcError }).error.message).toBe('demo:thing failed');
  });

  it('fails on a structured error object carried by a result-typed reply', async () => {
    const promise = tryRequest('demo:thing', {});
    emit('demo:thing:result', {
      correlationId: lastCorrelationId('demo:thing'),
      result: null,
      error: { kind: 'notFound', message: 'No such table' }
    });
    const outcome = await promise;
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: RpcError }).error.message).toBe('No such table');
  });

  it('applies no field check at all when errorField is off', async () => {
    const promise = tryRequest('demo:thing', {}, { errorField: false });
    emit('demo:thing:result', {
      correlationId: lastCorrelationId('demo:thing'),
      success: false,
      error: { kind: 'x', message: 'caller reads this itself' }
    });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });

  it('routes the dispatcher generic error only when it echoes our id', async () => {
    const promise = tryRequest('demo:thing', {});
    emit('error', { message: 'unrelated failure' });
    expect(inFlightCount()).toBe(1);

    emit('error', {
      requestId: lastCorrelationId('demo:thing'),
      message: 'Unknown message type: demo:thing'
    });
    const outcome = await promise;
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: RpcError }).error.message).toBe('Unknown message type: demo:thing');
  });

  it('throws RpcError from request() while tryRequest() returns an outcome', async () => {
    const throwing = request('demo:thing', {});
    emit('demo:thing:error', {
      correlationId: lastCorrelationId('demo:thing'),
      error: 'nope'
    });
    await expect(throwing).rejects.toBeInstanceOf(RpcError);
  });
});

/**
 * The deadline budgets SILENCE, not duration. A fixed total-duration deadline cannot tell a slow
 * backend from a dead one, and reported one as the other — a cold session build takes many
 * seconds, and under a duration deadline every request issued in that window failed.
 */
describe('deadline on silence', () => {
  it('times out when nothing is heard', async () => {
    const promise = tryRequest('demo:thing', {});
    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS + 1);
    const outcome = await promise;
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: RpcError }).error.code).toBe('timeout');
    expect(inFlightCount()).toBe(0);
  });

  it('survives arbitrarily long work as long as progress keeps ticking', async () => {
    const promise = tryRequest('demo:thing', {});
    const id = lastCorrelationId('demo:thing');

    for (let i = 0; i < 10; i += 1) {
      vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS - 1000);
      emit('rpc:progress', { correlationId: id, type: 'demo:thing', elapsedMs: i * 9000 });
    }
    expect(inFlightCount()).toBe(1);

    emit('demo:thing:result', { correlationId: id, done: true });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });

  it('is not kept alive by another request progress tick', async () => {
    const promise = tryRequest('demo:thing', {});
    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS - 500);
    emit('rpc:progress', { correlationId: 'some-other-request' });
    vi.advanceTimersByTime(1000);
    expect((await promise).ok).toBe(false);
  });

  it('accepts a per-method progress type as well as the generic one', async () => {
    const promise = tryRequest('pty:resolveCommand', {});
    const id = lastCorrelationId('pty:resolveCommand');
    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS - 500);
    emit('pty:resolveCommand:progress', { requestId: id });
    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS - 500);
    expect(inFlightCount()).toBe(1);

    emit('pty:resolveCommand:result', { requestId: id, recommendPty: true });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });
});

/**
 * E2E specs about a deadline firing shorten it (`__beagleTestSilenceScale`) rather than sit out
 * the production budget. The production budget itself must not move because of that: these pin
 * the default, and that the override is inert unless set and can only ever shorten.
 */
describe('test-only silence scale', () => {
  type ScaledGlobal = { __beagleTestSilenceScale?: unknown };
  afterEach(() => {
    delete (globalThis as ScaledGlobal).__beagleTestSilenceScale;
  });

  it('pins the production default at 10s, honoured in full when no scale is set', async () => {
    expect(DEFAULT_RPC_TIMEOUT_MS).toBe(10_000);
    const promise = tryRequest('demo:thing', {});
    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS - 1);
    expect(inFlightCount()).toBe(1);
    vi.advanceTimersByTime(1);
    expect((await promise).ok).toBe(false);
  });

  it('shortens request and silenceDeadline budgets by the scale, never below the floor', async () => {
    (globalThis as ScaledGlobal).__beagleTestSilenceScale = 0.1;
    expect(scaledSilenceMs(30_000)).toBe(3_000);
    expect(scaledSilenceMs(10_000)).toBe(MIN_SCALED_SILENCE_MS);
    // A budget already under the floor is never raised.
    expect(scaledSilenceMs(1_000)).toBe(1_000);

    const promise = tryRequest('demo:thing', {});
    vi.advanceTimersByTime(MIN_SCALED_SILENCE_MS);
    const outcome = await promise;
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: RpcError }).error.code).toBe('timeout');

    const fired = vi.fn();
    const dispose = silenceDeadline('c-1', 30_000, fired);
    vi.advanceTimersByTime(3_000);
    expect(fired).toHaveBeenCalledTimes(1);
    dispose();
  });

  it('a progress tick still keeps a scaled request alive', async () => {
    (globalThis as ScaledGlobal).__beagleTestSilenceScale = 0.1;
    const promise = tryRequest('demo:thing', {});
    const id = lastCorrelationId('demo:thing');
    // The GUI heartbeat's widest gap is 2s; the floor sits above it.
    for (let i = 0; i < 5; i += 1) {
      vi.advanceTimersByTime(2_000);
      emit('rpc:progress', { correlationId: id });
    }
    expect(inFlightCount()).toBe(1);
    emit('demo:thing:result', { correlationId: id });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });

  it.each([0, -1, 1, 2, Number.NaN, '0.1', null])('ignores a scale of %s', (scale) => {
    (globalThis as ScaledGlobal).__beagleTestSilenceScale = scale;
    expect(scaledSilenceMs(30_000)).toBe(30_000);
  });
});

describe('transport loss', () => {
  it('fails every in-flight request instead of leaving them hanging', async () => {
    const a = tryRequest('demo:a', {});
    const b = tryRequest('demo:b', {});
    expect(inFlightCount()).toBe(2);

    drop();

    for (const outcome of [await a, await b]) {
      expect(outcome.ok).toBe(false);
      expect((outcome as { error: RpcError }).error.code).toBe('disconnected');
    }
    expect(inFlightCount()).toBe(0);
  });

  /**
   * The bus queues sends during the reconnect gap and replays them on reconnect. A request this
   * layer has already failed must be pulled out of that queue: replaying it runs a request whose
   * caller was told it failed, and its reply then matches nothing.
   */
  it('withdraws a failed request from the reconnect-gap queue', async () => {
    const a = tryRequest('demo:a', {});
    const id = lastCorrelationId('demo:a');

    drop();
    await a;

    expect(mockDiscardQueued).toHaveBeenCalledWith(id);
  });

  it('says of a request that was still queued that it never went, at the drop and at the deadline', async () => {
    const failure = async (end: () => void) => {
      const pending = tryRequest('demo:a', {});
      end();
      return ((await pending) as { error: RpcError }).error;
    };
    const silence = () => { vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS + 1); };
    for (const [end, code] of [[drop, 'disconnected'], [silence, 'timeout']] as const) {
      mockDiscardQueued.mockReturnValueOnce(true);
      expect(await failure(end)).toMatchObject({ code, payload: { code: 'link-down' } });
      mockDiscardQueued.mockReturnValueOnce(false);
      expect((await failure(end)).payload).toBeUndefined();
    }
  });

  it('withdraws a timed-out request from the queue too, but not a successful one', async () => {
    const slow = tryRequest('demo:slow', {});
    const slowId = lastCorrelationId('demo:slow');
    const fast = tryRequest('demo:fast', {});
    const fastId = lastCorrelationId('demo:fast');

    emit('demo:fast:result', { correlationId: fastId, ok: 1 });
    await fast;
    vi.advanceTimersByTime(DEFAULT_RPC_TIMEOUT_MS + 1);
    await slow;

    expect(mockDiscardQueued).toHaveBeenCalledWith(slowId);
    expect(mockDiscardQueued).not.toHaveBeenCalledWith(fastId);
  });
});

describe('subscription lifetime', () => {
  it('unsubscribes from the bus once no request needs a type', async () => {
    const promise = tryRequest('demo:thing', {});
    expect(handlers.get('demo:thing:result')!.size).toBe(1);

    emit('demo:thing:result', { correlationId: lastCorrelationId('demo:thing') });
    await promise;

    expect(handlers.get('demo:thing:result')?.size ?? 0).toBe(0);
    expect(inFlightCount()).toBe(0);
  });

  it('leaves no listener behind when concurrent requests settle out of order', async () => {
    const a = tryRequest('demo:thing', {});
    const idA = lastCorrelationId('demo:thing');
    const b = tryRequest('demo:thing', {});
    const idB = lastCorrelationId('demo:thing');

    expect(handlers.get('demo:thing:result')!.size).toBe(2);

    emit('demo:thing:result', { correlationId: idB });
    await b;
    expect(handlers.get('demo:thing:result')!.size).toBe(1);

    emit('demo:thing:result', { correlationId: idA });
    await a;
    expect(handlers.get('demo:thing:result')?.size ?? 0).toBe(0);
  });

  /**
   * Each request subscribes for itself, so a harness that resets the bus between tests cannot
   * leave the module believing it is still listening.
   */
  it('re-subscribes after the bus registry is reset', async () => {
    handlers.clear();
    const promise = tryRequest('demo:thing', {});
    expect(handlers.get('demo:thing:result')!.size).toBe(1);
    emit('demo:thing:result', { correlationId: lastCorrelationId('demo:thing') });
    await expect(promise).resolves.toMatchObject({ ok: true });
  });
});

describe('abort', () => {
  it('settles as aborted and stops listening', async () => {
    const controller = new AbortController();
    const promise = tryRequest('demo:thing', {}, { signal: controller.signal });
    controller.abort();
    const outcome = await promise;
    expect((outcome as { error: RpcError }).error.code).toBe('aborted');
    expect(inFlightCount()).toBe(0);
  });

  it('settles immediately when the signal is already aborted', async () => {
    const outcome = await tryRequest('demo:thing', {}, { signal: AbortSignal.abort() });
    expect((outcome as { error: RpcError }).error.code).toBe('aborted');
    expect(mockSend).not.toHaveBeenCalledWith('demo:thing', expect.anything());
    // Nothing was sent, so there is nothing to cancel.
    expect(mockSend).not.toHaveBeenCalledWith('rpc:cancel', expect.anything());
  });

  it('tells the backend, so it can stop work nobody will read', async () => {
    // A superseded completion used to run to the end on the daemon — on the session's runspace,
    // ahead of the command the user typed next.
    const controller = new AbortController();
    const promise = tryRequest('demo:thing', {}, { signal: controller.signal });
    const correlationId = lastCorrelationId('demo:thing');
    controller.abort();
    await promise;
    expect(mockSend).toHaveBeenCalledWith('rpc:cancel', { correlationId });
  });

  it('does not cancel a request that already settled', async () => {
    const controller = new AbortController();
    const promise = tryRequest('demo:thing', {}, { signal: controller.signal });
    emit('demo:thing:result', { correlationId: lastCorrelationId('demo:thing'), value: 1 });
    await promise;
    controller.abort();
    expect(mockSend).not.toHaveBeenCalledWith('rpc:cancel', expect.anything());
  });
});
