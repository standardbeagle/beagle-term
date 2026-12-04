import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

const attention = vi.hoisted(() => ({ request: vi.fn(), clear: vi.fn() }));
vi.mock('./attention.svelte', () => ({ attentionStore: attention }));

const located = vi.hoisted(() => new Map<string, { desktopId: string; desktopName?: string }>());
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    locateDaemonProcess: (id: string) => located.get(id),
    locateDaemonProcessPane: () => undefined,
    desktops: []
  }
}));

import { notices, parseNotice } from './notices.svelte';
import { windowEffectOf } from '$lib/components/rail/ProjectNotices.svelte';

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  projectKey: 'origin:github.com/acme/app',
  projectName: 'app',
  kind: 'update',
  severity: 'info',
  title: `title ${id}`,
  actions: [],
  from: { processId: 'p-agent', name: 'claude · app', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z',
  updatedAt: '2026-12-01T09:00:00Z',
  readAt: null,
  ...extra
});

async function listed(sm: string, host: string | null, list: unknown[]) {
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { notices: list } });
  await notices.refresh(sm, host);
}

describe('notices', () => {
  beforeEach(() => {
    notices.reset();
    mockTryRequest.mockReset();
    attention.request.mockReset();
    attention.clear.mockReset();
    located.clear();
  });

  it("qualifies a host's key the way the Projects lens keys a project, and merges an origin across hosts", async () => {
    await listed('sm-local', null, [wire('a')]);
    await listed('sm-haam', 'u@haam:22', [wire('b', { updatedAt: '2026-12-01T10:00:00Z' }), wire('c', { projectKey: 'folder:/w/notes', projectName: 'notes' })]);

    expect(notices.forProject('origin:github.com/acme/app').map((n) => n.id)).toEqual(['b', 'a']);
    expect(notices.forProject('folder:u@haam:22|/w/notes').map((n) => n.id)).toEqual(['c']);
    expect(notices.unreadCount('origin:github.com/acme/app')).toBe(2);
    expect(mockTryRequest).toHaveBeenCalledWith('notice:list', { sessionManagerId: 'sm-haam' });
  });

  it('applies changes and removals heard from a host, and ignores frames from a manager it never listed', async () => {
    await listed('sm1', null, []);
    notices.changed({ sessionId: 'sm1', notice: wire('a') });
    notices.changed({ sessionId: 'sm-unknown', notice: wire('z') });
    expect(notices.all.map((n) => n.id)).toEqual(['a']);
    notices.changed({ sessionId: 'sm1', notice: wire('a', { readAt: '2026-12-01T09:05:00Z' }) });
    expect(notices.unread).toEqual([]);
    notices.removed({ sessionId: 'sm1', ids: ['a'] });
    expect(notices.all).toEqual([]);
  });

  it('marks read and dismisses through the host it came from', async () => {
    await listed('sm1', null, [wire('a'), wire('b')]);
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await notices.markRead(notices.all);
    expect(mockTryRequest).toHaveBeenLastCalledWith('notice:read', { sessionManagerId: 'sm1', ids: expect.arrayContaining(['a', 'b']) });
    expect(notices.unread).toEqual([]);

    await notices.dismiss(notices.forProject('origin:github.com/acme/app'));
    expect(mockTryRequest).toHaveBeenLastCalledWith('notice:dismiss', { sessionManagerId: 'sm1', ids: expect.arrayContaining(['a', 'b']) });
    expect(notices.all).toEqual([]);
  });

  it("keeps a notice the host refused to dismiss, and says why", async () => {
    await listed('sm1', null, [wire('a')]);
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'Only the user\'s window can do that' } });
    expect(await notices.dismiss(notices.all)).toMatch(/window/);
    expect(notices.all).toHaveLength(1);
  });

  it("raises attention on the poster's desktop for an unread action notice, and puts it down when read", async () => {
    located.set('p-agent', { desktopId: 'd1', desktopName: 'Work' });
    await listed('sm1', null, [wire('a', { kind: 'action', title: 'Approve the deploy?' }), wire('b')]);
    expect(attention.request).toHaveBeenCalledTimes(1);
    expect(attention.request).toHaveBeenCalledWith('d1', 'notice:a', 'Approve the deploy?', expect.objectContaining({ kind: 'needs-input', desktopName: 'Work' }));

    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await notices.markRead(notices.all);
    expect(attention.clear).toHaveBeenCalledWith('d1', 'notice:a');
  });

  it('opens a project queue on request, numbering each request so the rail can follow it', () => {
    notices.openPanel('origin:github.com/acme/app', 'a');
    const first = notices.panel!.seq;
    notices.openPanel('origin:github.com/acme/app', 'a');
    expect(notices.panel).toMatchObject({ windowKey: 'origin:github.com/acme/app', noticeId: 'a', seq: first + 1 });
    notices.closePanel();
    expect(notices.panel).toBeNull();
  });

  it('parses a wire record defensively', () => {
    expect(parseNotice(null, 'local', 'sm')).toBeNull();
    expect(parseNotice({ id: 'x' }, 'local', 'sm')).toBeNull();
    const n = parseNotice({ id: 'x', projectKey: 'repo:/w/a', kind: 'shout', severity: 'fatal', actions: [{ id: 'go' }, { id: 'ok', label: 'OK' }] }, 'local', 'sm')!;
    expect(n.kind).toBe('update');
    expect(n.severity).toBe('info');
    expect(n.windowKey).toBe('local:local|/w/a');
    expect(n.actions).toEqual([{ id: 'ok', label: 'OK', effect: 'event' }]);
  });
});

describe('windowEffectOf', () => {
  it('opens a file (with its line) and leaves every other effect to the poster', () => {
    expect(windowEffectOf('open-file:/src/a.ts:12')).toEqual({ open: 'file', path: '/src/a.ts', line: 12 });
    expect(windowEffectOf('open-file:/src/a.ts')).toEqual({ open: 'file', path: '/src/a.ts', line: null });
    expect(windowEffectOf('open-file:C:\\w\\a.ts')).toEqual({ open: 'file', path: 'C:\\w\\a.ts', line: null });
    expect(windowEffectOf('command:make deploy')).toBeNull();
    expect(windowEffectOf('open-panel:checks')).toBeNull();
    expect(windowEffectOf('event')).toBeNull();
  });
});
