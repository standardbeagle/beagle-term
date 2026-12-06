import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));
vi.mock('./messages', () => ({
  on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: vi.fn(), getConnectionStatus: () => 'connected'
}));
// The posts store asks it where an asking post's terminal is; nothing here is on a desktop.
vi.mock('./desktop.svelte', () => ({ desktopStore: { locateDaemonProcess: () => undefined } }));
vi.mock('./session-manager-gone', () => ({ onSessionManagerGone: () => () => {} }));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: () => ({ connectionKey: 'local' }) }
}));

import { reviews } from './reviews.svelte';
import { surfaces } from './surfaces.svelte';

const entry = (archiveId: string, over: Record<string, unknown> = {}) => ({
  archiveId, id: 'plan', ownerProcessId: 'p1', emitter: { name: 'claude' }, kind: 'markdown', title: 'Plan ' + archiveId,
  outcome: 'submitted', actionId: 'approve', actionLabel: 'Approve', cwd: '/src/app',
  repo: { state: 'repo', root: '/src/app', originUrl: 'github.com/acme/app' },
  askedAt: '2026-12-01T10:00:00Z', closedAt: '2026-12-01T10:05:00Z', ...over
});

describe('reviews', () => {
  beforeEach(() => {
    reviews.reset();
    surfaces.reset();
    mockTryRequest.mockReset();
  });

  it("reads a host's archive on connect, and holds an entry once however many tabs reach it", async () => {
    mockTryRequest.mockResolvedValue({ ok: true, value: { entries: [entry('rv-1'), entry('rv-2', { closedAt: '2026-12-01T11:00:00Z' })] } });
    await reviews.refresh('sm1');
    expect(mockTryRequest).toHaveBeenCalledWith('surface:listArchive', { sessionManagerId: 'sm1' });
    await reviews.refresh('sm2');
    expect(reviews.archive.map((a) => a.archiveId)).toEqual(['rv-2', 'rv-1']);
  });

  it('files a submitted review as it is announced, and drops one the host evicted', () => {
    reviews.archived({ sessionId: 'sm1', entry: entry('rv-1') });
    reviews.archived({ sessionId: 'sm2', entry: entry('rv-1') });
    expect(reviews.archive).toHaveLength(1);
    reviews.archiveRemoved({ sessionId: 'sm1', archiveIds: ['rv-1'] });
    expect(reviews.archive).toEqual([]);
  });

  it('ignores an announcement with no host or no entry', () => {
    reviews.archived({ entry: entry('rv-1') });
    reviews.archived({ sessionId: 'sm1', entry: { archiveId: 'x' } });
    expect(reviews.archive).toEqual([]);
  });

  it("replaces a host's copy on a re-read, keeping what another tab still reaches", async () => {
    reviews.archived({ sessionId: 'sm1', entry: entry('rv-1') });
    reviews.archived({ sessionId: 'sm2', entry: entry('rv-2') });
    mockTryRequest.mockResolvedValue({ ok: true, value: { entries: [] } });
    await reviews.refresh('sm1');
    expect(reviews.archive.map((a) => a.archiveId)).toEqual(['rv-2']);
  });

  it('groups pending and archived reviews by project', () => {
    surfaces.changed({ sessionId: 'sm1', surface: {
      id: 'q', ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', data: {}, actions: [], state: 'fresh', seq: 1,
      review: { state: 'pending', since: '2026-12-01T12:00:00Z', repo: { state: 'repo', root: '/src/app', originUrl: 'github.com/acme/app' } }
    } });
    reviews.archived({ sessionId: 'sm1', entry: entry('rv-1') });
    const [g] = reviews.groups;
    expect(g.key).toBe('origin:github.com/acme/app');
    expect(g.pending.map((p) => p.surface.id)).toEqual(['q']);
    expect(g.archived.map((a) => a.archiveId)).toEqual(['rv-1']);
  });

  it('opens an archived review whole, page and all, and says why when it cannot', async () => {
    reviews.archived({ sessionId: 'sm1', entry: entry('rv-1') });
    const [a] = reviews.archive;
    mockTryRequest.mockResolvedValue({ ok: true, value: { entry: entry('rv-1', { data: { markdown: '# Plan' } }) } });
    expect(await reviews.open(a)).toBeNull();
    expect(mockTryRequest).toHaveBeenLastCalledWith('surface:getArchived', { sessionManagerId: 'sm1', archiveId: 'rv-1' });
    expect(reviews.viewing?.data).toEqual({ markdown: '# Plan' });

    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'No such review' } });
    expect(await reviews.open(a)).toBe('No such review');
    reviews.close();
    expect(reviews.viewing).toBeNull();
  });
});
