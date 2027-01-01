import { describe, it, expect, vi, beforeEach } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn(async () => ({ ok: true, value: {} })) }));
vi.mock('$lib/stores/rpc', () => ({ tryRequest, RpcError: class extends Error {} }));

import { createGitClient } from './git';

const signalOf = (n: number) => (tryRequest.mock.calls as unknown as Array<[string, unknown, { signal: AbortSignal }]>)[n][2].signal;

describe('createGitClient', () => {
  beforeEach(() => tryRequest.mockClear());

  it('freezing or closing ends its calls, and none with a signal of its own', async () => {
    const client = createGitClient({ sessionManagerId: 's', repoPath: '/work/x' });
    const own = new AbortController();
    void client.call('git:status');
    void client.call('git:fetch', {}, { signal: own.signal });
    client.disconnect();
    client.dispose();
    expect(signalOf(0).aborted).toBe(true);
    expect(signalOf(1).aborted).toBe(false);

    expect((await client.call('git:status')).ok).toBe(false);
    expect(tryRequest).toHaveBeenCalledTimes(2);
    // The second step of a pull whose panel was closed during the first.
    expect((await client.call('git:pull', {}, { signal: own.signal })).ok).toBe(true);
  });
});
