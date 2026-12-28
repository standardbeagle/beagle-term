import { describe, it, expect, vi } from 'vitest';

const { load } = vi.hoisted(() => ({ load: vi.fn() }));
vi.mock('$lib/utils/load-retry', () => ({ loadWithRetry: () => load() }));

import { pairedTransport } from './paired-transport';

describe('pairedTransport', () => {
  it('a start whose wire did not load is not taken for started: the next one loads it', async () => {
    const setConnectGate = vi.fn();
    const tryRequest = vi.fn(async () => ({ ok: true, value: {} }));
    load
      .mockRejectedValueOnce(new Error('Failed to fetch dynamically imported module'))
      .mockResolvedValue({ messageBridge: { setConnectGate }, tryRequest });
    const transport = pairedTransport(async () => 'ok');

    await expect(transport.start()).rejects.toThrow('Failed to fetch');
    expect(await transport.start()).toEqual({ kind: 'ready' });
    expect(setConnectGate).toHaveBeenCalledOnce();
    await transport.request('post:list');
    expect(tryRequest).toHaveBeenCalledOnce();

    // Started: another start asks for the session only.
    expect(await transport.start()).toEqual({ kind: 'ready' });
    expect(setConnectGate).toHaveBeenCalledOnce();
  });
});
