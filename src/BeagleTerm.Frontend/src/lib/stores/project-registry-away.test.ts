import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', async (orig) => ({ ...(await orig<typeof import('./rpc')>()), tryRequest }));

import { projectRegistry } from './project-registry.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import './host-links.svelte';
import { given } from './given.svelte';

const HOST = 'me@box:22';
const refuse = (code: string) => ({ ok: false, error: { code: 'backend', message: code, payload: { code } } });
const entry = () => projectRegistry.all.find((p) => p.hostKey === HOST)!;
const kept = (p: { id: string; to: string }) => ({ ok: true, value: { item: { id: p.id, kind: 'setting.project-pin', to: p.to, host: 'box', hostNames: [HOST], state: 'waiting', at: '2026-12-01T10:00:00Z' } } });

describe('a pin of a project whose computer is away', () => {
  beforeEach(async () => {
    given.apply({ daemonInstanceId: Math.random(), rev: 1, items: [] });
    tryRequest.mockReset();
    vi.spyOn(sessionManagerStore, 'managersOn').mockReturnValue([{ id: 'sm-box', state: 'connected', connectionKey: HOST }] as never);
    tryRequest.mockResolvedValueOnce({ ok: true, value: { projects: [{ key: 'folder:/w/app', name: 'app', pinned: false, checkouts: [] }] } });
    await projectRegistry.refresh('sm-box', HOST);
    tryRequest.mockClear();
    return () => vi.restoreAllMocks();
  });

  it('is kept with the value the user saw, is shown, and goes back when it is taken back', async () => {
    tryRequest.mockResolvedValueOnce(refuse('unreachable'));
    tryRequest.mockImplementationOnce(async (_m, p) => kept(p));
    expect(await projectRegistry.setPinned(entry(), true)).toBeNull();
    expect(tryRequest.mock.calls[1]).toEqual(['delivery:give', expect.objectContaining({ host: HOST, kind: 'setting.project-pin', to: 'folder:/w/app', data: { seen: ['false'], value: 'true' } })]);
    expect(entry().pinned).toBe(true);
    tryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    expect(await given.takeBack(given.underway[0])).toBeNull();
    expect(entry().pinned).toBe(false);
  });

  it('is kept without asking a host the window has neither a connection nor a tab on', async () => {
    vi.mocked(sessionManagerStore.managersOn).mockReturnValue([]);
    tryRequest.mockImplementationOnce(async (_m, p) => kept(p));
    expect(await projectRegistry.setPinned(entry(), true)).toBeNull();
    expect(tryRequest.mock.calls.map((c) => c[0])).toEqual(['delivery:give']);
    expect(entry().pinned).toBe(true);
  });

  it('is not shown when it could not be kept, and the host’s own no is never kept', async () => {
    tryRequest.mockResolvedValueOnce(refuse('unreachable')).mockResolvedValueOnce(refuse('not-saved'));
    expect(await projectRegistry.setPinned(entry(), true)).toBe('not-saved');
    expect(entry().pinned).toBe(false);
    tryRequest.mockClear();
    tryRequest.mockResolvedValueOnce(refuse('not-found'));
    expect(await projectRegistry.setPinned(entry(), true)).toBe('not-found');
    expect(tryRequest).toHaveBeenCalledTimes(1);
  });
});
