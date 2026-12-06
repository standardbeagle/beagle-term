import { describe, it, expect, vi, afterEach } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import { createMobileInbox, LIST_RETRY_MS } from './mobile-inbox.svelte';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown> | Promise<RpcOutcome<unknown>>;

/** A transport whose requests are answered by `handlers` and whose pushes the test emits. */
function fakeTransport(handlers: Record<string, Handler>) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const linkSubs = new Set<(s: LinkStatus, r: boolean) => void>();
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      const h = handlers[method];
      if (!h) return { ok: false, error: new RpcError('backend', method, 'c', `no handler for ${method}`) } as RpcOutcome<T>;
      return (await h(payload)) as RpcOutcome<T>;
    },
    on: <T,>(type: string, handler: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(handler as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(handler as (p: unknown) => void);
    },
    onLink: (h) => {
      linkSubs.add(h);
      return () => linkSubs.delete(h);
    },
    linkStatus: () => 'connected'
  };
  return {
    transport,
    sent,
    emit: (type: string, payload: unknown) => subs.get(type)?.forEach((h) => h(payload)),
    link: (s: LinkStatus, reconnected = false) => linkSubs.forEach((h) => h(s, reconnected)),
    subscribers: (type: string) => subs.get(type)?.size ?? 0
  };
}

const ok = <T,>(value: T): RpcOutcome<T> => ({ ok: true, value });
const NOW = Date.parse('2026-12-06T12:00:00Z');

const askPost = (over: Record<string, unknown> = {}) => ({
  id: 'n-ask',
  projectKey: 'repo:demo',
  projectName: 'demo',
  kind: 'update',
  title: 'Ship it?',
  state: 'open',
  answerable: true,
  createdAt: new Date(NOW - 60_000).toISOString(),
  updatedAt: new Date(NOW - 60_000).toISOString(),
  from: { processId: 'p-claude', agent: 'claude' },
  surface: { id: 'rv-1', kind: 'markdown', actions: [{ id: 'approve', label: 'Approve', effect: { type: 'event' } }] },
  ...over
});

const settle = () => new Promise((r) => setTimeout(r, 0));

afterEach(() => {
  vi.useRealTimers();
});

describe('mobile inbox store', () => {
  it('lists posts on start and keeps them current from post:changed / post:removed', async () => {
    const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();

    expect(store.listed).toBe(true);
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-ask']);

    t.emit('post:changed', { sessionManagerId: 'sm-1', post: askPost({ id: 'n-2', createdAt: new Date(NOW).toISOString(), updatedAt: new Date(NOW).toISOString() }) });
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-ask', 'post:n-2']);

    t.emit('post:removed', { sessionManagerId: 'sm-1', id: 'n-ask' });
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-2']);

    // The daemon's own shape (W3-contract.md §3.5): ids, plural.
    t.emit('post:removed', { sessionManagerId: 'sm-1', ids: ['n-2'], reason: 'withdrawn' });
    expect(store.inbox.needs).toEqual([]);
    store.stop();
  });

  it('on connect and on every reconnect asks what is true now (W3-contract.md §3.4), so a waiting terminal shows at once', async () => {
    let rows: unknown[] = [{ processId: 'p-wait', sessionManagerId: 'sm-1', state: 'needs-input', evidence: 'Proceed? [y/N]' }];
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'surface:list': () => ok({ surfaces: [] }),
      'project:list': () => ok({ projects: [] }),
      'process:listActivity': () => ok({ processes: rows, daemonInstanceId: 'd-1' })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();

    for (const m of ['post:list', 'surface:list', 'process:listActivity', 'project:list']) expect(t.sent.map((s) => s.method)).toContain(m);
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-wait']);

    // While away the terminal was answered and another started waiting: the reconnect's listing replaces both.
    rows = [{ processId: 'p-next', sessionManagerId: 'sm-1', state: 'needs-input' }];
    t.sent.length = 0;
    t.link('disconnected');
    t.link('connected', true);
    await settle();
    expect(t.sent.filter((s) => s.method === 'process:listActivity')).toHaveLength(1);
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-next']);
    store.stop();
  });

  it('keeps a push that lands while the activity listing is out', async () => {
    let release: (v: RpcOutcome<unknown>) => void = () => {};
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:listActivity': () => new Promise<RpcOutcome<unknown>>((r) => (release = r))
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.emit('process:activity', { processId: 'p-new', sessionManagerId: 'sm-1', state: 'needs-input' });
    release(ok({ processes: [] }));
    await settle();
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-new']);
    store.stop();
  });

  it('answers through post:answer on the post’s own host, and moves the row to Done with the daemon’s reply', async () => {
    const answered = askPost({
      state: 'answered',
      answerable: false,
      updatedAt: new Date(NOW).toISOString(),
      answer: { actionId: 'approve', label: 'Approve', via: 'event', at: new Date(NOW).toISOString() }
    });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:answer': () => ok({ post: answered })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();

    const row = store.inbox.needs[0];
    if (row.kind !== 'post') throw new Error('expected a post row');
    expect(await store.answer(row.post, { actionId: 'approve' })).toBeNull();

    expect(t.sent.find((s) => s.method === 'post:answer')?.payload).toEqual({ sessionManagerId: 'sm-1', id: 'n-ask', actionId: 'approve' });
    expect(store.inbox.needs).toEqual([]);
    expect(store.inbox.done.map((r) => r.key)).toEqual(['post:n-ask']);
    expect(store.rowStatus('post:n-ask')).toBeUndefined();
    store.stop();
  });

  it('keeps a refused answer on the row, and the question where it was', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:answer': () => ({ ok: false, error: new RpcError('backend', 'post:answer', 'c', 'Its terminal ended') })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const row = store.inbox.needs[0];
    if (row.kind !== 'post') throw new Error('expected a post row');

    expect(await store.answer(row.post, { actionId: 'approve' })).toBe('Its terminal ended');
    expect(store.rowStatus('post:n-ask')).toEqual({ busy: false, error: 'Its terminal ended' });
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-ask']);
    store.stop();
  });

  it('lists a terminal from process:activity, forgets it on exit, and shows its prompt lines', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:preview': (p) => ok({ result: { previews: { [String((p.processIds as string[])[0])]: { lines: ['a', 'b', 'c', 'd', 'Continue? [Y/n]'] } } } })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => true });
    store.start();
    await settle();

    t.emit('process:activity', { processId: 'p-1', sessionManagerId: 'sm-1', state: 'needs-input', evidence: 'Continue? [Y/n]' });
    await settle();
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-1']);
    expect(t.sent.find((s) => s.method === 'process:preview')?.payload).toEqual({ processIds: ['p-1'], sessionManagerId: 'sm-1' });
    expect(store.preview('p-1')).toEqual(['b', 'c', 'd', 'Continue? [Y/n]']);

    t.emit('process:exited', { processId: 'p-1' });
    expect(store.inbox.needs).toEqual([]);
    expect(store.preview('p-1')).toBeUndefined();
    store.stop();
  });

  it('names a terminal by where its desktop shows it (desktop:list, a read), and asks once for one no desktop shows', async () => {
    vi.useFakeTimers();
    let listings = 0;
    const t = fakeTransport({
      'post:list': () => ok({ posts: [] }),
      'desktop:list': () => {
        listings++;
        return ok({
          status: 'ok',
          desktops: [{
            name: 'web-client',
            processes: [{ id: 'layout-1', name: 'pwsh', daemonProcessId: 'p-tile' }],
            attachments: [{ id: 'p-inline', kind: 'pty', command: '/x claude --continue' }]
          }]
        });
      }
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(listings).toBe(1);
    expect(store.place('p-tile')).toEqual({ name: 'pwsh', desktop: 'web-client' });
    expect(store.place('p-inline')).toEqual({ name: 'claude', desktop: 'web-client' });

    // A terminal the listing did not name: listed again once, however often it reports.
    for (let i = 0; i < 5; i++) t.emit('process:activity', { processId: 'p-unplaced', state: i % 2 ? 'working' : 'idle', agent: 'claude' });
    await vi.advanceTimersByTimeAsync(10_000);
    expect(listings).toBe(2);
    store.stop();
  });

  it('asks for no previews while nobody can see the page', async () => {
    const t = fakeTransport({ 'post:list': () => ok({ posts: [] }), 'process:preview': () => ok({ result: { previews: {} } }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    t.emit('process:activity', { processId: 'p-1', state: 'needs-input' });
    await settle();
    expect(t.sent.some((s) => s.method === 'process:preview')).toBe(false);
    store.stop();
  });

  it('retries a listing that failed, and says why meanwhile', async () => {
    vi.useFakeTimers();
    let fail = true;
    const t = fakeTransport({
      'post:list': () => (fail ? { ok: false, error: new RpcError('backend', 'post:list', 'c', 'No session yet') } : ok({ posts: [askPost()] }))
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(store.listed).toBe(false);
    expect(store.listError).toBe('No session yet');

    fail = false;
    await vi.advanceTimersByTimeAsync(LIST_RETRY_MS);
    expect(store.listed).toBe(true);
    expect(store.listError).toBeNull();
    expect(store.inbox.needs).toHaveLength(1);
    store.stop();
  });

  it('lists a newly connected host once, through its own session manager, and names the hosts it cannot reach', async () => {
    const t = fakeTransport({ 'post:list': (p) => ok({ sessionManagerId: p.sessionManagerId ?? 'sm-local', posts: [] }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();

    t.emit('sm:connected', { sessionManagerId: 'sm-box', connectionKey: 'me@box:22', hostLabel: 'box' });
    t.emit('sm:connected', { sessionManagerId: 'sm-box-2', connectionKey: 'me@box:22', hostLabel: 'box' });
    await settle();
    expect(t.sent.filter((s) => s.method === 'post:list').map((s) => s.payload)).toEqual([{}, { sessionManagerId: 'sm-box' }]);

    t.emit('sm:daemon-stopped', { sessionId: 'sm-box', reason: 'replace' });
    expect(store.inbox.unreachable.map((h) => [h.hostKey, h.label, h.reason])).toEqual([['me@box:22', 'box', 'Its session server stopped (replace).']]);

    t.link('disconnected');
    expect(store.link).toBe('disconnected');
    expect(store.inbox.unreachable.some((h) => h.sessionManagerId === null && h.hostKey === null)).toBe(true);
    store.stop();
  });

  it('re-lists after the socket comes back, and stop() lets go of every subscription', async () => {
    const t = fakeTransport({ 'post:list': () => ok({ posts: [] }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.link('connected', true);
    await settle();
    expect(t.sent.filter((s) => s.method === 'post:list')).toHaveLength(2);

    store.stop();
    for (const type of ['post:changed', 'post:removed', 'process:activity', 'process:exited', 'sm:connected', 'sm:daemon-stopped']) {
      expect(t.subscribers(type), type).toBe(0);
    }
  });
});
