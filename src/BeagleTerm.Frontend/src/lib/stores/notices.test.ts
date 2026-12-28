import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

const bus = vi.hoisted(() => new Map<string, Set<(p: unknown) => void>>());
vi.mock('./messages', async (orig) => ({
  ...(await orig<typeof import('./messages')>()),
  on: (type: string, h: (p: unknown) => void) => {
    bus.set(type, (bus.get(type) ?? new Set()).add(h));
    return () => bus.get(type)?.delete(h);
  }
}));
const emit = (type: string, p: unknown) => bus.get(type)?.forEach((h) => h(p));

const attention = vi.hoisted(() => ({ request: vi.fn(), clear: vi.fn() }));
vi.mock('./attention.svelte', () => ({ attentionStore: attention }));

const located = vi.hoisted(() => new Map<string, { desktopId: string; desktopName?: string }>());
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    locateDaemonProcess: (id: string) => located.get(id),
    locateDaemonProcessPane: () => undefined,
    desktops: [],
    activeDesktopId: 'desk-1'
  }
}));

import { notices, parsePost, MAX_GONE_NOTICES } from './posts.svelte';
import { noticeColumn } from './notice-column.svelte';
import { given } from './given.svelte';
import { surfaces, type Surface } from './surfaces.svelte';
import { hostLinks } from './host-links.svelte';
import { windowEffectOf } from '$lib/components/rail/ProjectNotices.svelte';
import { noticeHeadline, noticeTldr } from '$lib/utils/notice-acts';
import { askedAs, ownActs } from '$lib/utils/question-hold.svelte';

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
    await listed('sm-widgetco', 'u@widgetco:22', [wire('b', { updatedAt: '2026-12-01T10:00:00Z' }), wire('c', { projectKey: 'folder:/w/notes', projectName: 'notes' })]);

    expect(notices.forProject('origin:github.com/acme/app').map((n) => n.id)).toEqual(['b', 'a']);
    expect(notices.forProject('folder:u@widgetco:22|/w/notes').map((n) => n.id)).toEqual(['c']);
    expect(notices.unreadCount('origin:github.com/acme/app')).toBe(2);
    expect(mockTryRequest).toHaveBeenCalledWith('post:list', { sessionManagerId: 'sm-widgetco' });
  });

  describe('the default list is what is unread or still needs the user', () => {
    const key = 'origin:github.com/acme/app';
    const read = { readAt: '2026-12-01T09:30:00Z' };
    const ids = (l: ReadonlyArray<{ id: string }>) => l.map((n) => n.id).sort();

    it('drops a read notice to Earlier and deletes nothing; a read question or call to act stays until it is settled', async () => {
      noticeColumn.reset();
      await listed('sm', null, [
        wire('unread'), wire('read', read),
        wire('asked', { ...read, question: { options: [], recommended: [], multiple: false, freeText: true }, answerable: true }),
        wire('answered', { ...read, question: { options: [], recommended: [], multiple: false, freeText: true }, answerable: false, state: 'answered' }),
        wire('act', { ...read, kind: 'action' }),
        wire('acted', { ...read, kind: 'action', resolved: { reason: 'pressed', at: '2026-12-01T09:40:00Z' } })
      ]);
      expect(ids(notices.listsFor(key).current)).toEqual(['act', 'asked', 'unread']);
      expect(ids(notices.listsFor(key).earlier)).toEqual(['acted', 'answered', 'read']);
      expect(notices.forProject(key)).toHaveLength(6);
    });

    it('keeps the one being read in place until its column closes or moves on', async () => {
      noticeColumn.reset();
      await listed('sm', null, [wire('a'), wire('b')]);
      const a = notices.find('local', 'a')!;
      noticeColumn.open(a);
      mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
      await notices.markRead([a]);
      expect(ids(notices.listsFor(key).current)).toEqual(['a', 'b']);
      noticeColumn.open(notices.find('local', 'b')!);
      expect(ids(notices.listsFor(key).current)).toEqual(['b']);
      noticeColumn.open(notices.find('local', 'a')!);
      noticeColumn.close();
      expect(ids(notices.listsFor(key).earlier)).toEqual(['a']);
    });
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
    expect(mockTryRequest).toHaveBeenLastCalledWith('post:read', { sessionManagerId: 'sm1', ids: expect.arrayContaining(['a', 'b']) });
    expect(notices.unread).toEqual([]);

    await notices.dismiss(notices.forProject('origin:github.com/acme/app'));
    expect(mockTryRequest).toHaveBeenLastCalledWith('post:dismiss', {
      sessionManagerId: 'sm1', ids: expect.arrayContaining(['a', 'b']), versions: { a: '2026-12-01T09:00:00Z', b: '2026-12-01T09:00:00Z' }
    });
    expect(notices.all).toEqual([]);
  });

  it('opening takes what only informs off the Inbox; a question stays until the user puts it away', async () => {
    const question = { kind: 'action', answerable: true, waits: 'new', cleared: false, question: { options: [{ id: 'a', label: 'A' }], multiple: false, freeText: false } };
    await listed('sm1', null, [wire('news', { cleared: false }), wire('ask', question)]);
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    const ids = () => notices.inInbox.map((n) => n.id).sort();
    expect(ids()).toEqual(['ask', 'news']);

    await notices.markRead(notices.all);
    expect(ids()).toEqual(['ask']);
    expect(notices.find('local', 'ask')).toMatchObject({ waits: 'seen', cleared: false });
    // The host says the same: opened, and still listed.
    notices.changed({ sessionId: 'sm1', notice: wire('ask', { ...question, readAt: '2026-12-01T09:05:00Z', waits: 'seen' }) });
    expect(ids()).toEqual(['ask']);

    await notices.clear(notices.inInbox);
    expect(mockTryRequest).toHaveBeenLastCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['ask'], clear: true, versions: { ask: '2026-12-01T09:00:00Z' } });
    expect(ids()).toEqual([]);
    expect(notices.find('local', 'ask')).toMatchObject({ answerable: true, waits: 'seen' });
  });

  it('lists a question again when its host refused to put it away', async () => {
    await listed('sm1', null, [wire('ask', { kind: 'action', answerable: true, waits: 'seen', readAt: '2026-12-01T09:05:00Z', cleared: false })]);
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'No answer from the host' } });
    expect(await notices.clear(notices.inInbox)).toMatch(/No answer/);
    expect(notices.inInbox.map((n) => n.id)).toEqual(['ask']);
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

  it('finds a notice by host and id, and knows which hosts have listed', async () => {
    expect(notices.listed('local')).toBe(false);
    await listed('sm1', null, [wire('a')]);
    expect(notices.listed('local')).toBe(true);
    expect(notices.listed('u@widgetco:22')).toBe(false);
    expect(notices.find('local', 'a')?.title).toBe('title a');
    expect(notices.find('u@widgetco:22', 'a')).toBeUndefined();
  });

  it('remembers the last copy of a notice that left, and why: withdrawn, dismissed, or gone from a re-list', async () => {
    await listed('sm1', null, [wire('a'), wire('b'), wire('c')]);
    notices.removed({ sessionId: 'sm1', ids: ['a'], reason: 'withdrawn' });
    expect(notices.find('local', 'a')).toBeUndefined();
    expect(notices.gone('local', 'a')).toMatchObject({ reason: 'withdrawn', notice: { id: 'a', title: 'title a' } });

    mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    await notices.dismiss([notices.find('local', 'b')!]);
    expect(notices.gone('local', 'b')?.reason).toBe('dismissed');

    // c left while this window was not listening.
    await listed('sm1', null, []);
    expect(notices.gone('local', 'c')?.reason).toBe('removed');
    // A reason the window does not know is still a removal.
    notices.changed({ sessionId: 'sm1', notice: wire('d') });
    notices.removed({ sessionId: 'sm1', ids: ['d'], reason: 'something-new' });
    expect(notices.gone('local', 'd')?.reason).toBe('removed');
  });

  it('a notice re-posted under its id (by key) is live again, not gone', async () => {
    await listed('sm1', null, [wire('a')]);
    notices.removed({ sessionId: 'sm1', ids: ['a'], reason: 'withdrawn' });
    notices.changed({ sessionId: 'sm1', notice: wire('a', { title: 'again' }) });
    expect(notices.gone('local', 'a')).toBeUndefined();
    expect(notices.find('local', 'a')?.title).toBe('again');
  });

  it('bounds what it remembers of removed notices', async () => {
    const many = Array.from({ length: MAX_GONE_NOTICES + 5 }, (_, i) => wire(`n${i}`));
    await listed('sm1', null, many);
    notices.removed({ sessionId: 'sm1', ids: many.map((n) => n.id), reason: 'dismissed' });
    expect(notices.gone('local', 'n0')).toBeUndefined();
    expect(notices.gone('local', `n${MAX_GONE_NOTICES + 4}`)?.reason).toBe('dismissed');
  });

  it('parses a wire record defensively', () => {
    expect(parsePost(null, 'local', 'sm')).toBeNull();
    expect(parsePost({ id: 'x' }, 'local', 'sm')).toBeNull();
    const n = parsePost({ id: 'x', projectKey: 'repo:/w/a', kind: 'shout', severity: 'fatal', actions: [{ id: 'go' }, { id: 'ok', label: 'OK' }] }, 'local', 'sm')!;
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
    expect(windowEffectOf('open-terminal:p7')).toEqual({ open: 'terminal', processId: 'p7' });
    expect(windowEffectOf('command:make deploy')).toBeNull();
    expect(windowEffectOf('open-panel:checks')).toBeNull();
    expect(windowEffectOf('event')).toBeNull();
  });
});

describe('a notice in a narrow place: headline and TL;DR, never the body', () => {
  const n = (r: Record<string, unknown>) => parsePost({ id: 'x', projectKey: 'repo:/w/a', ...r }, 'local', 'sm')!;

  it('carries the summary from the wire', () => {
    expect(n({ summary: 'Green; two flakes.' }).summary).toBe('Green; two flakes.');
    expect(n({}).summary).toBeNull();
  });

  it('the TL;DR is the summary under a title, and nothing without one', () => {
    expect(noticeTldr(n({ title: 'Gate', summary: 'Green; two flakes.', body: 'long' }))).toBe('Green; two flakes.');
    expect(noticeTldr(n({ title: 'Gate', body: 'the whole report' }))).toBeNull();
    expect(noticeTldr(n({ title: 'Same', summary: 'Same' }))).toBeNull();
    // No title: the summary IS the headline, not repeated under it.
    expect(noticeHeadline(n({ summary: 'Green; two flakes.', body: 'long' }))).toBe('Green; two flakes.');
    expect(noticeTldr(n({ summary: 'Green; two flakes.', body: 'long' }))).toBeNull();
  });

  it('falls back to notice:list on a host whose daemon predates posts, and acts on it with notice:*', async () => {
    mockTryRequest
      .mockResolvedValueOnce({ ok: false, error: { message: 'This host does not keep notices yet', payload: { code: 'unsupported' } } })
      .mockResolvedValueOnce({ ok: true, value: { notices: [wire('a')] } });
    await notices.refresh('sm-old', 'u@old:22');
    expect(mockTryRequest.mock.calls.map((c) => c[0])).toEqual(['post:list', 'notice:list']);
    expect(notices.keepsPosts('u@old:22')).toBe(false);
    expect(await notices.whenListed('sm-old')).toBe('notices');
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    await notices.markRead(notices.all);
    expect(mockTryRequest).toHaveBeenLastCalledWith('notice:read', { sessionManagerId: 'sm-old', ids: ['a'] });
  });

  describe('an answer while its host is away', () => {
    const HOST = 'u@away:22';
    const question = { options: [{ id: 'pg', label: 'Postgres' }], recommended: [], multiple: false, freeText: true };
    const refuse = (code: string, message = code) => ({ ok: false, error: { code: 'backend', message, payload: { code } } });
    const item = (id: string) => ({ id, kind: 'answer', to: 'q', host: 'away', hostNames: [HOST], state: 'waiting', at: '2026-12-01T10:00:00Z' });
    const ROUTE = `host:${HOST}`;
    const leaves = () => emit('host:unlinked', { sessionManagerId: ROUTE, connectionKey: HOST });

    // Connected, and with no tab here: no session manager is on it.
    beforeEach(async () => {
      given.apply({ daemonInstanceId: Math.random(), rev: 1, items: [] });
      const posts = [
        wire('q', { kind: 'action', question, answerable: true }),
        wire('r', { kind: 'action', answerable: true, round: { protocol: 'question', id: 'round-1', state: 'open', questions: [{ id: 'a', kind: 'text', prompt: 'A?' }] } }),
        wire('s', { kind: 'action', answerable: true, surface: { id: 'form', kind: 'form', placement: 'inline', actions: [{ id: 'send', label: 'Send', effect: { type: 'event' } }] } }),
        wire('v', { kind: 'action', answerable: true, surface: { id: 'page', kind: 'frame', placement: 'inline', actions: [{ id: 'send', label: 'Send', effect: { type: 'event' } }] } })
      ];
      // By method: other stores list a linked host too, in no order this test may lean on.
      const replies: Record<string, unknown> = { 'host:links': { links: [{ sessionManagerId: ROUTE, connectionKey: HOST, epoch: 1 }] }, 'post:list': { posts } };
      mockTryRequest.mockReset();
      mockTryRequest.mockImplementation(async (m) => ({ ok: true, value: replies[m] ?? {} }));
      hostLinks.start();
      await vi.waitFor(() => expect(notices.find(HOST, 'q')).toBeDefined());
      mockTryRequest.mockReset();
      return () => {
        hostLinks.stop();
        hostLinks.reset();
        notices.reset();
      };
    });

    it('is given live while the window is connected to the host, with no tab there, and waits once that connection is gone', async () => {
      const form = { sessionManagerId: ROUTE, ownerProcessId: 'p-agent', id: 'form', kind: 'form' } as Surface;
      mockTryRequest.mockResolvedValue({ ok: true, value: {} });
      expect(await notices.answer(notices.find(HOST, 'q')!, { choices: ['pg'] })).toBeNull();
      expect(await surfaces.act(form, 'send', { size: 'l' })).toBeNull();
      expect(mockTryRequest.mock.calls.map((c) => [c[0], c[1].sessionManagerId, c[1].id])).toEqual([['post:answer', ROUTE, 'q'], ['post:answer', ROUTE, 's']]);
      expect(given.underway).toEqual([]);

      leaves();
      mockTryRequest.mockClear();
      mockTryRequest.mockImplementation(async (_m, p) => ({ ok: true, value: { item: { ...item(p.id), to: p.to } } }));
      expect(await notices.answer(notices.find(HOST, 'q')!, { choices: ['pg'] })).toBeNull();
      expect(await surfaces.act(form, 'send', { size: 'l' })).toBeNull();
      expect(mockTryRequest.mock.calls.map((c) => [c[0], c[1].to])).toEqual([['delivery:give', 'q'], ['delivery:give', 's']]);
      expect(given.underway.map((i) => i.to).sort()).toEqual(['q', 's']);
    });

    it('is listed from this computer for each connection to it, with no tab here', async () => {
      const here = (epoch: number) => ({ sessionManagerId: 'host:local', connectionKey: 'local', epoch });
      const asked = () => mockTryRequest.mock.calls.filter((c) => c[0] === 'delivery:given').length;
      mockTryRequest.mockImplementation(async (m) => ({ ok: true, value: m === 'delivery:given' ? { daemonInstanceId: 'here', rev: 1, items: [{ ...item('d-1'), state: 'waiting' }] } : {} }));
      emit('host:linked', here(1));
      await vi.waitFor(() => expect(given.underway.map((i) => i.id)).toEqual(['d-1']));
      emit('host:linked', here(2));
      expect(asked()).toBe(2);
      await notices.whenListed('host:local');
    });

    it('is kept at once when the host is known to be away, and the question no longer asks', async () => {
      leaves();
      mockTryRequest.mockImplementationOnce(async (_m, p) => ({ ok: true, value: { item: item(p.id) } }));
      expect(await notices.answer(notices.find(HOST, 'q')!, { choices: ['pg'] })).toBeNull();
      expect(mockTryRequest.mock.calls.map((c) => c[0])).toEqual(['delivery:give']);
      expect(mockTryRequest.mock.calls[0][1]).toMatchObject({ host: HOST, kind: 'answer', to: 'q', data: { seen: '2026-12-01T09:00:00Z', choices: ['pg'] } });
      expect(notices.questions.map((p) => p.id)).not.toContain('q');
      // A second one is not given beside it.
      expect(await notices.answer(notices.find(HOST, 'q')!, { choices: ['pg'] })).toMatch(/answered this already/);
      expect(mockTryRequest).toHaveBeenCalledTimes(1);
    });

    it('that got no reply is kept under the same id, so the host can tell the repeat', async () => {
      mockTryRequest.mockResolvedValueOnce(refuse('unreachable'));
      mockTryRequest.mockImplementationOnce(async (_m, p) => ({ ok: true, value: { item: item(p.id) } }));
      expect(await notices.answer(notices.find(HOST, 'q')!, { text: 'x' })).toBeNull();
      const [live, kept] = mockTryRequest.mock.calls;
      expect([live[0], kept[0]]).toEqual(['post:answer', 'delivery:give']);
      expect(kept[1].id).toBe(live[1].answerId);
    });

    it('that the host refused is never kept', async () => {
      mockTryRequest.mockResolvedValueOnce(refuse('bad-answer', 'Choose one'));
      expect(await notices.answer(notices.find(HOST, 'q')!, { text: 'x' })).toBe('Choose one');
      expect(mockTryRequest).toHaveBeenCalledTimes(1);
    });

    it('to a program’s own question is not sent and not kept', async () => {
      leaves();
      expect(await notices.answer(notices.find(HOST, 'r')!, { answers: {} })).toMatch(/^Not sent: .* is away\. Send it again when it is connected$/);
      expect(mockTryRequest).not.toHaveBeenCalled();
    });

    it('to a program’s own question that was tried and got no reply is not called unsent, and not kept', async () => {
      mockTryRequest.mockResolvedValueOnce(refuse('unreachable'));
      expect(await notices.answer(notices.find(HOST, 'r')!, { answers: {} })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
      expect(mockTryRequest.mock.calls.map((c) => c[0])).toEqual(['post:answer']);
    });

    it('that was tried and got no reply is not called unsent, here or on a host whose answer could not be kept either', async () => {
      const q = notices.find(HOST, 'q')!;
      const silent = { ok: false, error: { code: 'timeout', message: 'no reply', payload: undefined } };
      mockTryRequest.mockResolvedValueOnce(silent);
      expect(await notices.answer({ ...q, hostKey: 'local' }, { choices: ['pg'] })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
      expect(mockTryRequest).toHaveBeenCalledTimes(1);
      mockTryRequest.mockClear();
      mockTryRequest.mockResolvedValueOnce(silent).mockResolvedValueOnce(refuse('looks-secret', 'This looks like it holds a key'));
      expect(await notices.answer(q, { choices: ['pg'] })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
      expect(mockTryRequest.mock.calls.map((c) => c[0])).toEqual(['post:answer', 'delivery:give']);
      // This page's own link dropped: after the answer went, and while it was still held here.
      mockTryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'disconnected', message: 'dropped', payload: undefined } });
      expect(await notices.answer(q, { choices: ['pg'] })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
      mockTryRequest.mockResolvedValueOnce({ ok: false, error: { code: 'timeout', message: 'it never went', payload: { code: 'link-down' } } });
      expect(await notices.answer(q, { choices: ['pg'] })).toBe('it never went');
    });

    it('shows why nothing was kept, and the question still asks', async () => {
      leaves();
      mockTryRequest.mockResolvedValueOnce(refuse('looks-secret', 'This looks like it holds a key'));
      expect(await notices.answer(notices.find(HOST, 'q')!, { text: 'x' })).toBe('This looks like it holds a key');
      expect(notices.find(HOST, 'q')!.answerable).toBe(true);
    });

    it('in a form is the answer to its post; one part of an answer is not', async () => {
      leaves();
      const form = { sessionManagerId: ROUTE, ownerProcessId: 'p-agent', id: 'form', kind: 'form' } as Surface;
      mockTryRequest.mockImplementationOnce(async (_m, p) => ({ ok: true, value: { item: { ...item(p.id), to: 's' } } }));
      expect(await surfaces.act(form, 'send', { size: 'l' })).toBeNull();
      expect(mockTryRequest.mock.calls[0]).toEqual(['delivery:give', expect.objectContaining({ to: 's', data: expect.objectContaining({ actionId: 'send', values: { size: 'l' } }) })]);
      expect(await surfaces.act(form, 'upload', { part: 1 }, { partial: true })).toMatch(/^Not sent: /);
      expect(mockTryRequest).toHaveBeenCalledTimes(1);
    });

    it('to a card that is no post is called unsent while its host is away, and tried once it is back', async () => {
      const card = { sessionManagerId: ROUTE, ownerProcessId: 'p-agent', id: 'no-post', kind: 'frame' } as Surface;
      mockTryRequest.mockResolvedValue(refuse('unreachable'));
      expect(await surfaces.act(card, 'send')).toMatch(/has not confirmed it, so it may or may not have arrived$/);
      expect(mockTryRequest.mock.calls.map((c) => c[0])).toEqual(['surface:action']);
      leaves();
      mockTryRequest.mockClear();
      expect(await surfaces.act(card, 'send')).toMatch(/^Not sent: /);
      expect(mockTryRequest).not.toHaveBeenCalled();
      mockTryRequest.mockResolvedValue({ ok: true, value: {} });
      emit('host:linked', { sessionManagerId: ROUTE, connectionKey: HOST, epoch: 2 });
      expect(await surfaces.act(card, 'send')).toBeNull();
      expect(mockTryRequest).toHaveBeenCalledWith('surface:action', expect.objectContaining({ id: 'no-post' }));
    });

    it('on the page of a post is the user’s own press only when it was not refused', async () => {
      const page = { sessionManagerId: ROUTE, ownerProcessId: 'p-agent', id: 'page', kind: 'frame' } as Surface;
      const as = askedAs(notices.find(HOST, 'v')!);
      mockTryRequest.mockResolvedValue(refuse('queue-full', 'It is full'));
      expect(await surfaces.act(page, 'send')).toBe('It is full');
      expect(ownActs.has(as)).toBe(false);
      leaves();
      expect(await surfaces.act(page, 'send')).toMatch(/^Not sent: /);
      expect(ownActs.has(as)).toBe(false);
      mockTryRequest.mockResolvedValue({ ok: true, value: {} });
      emit('host:linked', { sessionManagerId: ROUTE, connectionKey: HOST, epoch: 2 });
      expect(await surfaces.act(page, 'send')).toBeNull();
      expect(ownActs.has(as)).toBe(true);
    });
  });

  it('answers a question in place, and a dismissed question stays as the closed record, out of the queue', async () => {
    const question = { options: [{ id: 'pg', label: 'Postgres' }, { id: 'sqlite', label: 'SQLite' }], recommended: ['pg'], multiple: false, freeText: false };
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [wire('q', { kind: 'action', question, answerable: true }), wire('r', { kind: 'action', question, answerable: true })] } });
    await notices.refresh('sm1', null);
    expect(notices.questions.map((p) => p.id).sort()).toEqual(['q', 'r']);

    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { post: wire('q', { kind: 'action', question, state: 'answered', answer: { choices: ['pg'], via: 'event', at: 'x' } }) } });
    expect(await notices.answer(notices.find('local', 'q')!, { choices: ['pg'], text: '  ' })).toBeNull();
    expect(mockTryRequest).toHaveBeenLastCalledWith('post:answer', { sessionManagerId: 'sm1', id: 'q', choices: ['pg'], seen: expect.any(String), answerId: expect.stringMatching(/^d-[0-9a-f]{32}$/) });
    expect(notices.find('local', 'q')!.state).toBe('answered');
    const closedHere = () => notices.closed.map((p) => p.id).filter((id) => id === 'q' || id === 'r').sort();
    expect(closedHere()).toEqual(['q']);

    mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    await notices.dismiss([notices.find('local', 'r')!]);
    expect(notices.all.map((p) => p.id).filter((id) => id === 'q' || id === 'r')).toEqual(['q']);
    expect(notices.find('local', 'r')).toMatchObject({ state: 'dismissed' });
    expect(closedHere()).toEqual(['q', 'r']);
  });

  it('applies post:changed for a host that keeps posts', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [] } });
    await notices.refresh('sm1', null);
    expect(notices.keepsPosts('local')).toBe(true);
    notices.changed({ sessionId: 'sm1', post: wire('p', { surface: { id: 'plan', kind: 'markdown', actions: [] }, answerable: true }) });
    expect(notices.find('local', 'p')?.surface?.id).toBe('plan');
  });
});

/** post:list answers and post:changed frames are two ways nothing orders; revisions say which is newer. */
describe('a listing older than a change', () => {
  beforeEach(() => {
    notices.reset();
    mockTryRequest.mockReset();
  });
  const at = (rev: number, ...posts: unknown[]) => ({ ok: true, value: { posts, daemonInstanceId: 'd', rev } });
  const frame = (rev: number, id: string) => notices.changed({ sessionManagerId: 'sm', daemonInstanceId: 'd', rev, post: wire(id) });
  const ids = () => notices.forProject('origin:github.com/acme/app').map((n) => n.id).sort();
  const settle = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); };

  it('a question posted while the host is being listed again is not lost', async () => {
    mockTryRequest.mockResolvedValueOnce(at(5, wire('a')));
    await notices.refresh('sm', null);
    let answer!: (v: unknown) => void;
    mockTryRequest.mockReturnValueOnce(new Promise((r) => { answer = r; })).mockResolvedValueOnce(at(8, wire('a'), wire('lost'), wire('question')));
    frame(7, 'lost');        // 6 was dropped on the way: listed again
    frame(8, 'question');    // skipped, as the listing will have it — but that one was made at 7
    answer(at(7, wire('a'), wire('lost')));
    await settle();
    expect(ids()).toEqual(['a', 'lost', 'question']);
  });

  it('a listing from before a frame already applied does not take it back', async () => {
    mockTryRequest.mockResolvedValueOnce(at(5, wire('a')));
    await notices.refresh('sm', null);
    let answer!: (v: unknown) => void;
    mockTryRequest.mockReturnValueOnce(new Promise((r) => { answer = r; }));
    const again = notices.refresh('sm', null);
    frame(6, 'question');
    answer(at(5, wire('a')));
    await again;
    expect(ids()).toEqual(['a', 'question']);
  });

  it('a host that does not answer is not asked over and over', async () => {
    mockTryRequest.mockResolvedValueOnce(at(5, wire('a')));
    await notices.refresh('sm', null);
    mockTryRequest.mockClear();
    mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'gone', payload: {} } });
    frame(9, 'x');
    await settle();
    expect(mockTryRequest.mock.calls.filter(([m]) => m === 'post:list')).toHaveLength(1);
  });

  describe('snooze', () => {
    const until = Date.parse('2026-12-02T09:00:00Z');
    const ask = { question: { options: [], recommended: [], multiple: false, freeText: true }, answerable: true, needsYou: true, cleared: false, snoozable: true };

    it('takes a question off the lists at once, and lists it under what was put off', async () => {
      await listed('sm', null, [wire('later', ask), wire('a', ask), wire('old', { ...ask, snoozable: undefined })]);
      mockTryRequest.mockResolvedValue({ ok: true, value: {} });
      const all = notices.forProject('origin:github.com/acme/app');
      const by = (id: string) => all.find((n) => n.id === id)!;

      // A daemon that knows no snooze offers none, and is asked for none.
      expect(await notices.snooze([by('later'), by('old')], until + 60_000)).toBeNull();
      await notices.snooze([by('a')], until);
      expect(mockTryRequest).toHaveBeenCalledWith('post:snooze', { sessionManagerId: 'sm', ids: ['later'], until: '2026-12-02T09:01:00.000Z' });
      expect(notices.snoozed.map((n) => [n.id, n.needsYou, n.cleared, n.readAt !== null])).toEqual([['a', false, true, true], ['later', false, true, true]]);
      expect(notices.listsFor('origin:github.com/acme/app').current.map((n) => n.id)).toEqual(['old']);

      await notices.snooze([notices.snoozed[0]], null);
      expect(mockTryRequest).toHaveBeenLastCalledWith('post:snooze', { sessionManagerId: 'sm', ids: ['a'], until: null });
      expect(notices.snoozed.map((n) => n.id)).toEqual(['later']);

      // "Mark read" says it is not to come back.
      await notices.clear(notices.snoozed);
      expect(notices.snoozed).toEqual([]);
    });

    it('stands where it did when the daemon refuses', async () => {
      await listed('sm', null, [wire('a', ask)]);
      mockTryRequest.mockResolvedValue({ ok: false, error: { message: 'That time has passed. Pick a later one' } });
      expect(await notices.snooze(notices.forProject('origin:github.com/acme/app'), until)).toContain('has passed');
      expect(notices.snoozed).toEqual([]);
      expect(notices.forProject('origin:github.com/acme/app')[0]).toMatchObject({ readAt: null, cleared: false, needsYou: true });
    });

    it('keeps what the daemon said when only its reply was lost', async () => {
      await listed('sm', null, [wire('a', ask)]);
      mockTryRequest.mockImplementation(async () => {
        await listed('sm', null, [wire('a', { ...ask, needsYou: false, cleared: true, readAt: '2026-12-01T10:00:00Z', snoozedUntil: '2026-12-02T09:00:00Z' })]);
        return { ok: false, error: { message: 'timed out' } };
      });
      await notices.snooze(notices.forProject('origin:github.com/acme/app'), until);
      expect(notices.snoozed.map((n) => n.id)).toEqual(['a']);
    });
  });
});
