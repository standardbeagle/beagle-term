import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * Recovery is a fact about a host. Six sessions on one host must not spend their retries while
 * it is still reconnecting, and must not all hit it in the same tick when it comes back.
 */

const { handlers, socketHandlers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  socketHandlers: new Set<(change: { status: string; reconnected?: boolean }) => void>()
}));
vi.mock('$lib/stores/messages', () => ({
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  onConnectionChange: vi.fn((h: (change: { status: string; reconnected?: boolean }) => void) => {
    socketHandlers.add(h);
    return () => { socketHandlers.delete(h); };
  })
}));
const managers: Record<string, { connectionKind: string; connectionKey?: string; hostLabel?: string }> = {
  'sm-remote': { connectionKind: 'workspace', connectionKey: 'me@buildhost2:22', hostLabel: 'buildhost2' },
  'sm-local': { connectionKind: 'local' }
};

import { hostRecovery, hostKeyOfSessionManager, hostLabelOfSessionManager, MAX_CONCURRENT_PER_HOST, DISCONNECTED_GIVE_UP_MS, HOST_WAIT_CAP_MS } from './host-recovery.svelte';

const HOST = 'me@buildhost2:22';
const state = (s: string, key = HOST) => handlers.get('connection:stateChanged')?.forEach((h) => h({ connectionKey: key, state: s }));
const flush = () => new Promise((r) => setTimeout(r, 0));

let stop: () => void;
beforeEach(() => {
  vi.useFakeTimers();
  hostRecovery.reset();
  stop = hostRecovery.init({ lookupManager: (id) => managers[id] });
});
afterEach(() => {
  stop();
  vi.useRealTimers();
});

describe('hostKeyOfSessionManager', () => {
  it('names a remote manager by its backend key, a local one as local, an unknown one not at all', () => {
    expect(hostKeyOfSessionManager('sm-remote')).toBe(HOST);
    expect(hostKeyOfSessionManager('sm-local')).toBe('local');
    expect(hostKeyOfSessionManager('sm-gone')).toBeUndefined();
    expect(hostKeyOfSessionManager('')).toBeUndefined();
    expect(hostLabelOfSessionManager('sm-remote')).toBe('buildhost2');
  });
});

describe('whenUp', () => {
  it('answers at once for a host nothing has reported on', async () => {
    await expect(hostRecovery.whenUp(HOST)).resolves.toBe('up');
    await expect(hostRecovery.whenUp(undefined)).resolves.toBe('up');
  });

  it('waits through a reconnect and resolves when the host is back', async () => {
    state('reconnecting');
    let outcome: string | undefined;
    void hostRecovery.whenUp(HOST).then((o) => { outcome = o; });
    await vi.advanceTimersByTimeAsync(60_000);
    expect(outcome).toBeUndefined();
    state('connected');
    await vi.advanceTimersByTimeAsync(0);
    expect(outcome).toBe('up');
  });

  it('waits all night for a host that is still being probed, and not for one gone silent', async () => {
    state('reconnecting');
    let outcome: string | undefined;
    void hostRecovery.whenUp(HOST).then((o) => { outcome = o; });
    for (let minutes = 0; minutes < 10 * 60; minutes += 6) {
      await vi.advanceTimersByTimeAsync(6 * 60_000);
      state('reconnecting');
    }
    expect(outcome).toBeUndefined();
    await vi.advanceTimersByTimeAsync(HOST_WAIT_CAP_MS);
    expect(outcome).toBe('timeout');
  });

  it('says failed when the backend gives the host up', async () => {
    state('reconnecting');
    const p = hostRecovery.whenUp(HOST);
    state('failed');
    await expect(p).resolves.toBe('failed');
  });

  it('gives up on a host left disconnected with no reconnect coming', async () => {
    state('disconnected');
    const p = hostRecovery.whenUp(HOST);
    await vi.advanceTimersByTimeAsync(DISCONNECTED_GIVE_UP_MS);
    await expect(p).resolves.toBe('gone');
  });

  it('keeps waiting when a drop turns into a reconnect', async () => {
    state('disconnected');
    let outcome: string | undefined;
    void hostRecovery.whenUp(HOST).then((o) => { outcome = o; });
    state('reconnecting');
    await vi.advanceTimersByTimeAsync(DISCONNECTED_GIVE_UP_MS * 2);
    expect(outcome).toBeUndefined();
  });

  it('honours an abort', async () => {
    state('reconnecting');
    const ac = new AbortController();
    const p = hostRecovery.whenUp(HOST, { signal: ac.signal });
    ac.abort();
    await expect(p).resolves.toBe('aborted');
  });

  it('forgets what the previous backend said when the GUI socket reconnects', async () => {
    state('reconnecting');
    const p = hostRecovery.whenUp(HOST);
    socketHandlers.forEach((h) => h({ status: 'connected', reconnected: true }));
    await expect(p).resolves.toBe('up');
    expect(hostRecovery.isUp(HOST)).toBe(true);
  });
});

describe('run', () => {
  it(`admits ${MAX_CONCURRENT_PER_HOST} recoveries per host at a time`, async () => {
    let running = 0;
    let peak = 0;
    const releases: (() => void)[] = [];
    const job = () => new Promise<void>((resolve) => {
      running++;
      peak = Math.max(peak, running);
      releases.push(() => { running--; resolve(); });
    });
    const runs = Array.from({ length: 6 }, () => hostRecovery.run(HOST, job));
    await vi.advanceTimersByTimeAsync(0);
    expect(running).toBe(MAX_CONCURRENT_PER_HOST);
    while (releases.length > 0) {
      releases.shift()!();
      await vi.advanceTimersByTimeAsync(0);
    }
    await expect(Promise.all(runs)).resolves.toEqual(Array(6).fill('up'));
    expect(peak).toBe(MAX_CONCURRENT_PER_HOST);
  });

  it('does not start work against a host that is down, and starts it when the host is back', async () => {
    state('reconnecting');
    const fn = vi.fn();
    const p = hostRecovery.run(HOST, fn);
    await vi.advanceTimersByTimeAsync(30_000);
    expect(fn).not.toHaveBeenCalled();
    state('connected');
    await expect(p).resolves.toBe('up');
    expect(fn).toHaveBeenCalledTimes(1);
  });

  it('does not run work for a host the backend gave up', async () => {
    state('failed');
    const fn = vi.fn();
    await expect(hostRecovery.run(HOST, fn)).resolves.toBe('failed');
    expect(fn).not.toHaveBeenCalled();
  });

  it('a slow host does not hold back a different host', async () => {
    state('reconnecting');
    const other = vi.fn();
    void hostRecovery.run(HOST, vi.fn());
    await hostRecovery.run('me@buildhost3:22', other);
    expect(other).toHaveBeenCalled();
  });
});

describe('track', () => {
  it('counts sessions being brought back per host, and a release is idempotent', async () => {
    const a = hostRecovery.track(HOST);
    const b = hostRecovery.track(HOST);
    expect(hostRecovery.recoveringOn(HOST)).toBe(2);
    a(); a();
    expect(hostRecovery.recoveringOn(HOST)).toBe(1);
    b();
    expect(hostRecovery.recoveringOn(HOST)).toBe(0);
    expect(hostRecovery.recovering).toEqual({});
    await flush;
  });
});
