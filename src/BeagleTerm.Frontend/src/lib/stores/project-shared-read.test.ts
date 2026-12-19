/**
 * A project's unread notices are one number, read from one place: the daemons' post record as this window follows it
 * (`posts.svelte.ts`). The project summary carries the daemon's count too, but as a snapshot polled every few seconds,
 * so the mini view and the detail panel showed a notice as unread after it was read here, in another window or on the
 * phone, and disagreed with the rail's badge beside them. `countsWithSharedRead` is the wiring this pins.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));
vi.mock('./attention.svelte', () => ({ attentionStore: { request: vi.fn(), clear: vi.fn() } }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: { locateDaemonProcess: () => undefined, locateDaemonProcessPane: () => undefined, desktops: [] }
}));

import { createPostsStore } from './posts.svelte';
import { countsWithSharedRead, countBadges } from '$lib/utils/project-summary';
import type { ProjectCounts, ProjectView } from '$lib/types/project-summary';

const INSTANCE = 'daemon-1';
const KEY = 'origin:github.com/acme/app';
const notice = (id: string, extra: Record<string, unknown> = {}) => ({
  id, projectKey: KEY, projectName: 'app', kind: 'update', severity: 'info', title: `News ${id}`, actions: [],
  from: { processId: 'p-agent', name: 'claude · app', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null, state: 'open', ...extra
});

const counts = (unreadNotices: number): ProjectCounts => ({
  terminals: 1, agents: 0, agentsWorking: 0, agentsNeedsInput: 0, agentsIdle: 0, agentsUnknown: 0, unreadNotices,
  operationsRunning: 0, operationsDone: 0, operationsFailed: 0, operationsCancelled: 0, checksRunning: 0, operationsWithFindings: 0
});
/** The summary as the last poll left it: two unread. */
const view = (hostKeys: string[] = ['local']): Pick<ProjectView, 'key' | 'counts' | 'parts'> => ({
  key: KEY, counts: counts(2),
  parts: hostKeys.map((hostKey) => ({ hostKey, hostLabel: hostKey, summary: {} as ProjectView['parts'][number]['summary'] }))
});

describe('a project’s unread count follows the shared post record', () => {
  let posts: ReturnType<typeof createPostsStore>;

  beforeEach(async () => {
    mockTryRequest.mockReset();
    posts = createPostsStore();
    posts.reset();
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [notice('n1'), notice('n2')], rev: 3, daemonInstanceId: INSTANCE } });
    await posts.refresh('sm1', null);
  });

  it('drops the moment another client reads a notice (post:changed), not at the summary’s next poll', () => {
    expect(countsWithSharedRead(view(), posts).unreadNotices).toBe(2);
    posts.changed({ sessionId: 'sm1', rev: 4, daemonInstanceId: INSTANCE, post: notice('n1', { readAt: '2026-12-01T09:05:00Z' }) });
    expect(countsWithSharedRead(view(), posts).unreadNotices).toBe(1);
    expect(posts.unreadCount(KEY)).toBe(1);
    posts.changed({ sessionId: 'sm1', rev: 5, daemonInstanceId: INSTANCE, post: notice('n2', { readAt: '2026-12-01T09:06:00Z' }) });
    const c = countsWithSharedRead(view(), posts);
    expect(c.unreadNotices).toBe(0);
    expect(countBadges(c).map((b) => b.id)).not.toContain('notices');
  });

  it('drops when this window reads it, and asks the daemon to record it', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    await posts.markRead([posts.find('local', 'n1')!]);
    expect(mockTryRequest).toHaveBeenLastCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['n1'] });
    expect(countsWithSharedRead(view(), posts).unreadNotices).toBe(1);
  });

  it('keeps the summary’s count for a project on a host this window has not listed', () => {
    expect(countsWithSharedRead(view(['local', 'wsl:Ubuntu']), posts).unreadNotices).toBe(2);
  });

  it('counts only the queue: a question dismissed here is read at once, as the daemon records it', async () => {
    mockTryRequest.mockReset();
    mockTryRequest.mockResolvedValueOnce({
      ok: true,
      value: { posts: [notice('q1', { kind: 'action', question: { options: [{ id: 'a', label: 'A' }], recommended: [], multiple: false, freeText: false }, answerable: true })], rev: 7, daemonInstanceId: INSTANCE }
    });
    await posts.refresh('sm1', null);
    expect(posts.unreadCount(KEY)).toBe(1);
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    await posts.dismiss([posts.find('local', 'q1')!]);
    expect(posts.find('local', 'q1')!.readAt).not.toBeNull();
    expect(posts.unreadCount(KEY)).toBe(0);
  });
});
