import { describe, it, expect, vi, afterEach } from 'vitest';
import { ownActs } from '$lib/utils/question-hold.svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import { createMobileInbox, LIST_RETRY_MS, PREVIEW_INTERVAL_MS, UNDO_MS } from './mobile-inbox.svelte';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown> | Promise<RpcOutcome<unknown>>;

/** A transport whose requests are answered by `handlers` and whose pushes the test emits. */
function fakeTransport(handlers: Record<string, Handler>) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const linkSubs = new Set<(s: LinkStatus, r: boolean) => void>();
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => ['observe', 'respond'],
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

type Store = ReturnType<typeof createMobileInbox>;
type PostRow = Extract<Store['inbox']['needs'][number], { kind: 'post' }>;

const ok = <T,>(value: T): RpcOutcome<T> => ({ ok: true, value });
const NOW = Date.parse('2026-12-06T12:00:00Z');
/** When {@link askPost} was posted. */
const ASKED = new Date(NOW - 60_000).toISOString();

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
  it('sends the files on a question with its answer, and keeps them while its host is out of reach', async () => {
    let reachable = false;
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'files:uploadBegin': () => ok({ uploadId: 'u1', forAnswer: true }),
      'files:uploadChunk': () => ok({}),
      'files:uploadEnd': () => ok({ path: '/h/a.png', insert: 'a', name: 'a.png', bytes: 1 }),
      'post:answer': () => (reachable ? ok({ post: askPost({ state: 'answered', answerable: false }) })
        : { ok: false, error: new RpcError('timeout', 'post:answer', 'c', 'no answer') })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const post = store.postOf('n-ask')!;
    const files = store.filesOf(post)!;
    files.add([new File(['a'], 'a.png', { type: 'image/png' })]);
    await vi.waitFor(() => expect(files.items[0].state).toBe('complete'));

    expect(await store.answer(post, { actionId: 'approve' })).not.toBeNull();
    expect(files.items).toHaveLength(1);
    reachable = true;
    expect(await store.answer(post, { actionId: 'approve' })).toBeNull();
    expect(files.items).toEqual([]);
    const answers = t.sent.filter((c) => c.method === 'post:answer');
    expect(answers.map((c) => c.payload.files)).toEqual([[{ uploadId: 'u1' }], [{ uploadId: 'u1' }]]);
    expect(t.sent.find((c) => c.method === 'files:uploadBegin')!.payload).toMatchObject({ for: 'surface:p-claude/rv-1#' });
    expect(t.sent.some((c) => c.method === 'files:uploadAbort')).toBe(false);
    store.stop();
  });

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

    expect(t.sent.find((s) => s.method === 'post:answer')?.payload).toEqual({ sessionManagerId: 'sm-1', id: 'n-ask', actionId: 'approve', seen: expect.any(String), answerId: expect.stringMatching(/^d-[0-9a-f]{32}$/) });
    expect(store.inbox.needs).toEqual([]);
    expect(store.inbox.done.map((r) => r.key)).toEqual(['post:n-ask']);
    expect(store.rowStatus('post:n-ask')).toBeUndefined();
    store.stop();
  });

  it('shows the answer that was given when another window answered first, and no error', async () => {
    const answered = askPost({ state: 'answered', answerable: false, updatedAt: new Date(NOW).toISOString(), answer: { actionId: 'reject', label: 'Request changes', via: 'event', at: new Date(NOW).toISOString() } });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:answer': () => ({ ok: false, error: new RpcError('backend', 'post:answer', 'c', 'Already answered on the desktop', { code: 'answered', on: 'desktop' }) }),
      'post:get': () => ok({ post: answered })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const row = store.inbox.needs[0];
    if (row.kind !== 'post') throw new Error('expected a post row');
    expect(await store.answer(row.post, { actionId: 'approve' })).toBeNull();
    expect(store.rowStatus('post:n-ask')).toBeUndefined();
    expect(store.inbox.needs).toEqual([]);
    const done = store.inbox.done[0];
    expect(done.kind === 'post' && done.post.answer?.label).toBe('Request changes');
    store.stop();
  });

  describe('an answer that lost, when the post cannot be read again', () => {
    const later = new Date(NOW).toISOString();
    const askedAgain = askPost({ postedAt: later, updatedAt: later });
    const lost = (method: string, message: string, code?: string) =>
      ({ ok: false as const, error: new RpcError('backend', method, 'c', message, code ? { code } : undefined) });

    async function answer(whileReading?: () => unknown) {
      let listed = askPost();
      const t = fakeTransport({
        'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [listed] }),
        'post:answer': () => lost('post:answer', 'Already answered on the desktop', 'answered'),
        'post:get': () => { if (whileReading) t.emit('post:changed', { sessionManagerId: 'sm-1', post: whileReading() }); return lost('post:get', 'No answer in time'); }
      });
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      store.start();
      await settle();
      const row = store.inbox.needs[0];
      if (row.kind !== 'post') throw new Error('expected a post row');
      const refused = await store.answer(row.post, { actionId: 'approve' });
      return { store, refused, relist: async (post: ReturnType<typeof askPost>) => { listed = post; await store.refresh(); await settle(); } };
    }

    it('is told as a refusal, until the question is asked again', async () => {
      const { store, refused, relist } = await answer();
      expect(refused).toBe('Already answered on the desktop');
      expect(store.rowStatus('post:n-ask')?.error).toBe('Already answered on the desktop');
      await relist(askedAgain);
      expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-ask']);
      expect(store.rowStatus('post:n-ask')).toBeUndefined();
      store.stop();
    });

    it('is not said of a question asked while it was read', async () => {
      const { store, refused } = await answer(() => askedAgain);
      expect(refused).toBe('Already answered on the desktop');
      expect(store.rowStatus('post:n-ask')).toBeUndefined();
      store.stop();
    });
  });

  describe("a press on a notice's button", () => {
    const said = 'Trusted: demo. This is saved.';
    const trust = (over: Record<string, unknown> = {}) => askPost({ kind: 'action', surface: undefined, answerable: false, from: { processId: null, name: 'BeagleTerm' },
      actions: [{ id: 'trust', label: 'Trust', effect: 'event' }], ...over });
    async function press(reply: () => RpcOutcome<unknown>) {
      const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [trust()] }), 'post:action': reply });
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      store.start();
      await settle();
      const row = store.inbox.needs[0];
      if (row.kind !== 'post') throw new Error('expected a post row');
      vi.useFakeTimers();
      const pressed = store.press(row.post, 'trust');
      expect(store.rowStatus('post:n-ask')?.busy).toBe(true);
      await pressed;
      return { t, store };
    }

    it('says what was saved for a moment, also once its row has left', async () => {
      const { t, store } = await press(() => ok({ delivered: true, said }));
      const at = new Date(NOW).toISOString();
      t.emit('post:changed', { sessionManagerId: 'sm-1', post: trust({ readAt: at, pressed: { actionId: 'trust', at, said }, resolved: { reason: 'pressed', at } }) });
      expect(store.inbox.needs).toEqual([]);
      expect(store.accepted).toBe(said);
      vi.advanceTimersByTime(4100);
      expect(store.accepted).toBeNull();
      store.stop();
    });

    it('keeps the row with the reason when it was refused, and says nothing was accepted', async () => {
      const { store } = await press(() => ({ ok: false, error: new RpcError('backend', 'post:action', 'c', 'Nothing was saved') }));
      expect(store.accepted).toBeNull();
      expect(store.rowStatus('post:n-ask')).toMatchObject({ busy: false, error: 'Nothing was saved' });
      expect(store.inbox.needs).toHaveLength(1);
      store.stop();
    });
  });

  it('a press nobody heard keeps its reason, also once the notice says it was pressed', async () => {
    const at = new Date(NOW).toISOString();
    const notice = (over: Record<string, unknown> = {}) => askPost({ kind: 'action', surface: undefined, answerable: false,
      actions: [{ id: 'go', label: 'Go', effect: 'event' }], ...over });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [notice()] }),
      'post:action': () => ({ ok: false, error: new RpcError('backend', 'post:action', 'c', 'The terminal that asked has ended', { code: 'poster-gone' }) }),
      'post:get': () => ok({ post: notice({ readAt: at, pressed: { actionId: 'go', at }, resolved: { reason: 'pressed', at } }) })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const row = store.inbox.needs[0];
    if (row.kind !== 'post') throw new Error('expected a post row');
    await store.press(row.post, 'go');
    expect(store.accepted).toBeNull();
    expect(store.rowStatus('post:n-ask')).toMatchObject({ busy: false, error: 'The terminal that asked has ended' });
    store.stop();
  });

  describe('a reply to a notice whose terminal has ended', () => {
    const notice = (over: Record<string, unknown> = {}) => askPost({ kind: 'action', surface: undefined, replyable: true, ...over });
    const refusal = { ok: false as const, error: new RpcError('backend', 'post:answer', 'c', 'The terminal that asked has ended', { code: 'poster-gone' }) };

    async function replyTo(reread: Record<string, unknown>) {
      const t = fakeTransport({
        'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [notice()] }),
        'post:answer': () => refusal,
        'post:get': () => ok({ post: reread }),
        'post:dismiss': (p) => ok({ dismissed: 1, ids: p.ids })
      });
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      store.start();
      await settle();
      const row = store.inbox.needs[0];
      if (row.kind !== 'post') throw new Error('expected a post row');
      store.setDraft(row.key, 'until six');
      return { store, refused: await store.answer(row.post, { text: 'until six' }) };
    }

    it('is a refusal: the words are kept, and the row leaves Needs you', async () => {
      const at = new Date(NOW).toISOString();
      const { store, refused } = await replyTo(notice({ replyable: false, answerable: false, updatedAt: at, readAt: at, resolved: { reason: 'poster-gone', at } }));
      expect(refused).toMatch(/has ended/);
      expect(store.draft('post:n-ask')).toBe('until six');
      expect(store.inbox.needs).toEqual([]);
      expect(store.inbox.done.map((r) => r.key)).toEqual(['post:n-ask']);
      await store.dismiss(store.inbox.done[0]);
      expect(store.draft('post:n-ask')).toBe('');
      store.stop();
    });

    it('stands on the row when the host still lists it as open (an older host)', async () => {
      const { store } = await replyTo(notice());
      expect(store.rowStatus('post:n-ask')).toMatchObject({ busy: false, error: 'The terminal that asked has ended' });
      store.stop();
    });
  });

  it('drops the words typed for a post that was removed, or posted again under the same id', async () => {
    let post = askPost();
    const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [post] }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const at = (ms: number) => new Date(NOW + ms).toISOString();

    store.setDraft('post:n-ask', 'until six');
    t.emit('post:changed', { sessionManagerId: 'sm-1', post: askPost({ updatedAt: at(1), readAt: at(1) }) });
    expect(store.draft('post:n-ask')).toBe('until six');
    t.emit('post:changed', { sessionManagerId: 'sm-1', post: askPost({ postedAt: at(2), updatedAt: at(2) }) });
    expect(store.draft('post:n-ask')).toBe('');

    // The same where the page learns of it only from a fresh listing.
    store.setDraft('post:n-ask', 'until half past');
    post = askPost({ postedAt: at(3), updatedAt: at(3) });
    await store.refresh();
    expect(store.draft('post:n-ask')).toBe('');

    store.setDraft('post:n-ask', 'until seven');
    t.emit('post:removed', { sessionManagerId: 'sm-1', ids: ['n-ask'], reason: 'withdrawn' });
    expect(store.draft('post:n-ask')).toBe('');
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
            processes: [{ id: 'layout-1', name: 'pwsh', daemonProcessId: 'p-tile' },
              { id: 'layout-2', name: 'pwsh', role: 'cli', console: { target: 'ssh://buildhost1' } },
              { id: 'layout-3', name: 'pwsh', role: 'machine-shell' }],
            attachments: [{ id: 'p-inline', kind: 'pty', command: '/x claude --continue' }]
          }]
        });
      }
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(listings).toBe(1);
    expect(store.place('p-tile')).toEqual({ name: 'pwsh', given: null, desktop: 'web-client' });
    // The desktop's console, by its role and the machine it points at; its shell on another machine is not one.
    expect(store.place('layout-2')?.console).toEqual({ target: 'ssh://buildhost1' });
    expect(store.place('layout-3')?.console).toBeUndefined();
    expect(store.place('p-inline')).toMatchObject({ name: 'claude', desktop: 'web-client' });

    // The console now points at another machine: listed again. Any other layout change asks for nothing.
    t.emit('desktop:changed', { desktops: [{ processes: [{ id: 'layout-2', role: 'cli', console: { target: 'ssh://buildhost1' } }] }] });
    await vi.advanceTimersByTimeAsync(0);
    expect(listings).toBe(1);
    t.emit('desktop:changed', { desktops: [{ processes: [{ id: 'layout-2', role: 'cli', console: { target: 'ssh://buildhost2' } }] }] });
    await vi.advanceTimersByTimeAsync(0);
    expect(listings).toBe(2);
    listings = 1;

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

  it('names a stopped session server and a dropped link as hosts it cannot reach', async () => {
    const t = fakeTransport({ 'post:list': () => ok({ posts: [] }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();

    t.emit('sm:daemon-stopped', { sessionId: 'sm-local', reason: 'replace' });
    expect(store.inbox.unreachable.map((h) => h.reason)).toEqual(['Its session server stopped (replace).']);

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
    for (const type of ['post:changed', 'post:removed', 'process:activity', 'process:exited', 'hosts:changed', 'sm:daemon-stopped']) {
      expect(t.subscribers(type), type).toBe(0);
    }
  });
});

describe('mobile inbox, a re-listing', () => {
  it('drops an outcome the daemon no longer reports: the terminal went on while the phone was away', async () => {
    const row = { processId: 'p-1', sessionManagerId: 'sm-1', agent: 'claude' };
    let listed: Record<string, unknown> = { ...row, state: 'idle', outcome: { at: NOW - 10_000, said: null, kind: 'finished' } };
    const t = fakeTransport({ 'process:listActivity': () => ok({ processes: [listed] }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(store.inbox.done).toHaveLength(1);

    listed = { ...row, state: 'needs-input' };
    t.link('connected', true);
    await settle();
    expect(store.inbox.done).toHaveLength(0);
    expect(store.inbox.needs[0]).toMatchObject({ kind: 'terminal', activity: { state: 'needs-input', outcome: null } });
    store.stop();
  });
});

describe('mobile inbox, several hosts (W3-contract.md §3.3)', () => {
  const BOX = 'host:me@box:22';
  const host = (state: 'online' | 'offline' | 'connecting', why: string | null = null) => ({
    sessionManagerId: BOX,
    connectionKey: 'me@box:22',
    hostLabel: 'box',
    computerName: 'buildbox',
    state,
    why
  });

  /** This computer and one SSH host, each with a post and a waiting terminal of its own. */
  function twoHosts(initial: ReturnType<typeof host>) {
    return fakeTransport({
      'hosts:list': () => ok({ hosts: [initial] }),
      'post:list': (p) =>
        p.sessionManagerId === BOX
          ? ok({ sessionManagerId: 'sm-daemon-on-box', posts: [askPost({ id: 'n-box', title: 'Deploy box?' })] })
          : ok({ sessionManagerId: 'sm-local', posts: [askPost({ id: 'n-here' })] }),
      'process:listActivity': (p) =>
        ok({
          processes:
            p.sessionManagerId === BOX
              ? [{ processId: 'p-box', sessionManagerId: 'sm-daemon-on-box', state: 'needs-input' }]
              : [{ processId: 'p-here', sessionManagerId: 'sm-local', state: 'needs-input' }]
        }),
      'surface:list': () => ok({ surfaces: [] }),
      'project:list': () => ok({ projects: [] }),
      'post:answer': (p) => ok({ post: askPost({ id: p.id as string, state: 'answered', title: 'Deploy box?' }) }),
      'process:preview': (p) => ok({ previews: { [(p.processIds as string[])[0]]: { lines: ['ok? [y/N]'] } } })
    });
  }

  it('lists an online host through its route id, and every row carries its host', async () => {
    const t = twoHosts(host('online'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();

    for (const m of ['post:list', 'process:listActivity', 'surface:list', 'project:list'])
      expect(t.sent.some((s) => s.method === m && s.payload.sessionManagerId === BOX), m).toBe(true);
    const keys = store.inbox.needs.map((r) => r.key).sort();
    expect(keys).toEqual(['post:n-box', 'post:n-here', 'term:p-box', 'term:p-here']);
    const rows = Object.fromEntries(store.inbox.needs.map((r) => [r.key, r]));
    const boxPost = rows['post:n-box'];
    expect(boxPost.kind === 'post' && boxPost.post.hostKey).toBe('me@box:22');
    const herePost = rows['post:n-here'];
    expect(herePost.kind === 'post' && herePost.post.hostKey).toBe('local');
    const boxTerm = rows['term:p-box'];
    expect(boxTerm.kind !== 'post' && boxTerm.kind !== 'consent' && [boxTerm.activity.hostKey, boxTerm.activity.via]).toEqual(['me@box:22', BOX]);
    expect(store.remoteHosts.map((h) => h.state)).toEqual(['online']);
    store.stop();
  });

  it('routes an answer, and a preview, back to the host the row came from', async () => {
    const t = twoHosts(host('online'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => true });
    store.start();
    await settle();
    await settle();

    const row = store.inbox.needs.find((r) => r.key === 'post:n-box')!;
    expect(row.kind).toBe('post');
    if (row.kind !== 'post') return;
    await store.answer(row.post, { actionId: 'approve' });
    const answer = t.sent.find((s) => s.method === 'post:answer')!;
    expect(answer.payload.sessionManagerId).toBe(BOX);

    t.sent.length = 0;
    await store.pollPreviews();
    const previews = t.sent.filter((s) => s.method === 'process:preview');
    expect(previews.find((s) => (s.payload.processIds as string[]).includes('p-box'))!.payload.sessionManagerId).toBe(BOX);
    expect(previews.find((s) => (s.payload.processIds as string[]).includes('p-here'))!.payload.sessionManagerId).toBe('sm-local');
    store.stop();
  });

  it('attributes a push stamped with the route id to that host, and ignores one from a host it does not show', async () => {
    const t = twoHosts(host('online'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();

    // The relay stamps `sessionId` with the route id; the daemon's own `sessionManagerId` rides beside it.
    t.emit('process:activity', { processId: 'p-box-2', sessionId: BOX, sessionManagerId: 'sm-daemon-on-box', state: 'needs-input' });
    t.emit('post:changed', { sessionId: BOX, post: askPost({ id: 'n-box-2', createdAt: new Date(NOW).toISOString(), updatedAt: new Date(NOW).toISOString() }) });
    const rows = Object.fromEntries(store.inbox.needs.map((r) => [r.key, r]));
    const term = rows['term:p-box-2'];
    expect(term.kind !== 'post' && term.kind !== 'consent' && term.activity.hostKey).toBe('me@box:22');
    const post = rows['post:n-box-2'];
    expect(post.kind === 'post' && post.post.hostKey).toBe('me@box:22');

    t.emit('process:activity', { processId: 'p-ghost', sessionId: 'host:me@gone:22', state: 'needs-input' });
    expect(store.inbox.needs.some((r) => r.key === 'term:p-ghost')).toBe(false);

    // This computer's own, from the window's backend.
    t.emit('post:changed', { sessionId: 'host:local', post: askPost({ id: 'n-here', createdAt: new Date(NOW).toISOString(), updatedAt: new Date(NOW).toISOString() }) });
    const here = store.inbox.needs.find((r) => r.key === 'post:n-here');
    expect(here?.kind === 'post' && here.post.hostKey).toBe('local');
    store.stop();
  });

  it('drops a host that goes offline, its terminals and all but its questions, and says to open BeagleTerm on the computer', async () => {
    const t = twoHosts(host('online'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    expect(store.inbox.needs.some((r) => r.key === 'post:n-box')).toBe(true);

    t.emit('hosts:changed', { hosts: [host('offline', 'not-running')] });
    const keys = store.inbox.needs.map((r) => r.key).sort();
    // A question of its can still be answered: the answer waits on the computer.
    expect(keys).toEqual(['post:n-box', 'post:n-here', 'term:p-here']);
    expect(store.inbox.unreachable.map((h) => [h.hostKey, h.label])).toEqual([['me@box:22', 'box']]);
    expect(store.inbox.unreachable[0].reason).toMatch(/Open BeagleTerm on your computer/);

    // A frame that raced the drop is not a row.
    t.emit('process:activity', { processId: 'p-late', sessionId: BOX, state: 'needs-input' });
    expect(store.inbox.needs.some((r) => r.key === 'term:p-late')).toBe(false);

    // Back online: listed again, the banner goes.
    t.sent.length = 0;
    t.emit('hosts:changed', { hosts: [host('online')] });
    await settle();
    await settle();
    expect(t.sent.some((s) => s.method === 'post:list' && s.payload.sessionManagerId === BOX)).toBe(true);
    expect(store.inbox.needs.some((r) => r.key === 'post:n-box')).toBe(true);
    expect(store.inbox.unreachable).toEqual([]);
    store.stop();
  });

  it('counts a terminal’s state from when it began, also after its host went away and came back', async () => {
    const since = NOW - 3 * 3600_000;
    const t = fakeTransport({
      'hosts:list': () => ok({ hosts: [host('online')] }),
      'post:list': () => ok({ posts: [] }),
      'process:listActivity': (p) =>
        ok({ processes: p.sessionManagerId === BOX ? [{ processId: 'p-box', sessionManagerId: 'sm-daemon-on-box', state: 'idle', agent: 'claude', stateSince: since }] : [] })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    const seen = () => store.terminals.flatMap((g) => g.projects).flatMap((p) => p.cards).find((c) => c.activity.processId === 'p-box')?.since;
    expect(seen()).toBe(since);

    t.emit('hosts:changed', { hosts: [host('offline', 'not-running')] });
    t.emit('hosts:changed', { hosts: [host('online')] });
    await settle();
    await settle();
    expect(seen()).toBe(since);
    store.stop();
  });

  it('keeps an answer to a question of an offline host on the computer, once, and says when it cannot', async () => {
    const t = twoHosts(host('online'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    t.emit('hosts:changed', { hosts: [host('offline', 'not-running')] });
    const row = () => store.inbox.needs.find((r) => r.key === 'post:n-box');
    const post = row()!.kind === 'post' ? (row() as { post: Parameters<typeof store.answer>[0] }).post : null!;
    t.sent.length = 0;

    // The computer could not keep it: the question stays, with why.
    expect(await store.answer(post, { actionId: 'approve' })).toBe('no handler for delivery:give');
    expect(row()).toBeDefined();
    expect(store.rowStatus('post:n-box')?.error).toBe('no handler for delivery:give');
    expect(t.sent.map((s) => s.method)).toEqual(['delivery:give']);
    expect(t.sent[0].payload).toMatchObject({ host: 'me@box:22', kind: 'answer', to: 'n-box', data: { actionId: 'approve', label: 'Approve' } });

    // Answered in the window meanwhile: the phone shows it as waiting, and it needs nobody.
    t.emit('delivery:givenChanged', { daemonInstanceId: 'd', rev: 1, items: [{ id: 'd-1', kind: 'answer', to: 'n-box', host: 'box', hostNames: ['me@box:22'], state: 'waiting', at: '2026-12-06T12:00:00Z' }] });
    expect(row()).toBeUndefined();
    expect(store.given.underway.map((i) => i.to)).toEqual(['n-box']);

    // Reading and clearing are never kept for later.
    expect(await store.markRead(post)).toMatch(/^Not sent: /);
    store.stop();
  });

  it('does not call an answer to a program’s own question unsent when it was tried and got no reply', async () => {
    let failure = new RpcError('timeout', 'post:answer', 'c', 'timed out');
    let meanwhile = () => {};
    const t = fakeTransport({
      'hosts:list': () => ok({ hosts: [host('online')] }),
      'post:list': (p) => ok({ posts: p.sessionManagerId === BOX ? [askPost({ id: 'n-box' })] : [] }),
      'post:answer': () => { meanwhile(); return { ok: false, error: failure }; }
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    const round = { ...store.postOf('n-box')!, round: {} as never };
    t.sent.length = 0;
    expect(await store.answer(round, { answers: {} })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
    expect(t.sent.map((s) => s.method)).toEqual(['post:answer']);
    // Only a part of it was tried, an upload: the answer itself has not been sent.
    expect(await store.answer(round, { actionId: 'media', values: {}, partial: true })).toMatch(/^Not sent: .* did not reply\. Send it again$/);
    expect(t.sent.map((s) => s.method)).toEqual(['post:answer', 'post:answer']);
    // One that can be kept, but was not, and one of this computer.
    t.sent.length = 0;
    const plain = store.postOf('n-box')!;
    expect(await store.answer(plain, { actionId: 'approve' })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
    expect(t.sent.map((s) => s.method)).toEqual(['post:answer', 'delivery:give']);
    expect(await store.answer({ ...plain, hostKey: 'local' }, { actionId: 'approve' })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
    // The phone's own link dropped: after the answer went, and while it was still held here.
    failure = new RpcError('disconnected', 'post:answer', 'c', 'dropped');
    expect(await store.answer(plain, { actionId: 'approve' })).toMatch(/has not confirmed it, so it may or may not have arrived$/);
    failure = new RpcError('timeout', 'post:answer', 'c', 'it never went', { code: 'link-down' });
    expect(await store.answer(plain, { actionId: 'approve' })).toBe('it never went');
    // Its host went away in that time too: nothing was tried, so why it could not be kept is what is said.
    meanwhile = () => t.emit('hosts:changed', { hosts: [host('offline', 'not-running')] });
    expect(await store.answer(plain, { actionId: 'approve' })).toBe('no handler for delivery:give');
    store.stop();
  });

  it('never lists a host that is offline from the start, and words each reason', async () => {
    const t = twoHosts(host('offline', 'sign-in'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    expect(t.sent.some((s) => s.payload.sessionManagerId === BOX)).toBe(false);
    expect(store.inbox.unreachable[0].reason).toMatch(/sign in/);
    store.stop();
  });

  it('forgets a host the web host stops watching', async () => {
    const t = twoHosts(host('online'));
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    t.emit('hosts:changed', { hosts: [] });
    expect(store.inbox.needs.some((r) => r.key === 'post:n-box' || r.key === 'term:p-box')).toBe(false);
    expect(store.inbox.unreachable).toEqual([]);
    expect(store.remoteHosts).toEqual([]);
    store.stop();
  });
});

describe('clearing the inbox from the phone', () => {
  const answeredPost = (id: string, over: Record<string, unknown> = {}) =>
    askPost({
      id,
      state: 'answered',
      answerable: false,
      updatedAt: new Date(NOW - 5_000).toISOString(),
      answer: { actionId: 'approve', label: 'Approve', via: 'event', at: new Date(NOW - 5_000).toISOString() },
      ...over
    });
  const finished = (processId: string, over: Record<string, unknown> = {}) => ({
    processId,
    sessionManagerId: 'sm-1',
    state: 'idle',
    agent: 'claude',
    outcome: { at: NOW - 10_000, said: 'All tests pass.', kind: 'finished' },
    ...over
  });

  it('dismisses a Done post with post:dismiss on its own host, and the row goes (and stays gone when the host confirms)', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [answeredPost('n-done')] }),
      'post:dismiss': (p) => ok({ dismissed: 1, ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const row = store.inbox.done[0];
    expect(row.key).toBe('post:n-done');

    expect(await store.dismiss(row)).toBeNull();
    expect(t.sent.find((s) => s.method === 'post:dismiss')?.payload).toEqual({ sessionManagerId: 'sm-1', ids: ['n-done'], versions: { 'n-done': ASKED }, closed: true });
    expect(store.inbox.done).toEqual([]);
    expect(store.rowStatus('post:n-done')).toBeUndefined();

    // The daemon's own frame: an answered post that asked is kept closed, out of the queue — still not Done.
    t.emit('post:changed', { sessionManagerId: 'sm-1', post: answeredPost('n-done', { dismissedAt: new Date(NOW).toISOString(), updatedAt: new Date(NOW).toISOString() }) });
    expect(store.inbox.done).toEqual([]);
    store.stop();
  });

  it('a notice that only informed is deleted locally once dismissed (post:removed confirms it)', async () => {
    const notice = { id: 'n-act', projectKey: 'repo:demo', projectName: 'demo', kind: 'action', demand: 'decide', title: 'Sign in', state: 'open',
      createdAt: new Date(NOW - 1000).toISOString(), updatedAt: new Date(NOW - 1000).toISOString(), from: { processId: 'p-1' } };
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [notice] }),
      'post:dismiss': () => ok({ dismissed: 1 })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-act']);
    expect(await store.dismiss(store.inbox.needs[0])).toBeNull();
    expect(store.inbox.needs).toEqual([]);
    store.stop();
  });

  it('clears an agent’s ended turn with process:settle-outcome on its daemon — the desktop window’s own read', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:settle-outcome': (p) => ok({ processId: p.processId })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.emit('process:activity', finished('p-done'));
    const row = store.inbox.done[0];
    expect(row).toMatchObject({ kind: 'outcome', key: 'term:p-done' });

    expect(await store.dismiss(row)).toBeNull();
    expect(t.sent.find((s) => s.method === 'process:settle-outcome')?.payload).toEqual({ processId: 'p-done', sessionManagerId: 'sm-1', at: NOW - 10_000 });
    expect(store.inbox.done).toEqual([]);
    store.stop();
  });

  it('clears a waiting terminal\'s ask on its daemon, which reports it put away; the next ask shows again', async () => {
    const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }), 'process:set-attention': () => ok({ cleared: true }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const report = (ask: number, cleared = false) => t.emit('process:activity', { processId: 'p-1', sessionManagerId: 'sm-1', state: 'needs-input', attention: { ask, cleared, ignored: false } });
    report(5);
    expect(await store.dismiss(store.inbox.needs[0])).toBeNull();
    expect(t.sent.find((s) => s.method === 'process:set-attention')?.payload).toEqual({ processId: 'p-1', clear: 5, sessionManagerId: 'sm-1' });
    report(5, true);
    expect(store.inbox.needs).toEqual([]);
    report(6);
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-1']);
    store.stop();
  });

  it('ignores a terminal, lists it, and stops ignoring it; an older daemon is named as the reason', async () => {
    let answer: unknown = ok({});
    const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }), 'process:set-attention': () => answer as never });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.emit('process:activity', { processId: 'p-1', sessionManagerId: 'sm-1', state: 'needs-input', attention: { ask: 5, cleared: false, ignored: true } });
    expect(store.inbox.needs).toEqual([]);
    expect(store.ignored.map((a) => a.processId)).toEqual(['p-1']);
    expect(await store.ignore(store.ignored[0], false)).toBeNull();
    expect(t.sent.find((s) => s.method === 'process:set-attention')?.payload).toEqual({ processId: 'p-1', ignored: false, sessionManagerId: 'sm-1' });
    // No ask to name: a wait its daemon has not looked at yet, or an older daemon's.
    t.emit('process:activity', { processId: 'p-1', sessionManagerId: 'sm-1', state: 'needs-input' });
    expect(await store.dismiss(store.inbox.needs[0])).toContain('has not said yet');
    answer = { ok: false, error: { message: 'x', payload: { code: 'unsupported' } } };
    expect(await store.ignore(store.inbox.needs[0].kind === 'terminal' ? store.inbox.needs[0].activity : (null as never), true)).toContain('older version');
    store.stop();
  });

  it('Clear all sends one post:dismiss per host and one settle per ended turn, and clears every row the hosts took', async () => {
    const route = 'host:me@box:22';
    const t = fakeTransport({
      'hosts:list': () => ok({ hosts: [{ sessionManagerId: route, connectionKey: 'me@box:22', state: 'online' }] }),
      'post:list': (p) =>
        p.sessionManagerId === route
          ? ok({ sessionManagerId: 'remote-sm', posts: [answeredPost('r-1')] })
          : ok({ sessionManagerId: 'sm-1', posts: [answeredPost('l-1'), answeredPost('l-2')] }),
      'post:dismiss': () => ok({ dismissed: 1 }),
      'process:settle-outcome': () => ok({})
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    t.emit('process:activity', finished('p-done'));
    const keys = store.inbox.done.map((r) => r.key).sort();
    expect(keys).toEqual(['post:l-1', 'post:l-2', 'post:r-1', 'term:p-done']);

    expect(await store.clearAll(store.inbox.done)).toBeNull();
    const dismisses = t.sent.filter((s) => s.method === 'post:dismiss').map((s) => s.payload);
    expect(dismisses).toHaveLength(2);
    expect(dismisses).toContainEqual({ sessionManagerId: 'sm-1', ids: ['l-1', 'l-2'], versions: { 'l-1': ASKED, 'l-2': ASKED }, closed: true });
    expect(dismisses).toContainEqual({ sessionManagerId: route, ids: ['r-1'], versions: { 'r-1': ASKED }, closed: true });
    expect(t.sent.filter((s) => s.method === 'process:settle-outcome').map((s) => s.payload)).toEqual([{ processId: 'p-done', sessionManagerId: 'sm-1', at: NOW - 10_000 }]);
    expect(store.inbox.done).toEqual([]);
    store.stop();
  });

  it('Clear all under Done leaves a question that ended without the user, and one its host says has asked again', async () => {
    const at = new Date(NOW - 5_000).toISOString();
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [
        answeredPost('n-done'), answeredPost('n-again'),
        askPost({ id: 'n-text', kind: 'action', question: null, replyable: false, answerable: false, readAt: at, updatedAt: at, resolved: { reason: 'poster-gone', at } }),
        askPost({ id: 'n-gone', kind: 'action', question: { options: [], freeText: true }, answerable: false, readAt: at, updatedAt: at, resolved: { reason: 'poster-gone', at } })
      ] }),
      'post:dismiss': (p) => ok({ dismissed: 1, ids: (p.ids as string[]).filter((id) => id !== 'n-again') })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(store.inbox.done.map((r) => r.key).sort()).toEqual(['post:n-again', 'post:n-done', 'post:n-gone', 'post:n-text']);
    expect(await store.clearAll(store.inbox.done)).toBeNull();
    const sent = t.sent.filter((s) => s.method === 'post:dismiss').map((s) => s.payload);
    expect(sent).toHaveLength(1);
    expect([...(sent[0].ids as string[])].sort()).toEqual(['n-again', 'n-done']);
    expect(store.inbox.done.map((r) => r.key).sort()).toEqual(['post:n-again', 'post:n-gone', 'post:n-text']);
    // Its own ✕ still takes it.
    expect(await store.dismiss(store.inbox.done.find((r) => r.key === 'post:n-gone')!)).toBeNull();
    expect(store.inbox.done.map((r) => r.key).sort()).toEqual(['post:n-again', 'post:n-text']);
    store.stop();
  });

  it('a refused clear keeps its row, with the refusal on it; never hidden locally', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [answeredPost('n-done')] }),
      'post:dismiss': () => ({ ok: false, error: new RpcError('backend', 'post:dismiss', 'c', 'Not allowed from this device') })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(await store.dismiss(store.inbox.done[0])).toBe('Not allowed from this device');
    expect(store.inbox.done.map((r) => r.key)).toEqual(['post:n-done']);
    expect(store.rowStatus('post:n-done')).toEqual({ busy: false, error: 'Not allowed from this device' });
    store.stop();
  });

  it('clears a question together with its terminal\'s wait for it, and leaves any other wait', async () => {
    const waiting = { question: { options: [{ id: 'a', label: 'A' }] }, answerable: true };
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [
        askPost({ id: 'n-a', title: 'Ship it?', from: { processId: 'p-a' }, ...waiting }),
        askPost({ id: 'n-b', title: 'Which one?', from: { processId: 'p-b' }, ...waiting })
      ] }),
      'post:read': (p) => ok({ ids: p.ids }),
      'process:set-attention': () => ok({ cleared: true })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const report = (processId: string, evidence: string, ask: number) =>
      t.emit('process:activity', { processId, sessionManagerId: 'sm-1', state: 'needs-input', evidence, attention: { ask, cleared: false, ignored: false } });
    report('p-a', 'Waiting for your answer: Ship it?', 5);
    report('p-b', 'Overwrite it?', 7);
    // The other terminal asks something its question did not say: a row of its own, as in the window.
    expect(store.inbox.needs.map((r) => r.key).sort()).toEqual(['post:n-a', 'post:n-b', 'term:p-b']);
    expect(await store.clearAll(store.inbox.needs.filter((r) => r.kind === 'post'))).toBeNull();
    expect(t.sent.filter((s) => s.method === 'process:set-attention').map((s) => s.payload)).toEqual([{ processId: 'p-a', clear: 5, sessionManagerId: 'sm-1' }]);
    expect(store.inbox.needs.map((r) => r.key)).toContain('term:p-b');
    expect(t.sent.some((s) => s.method === 'post:dismiss')).toBe(false);
    store.stop();
  });

  it('Clear all puts a waiting terminal\'s ask away and answers nothing: the row goes when its daemon says so', async () => {
    const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }), 'process:set-attention': () => ok({ cleared: true }) });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.emit('process:activity', { processId: 'p-wait', sessionManagerId: 'sm-1', state: 'needs-input', attention: { ask: 5, cleared: false, ignored: false } });
    expect(await store.clearAll(store.inbox.needs)).toBeNull();
    expect(t.sent.filter((s) => s.method === 'process:set-attention').map((s) => s.payload)).toEqual([{ processId: 'p-wait', clear: 5, sessionManagerId: 'sm-1' }]);
    expect(t.sent.some((s) => s.method === 'post:dismiss' || s.method === 'process:settle-outcome')).toBe(false);
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-wait']);
    store.stop();
  });
});

describe('swipe to clear, with Undo', () => {
  it('hides a swiped waiting question at once, sends nothing while Undo is offered, and Undo brings it back', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:read': (p) => ok({ ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    const row = store.inbox.needs[0];

    store.swipeClear(row);
    expect(store.inbox.needs).toEqual([]);
    expect(store.pending).toEqual([{ key: 'post:n-ask', text: 'Cleared' }]);
    await vi.advanceTimersByTimeAsync(UNDO_MS - 100);
    expect(t.sent.some((s) => s.method === 'post:read' || s.method === 'post:dismiss')).toBe(false);

    expect(ownActs.has('post:n-ask')).toBe(true);
    ownActs.undo('post:n-ask');
    store.undoClear('post:n-ask');
    expect(ownActs.has('post:n-ask')).toBe(true);
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-ask']);
    expect(store.pending).toEqual([]);
    await vi.advanceTimersByTimeAsync(UNDO_MS);
    expect(t.sent.some((s) => s.method === 'post:read' || s.method === 'post:dismiss')).toBe(false);
    store.stop();
  });

  it('clears the swiped row on its host once the Undo window passes', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:read': (p) => ok({ ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    store.swipeClear(store.inbox.needs[0]);
    await vi.advanceTimersByTimeAsync(UNDO_MS + 10);
    expect(t.sent.find((s) => s.method === 'post:read')?.payload).toEqual({ sessionManagerId: 'sm-1', ids: ['n-ask'], versions: { 'n-ask': ASKED }, clear: true });
    expect(store.pending).toEqual([]);
    expect(store.inbox.needs).toEqual([]);
    store.stop();
  });

  describe('"Dismiss all" under To review', () => {
    const news = (id: string, over: Record<string, unknown> = {}) => askPost({
      id, projectKey: 'host:', kind: 'update', demand: 'outcome', title: `The service ${id} was added`, question: null, surface: null, answerable: false, replyable: false, needsYou: false, ...over });
    const start = async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
      const todo = news('n-todo', { kind: 'action', demand: null, title: 'Look at the new pictures' });
      const t = fakeTransport({
        'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [news('n-a'), news('n-b'), news('n-c'), todo, askPost()] }),
        'post:dismiss': (p) => ok({ ids: p.ids })
      });
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      store.start();
      await vi.advanceTimersByTimeAsync(0);
      const listed = () => store.inbox.review.map((r) => (r as PostRow).post.id).sort();
      expect(listed()).toEqual(['n-a', 'n-b', 'n-c', 'n-todo']);
      return { t, store, listed };
    };

    it('takes what only informs, and one Undo brings all of it back', async () => {
      const { t, store, listed } = await start();
      store.dismissAll([...store.inbox.review, ...store.inbox.needs]);
      expect(listed()).toEqual(['n-todo']);
      expect(store.inbox.needs).toHaveLength(1);
      expect(store.pending.map((p) => p.text)).toEqual(['3 notices dismissed']);
      store.undoClear(store.pending[0].key);
      expect(listed()).toEqual(['n-a', 'n-b', 'n-c', 'n-todo']);
      await vi.advanceTimersByTimeAsync(UNDO_MS + 10);
      expect(t.sent.filter((s) => s.method === 'post:dismiss')).toEqual([]);
      store.stop();
    });

    it('offers no Undo any more while a host is slow to answer, and keeps the rows out of view', async () => {
      const { t, store, listed } = await start();
      let answer: (v: unknown) => void = () => {};
      const request = t.transport.request;
      t.transport.request = ((m: string, p?: Record<string, unknown>) => (m === 'post:dismiss' ? new Promise<unknown>((r) => (answer = r)) : request(m, p))) as unknown as typeof request;
      store.dismissAll(store.inbox.review);
      await vi.advanceTimersByTimeAsync(UNDO_MS + 10);
      expect(store.pending).toEqual([]);
      expect(listed()).toEqual(['n-todo']);
      answer({ ok: false, error: { message: 'Not now.' } });
      await vi.advanceTimersByTimeAsync(0);
      expect(listed()).toEqual(['n-a', 'n-b', 'n-c', 'n-todo']);
      store.stop();
    });

    it('sends one dismissal once Undo has passed, without one that says something else by then', async () => {
      const { t, store, listed } = await start();
      store.dismissAll(store.inbox.review);
      t.emit('post:changed', { sessionManagerId: 'sm-1', post: news('n-b', { title: 'It was changed again', updatedAt: new Date(NOW + 1).toISOString() }) });
      // It says something else: listed at once, not when the time to undo is over.
      expect(listed()).toEqual(['n-b', 'n-todo']);
      await vi.advanceTimersByTimeAsync(UNDO_MS + 10);
      expect(t.sent.filter((s) => s.method === 'post:dismiss').map((s) => s.payload)).toEqual([
        { sessionManagerId: 'sm-1', ids: expect.arrayContaining(['n-a', 'n-c']), versions: { 'n-a': ASKED, 'n-c': ASKED } }]);
      expect(listed()).toEqual(['n-b', 'n-todo']);
      store.stop();
    });
  });

  it('a question asked anew while Undo is offered is not cleared with the one before, and shows once Undo has passed', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const at = new Date(NOW + 1).toISOString();
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:read': (p) => ok({ ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    store.swipeClear(store.inbox.needs[0]);
    t.emit('post:changed', { sessionManagerId: 'sm-1', post: askPost({ title: 'And now?', postedAt: at, updatedAt: at }) });
    await vi.advanceTimersByTimeAsync(UNDO_MS + 10);
    expect(t.sent.filter((s) => s.method === 'post:read')).toEqual([]);
    expect(store.pending).toEqual([]);
    expect(store.inbox.needs.map((r) => (r as PostRow).post.title)).toEqual(['And now?']);
    store.stop();
  });

  it('what was cleared stays away where the daemon says only that it was read, and comes back when it is asked anew', async () => {
    const at = (ms: number) => new Date(NOW + ms).toISOString();
    let post = askPost();
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [post] }),
      'post:read': (p) => ok({ ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(await store.clearAll(store.inbox.needs)).toBeNull();
    expect(store.inbox.needs).toEqual([]);

    post = askPost({ readAt: at(1), updatedAt: at(1) });
    t.emit('post:changed', { sessionManagerId: 'sm-1', post });
    expect(store.inbox.needs).toEqual([]);
    await store.refresh();
    expect(store.inbox.needs).toEqual([]);

    t.emit('post:changed', { sessionManagerId: 'sm-1', post: askPost({ postedAt: at(2), updatedAt: at(2) }) });
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['post:n-ask']);
    store.stop();
  });

  it('"Got it" on a call to act that takes a reply holds where the daemon says only that it was read', async () => {
    const act = (over: Record<string, unknown> = {}) => askPost({ kind: 'action', surface: null, replyable: true, ...over });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [act()] }),
      'post:read': (p) => ok({ ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const [row] = store.inbox.needs;
    expect(await store.markRead((row as Extract<typeof row, { kind: 'post' }>).post)).toBeNull();
    const at = new Date(NOW + 1).toISOString();
    t.emit('post:changed', { sessionManagerId: 'sm-1', post: act({ readAt: at, updatedAt: at }) });
    expect(store.inbox.needs).toEqual([]);
    store.stop();
  });

  it.each([
    ['cleared', 'post:read', {}, (s: Store) => s.clearAll(s.inbox.needs)],
    ['marked with "Got it"', 'post:read', { kind: 'action', surface: null, replyable: true }, (s: Store) => s.markRead((s.inbox.needs[0] as PostRow).post)]
  ] as const)('a question asked anew while its host answers stays, when the one before is %s', async (_name, method, over, press) => {
    const at = new Date(NOW + 1).toISOString();
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost(over)] }),
      [method]: (p) => {
        t.emit('post:changed', { sessionManagerId: 'sm-1', post: askPost({ ...over, title: 'And now?', postedAt: at, updatedAt: at }) });
        return ok({ ids: p.ids });
      }
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(await press(store)).toBeNull();
    // It names the one that was on the screen.
    expect(t.sent.filter((s) => s.method === method).map((s) => s.payload.versions)).toEqual([{ 'n-ask': ASKED }]);
    expect(store.inbox.needs.map((r) => (r as PostRow).post.title)).toEqual(['And now?']);
    store.stop();
  });

  it('a page that closes inside the window clears what was swiped, as the user asked', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost()] }),
      'post:read': (p) => ok({ ids: p.ids })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await vi.advanceTimersByTimeAsync(0);
    store.swipeClear(store.inbox.needs[0]);
    store.stop();
    expect(t.sent.some((s) => s.method === 'post:read')).toBe(true);
  });
});

describe('every terminal, grouped by project', () => {
  const listing = (rows: unknown[]) => ok({ sessionManagerId: 'sm-1', processes: rows });

  it('lists idle shells and terminals the classifier has no word for, under the project the daemon names', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:listActivity': () =>
        listing([
          { processId: 'p-shell', sessionManagerId: 'sm-1', state: 'idle', project: { key: 'repo:/w/demo', name: 'demo' } },
          { processId: 'p-new', sessionManagerId: 'sm-1', state: 'unknown', project: { key: 'repo:/w/demo', name: 'demo' } },
          { processId: 'p-agent', sessionManagerId: 'sm-1', state: 'working', agent: 'claude' }
        ]),
      'project:list': () => ok({ projects: [{ key: 'repo:/w/demo', name: 'demo', lastActive: new Date(NOW).toISOString() },
        { key: 'repo:/w/web', name: 'web', lastActive: new Date(NOW - 1000).toISOString() }] })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();

    const [host] = store.terminals;
    const byName = Object.fromEntries(host.projects.map((g) => [g.name, g.cards.map((c) => c.processId)]));
    expect(byName.demo.sort()).toEqual(['p-new', 'p-shell']);
    expect(byName['Other terminals']).toEqual(['p-agent']);
    // A project the host knows with nothing running is offered for a new terminal.
    expect(byName.web).toEqual([]);
    store.stop();
  });

  it('"New terminal here" asks the daemon with the project key only, and opens what it started', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:spawnInProject': () => ok({ processId: 'p-started', sessionManagerId: 'sm-1', name: 'bash' })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();

    expect(await store.newTerminal({ key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null })).toBeNull();
    expect(t.sent.find((s) => s.method === 'process:spawnInProject')?.payload).toEqual({ project: 'repo:/w/web' });
    expect(store.opened?.processId).toBe('p-started');
    expect(store.opened?.project).toEqual({ key: 'repo:/w/web', name: 'web', branch: null });
    store.stop();
  });

  it('a WSL host\'s Windows shell is started by its name; only the ones it can open are offered', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'shell:list': () => ok({ windows: { shells: [
        { command: 'windows:pwsh', name: 'p', title: 'PowerShell 7 (Windows · DEVBOX)', available: true },
        { command: 'windows:ps-bash', name: 'b', title: 'b', available: false }
      ] } }),
      'process:spawnInProject': () => ok({ processId: 'p-win', sessionManagerId: 'sm-r', name: 'windows:pwsh' })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const project = { key: 'repo:/w/web', name: 'web', hostKey: 'wsl:Ubuntu', via: 'sm-r' };
    expect((await store.windowsShells(project)).map((s) => s.command)).toEqual(['windows:pwsh']);
    expect(await store.newTerminal(project, 'windows:pwsh')).toBeNull();
    expect(t.sent.find((s) => s.method === 'process:spawnInProject')?.payload)
      .toEqual({ project: 'repo:/w/web', shell: 'windows:pwsh', sessionManagerId: 'sm-r' });
    store.stop();
  });

  it('a command to run is not in the request, and the terminal it was started for gets it once', async () => {
    let answers = 0;
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      // The first answer is lost: a terminal may have started, with nothing typed into it.
      'process:spawnInProject': () => ++answers === 1
        ? { ok: false, error: new RpcError('timeout', 'process:spawnInProject', 'c', 'No answer') }
        : ok({ processId: 'p-run', sessionManagerId: 'sm-1', name: 'bash' })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const place = { id: 'local|web', label: 'web', key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null };
    store.run.line = 'npm test';
    expect(await store.run.go(place)).toBe(false);
    expect(store.run.problem?.text).toBe('No answer. The command has not run.');
    expect(store.run.line).toBe('npm test');
    expect(await store.run.go(place)).toBe(true);
    expect(store.opened?.processId).toBe('p-run');
    expect(store.run.line).toBe('');
    expect(t.sent.filter((s) => s.method === 'process:spawnInProject').map((s) => s.payload))
      .toEqual([{ project: 'repo:/w/web' }, { project: 'repo:/w/web' }]);
    expect(store.run.takeLine('p-other')).toBeNull();
    expect(store.run.takeLine('p-run')).toBe('npm test');
    expect(store.run.takeLine('p-run')).toBeNull();
    store.stop();
  });

  it('a terminal opened while a slow host starts the new one stays in front', async () => {
    let started!: (outcome: RpcOutcome<unknown>) => void;
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:listActivity': () => ok({ processes: [{ processId: 'p-shell', sessionManagerId: 'sm-1', state: 'idle', title: 'bash' }] }),
      'process:spawnInProject': () => new Promise<RpcOutcome<unknown>>((r) => (started = r))
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();

    const asked = store.newTerminal({ key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null });
    expect(store.open('p-shell')).toBe(true);
    started(ok({ processId: 'p-started', sessionManagerId: 'sm-1' }));
    expect(await asked).toBeNull();
    expect(store.opened?.processId).toBe('p-shell');
    // The new one is in the list.
    expect(store.open('p-started')).toBe(true);
    store.stop();
  });

  it('a terminal that starts after the user went to a chat or another project stays in the list', async () => {
    let started!: (outcome: RpcOutcome<unknown>) => void;
    let place = 'terminals';
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:listActivity': () => ok({ processes: [] }),
      'process:spawnInProject': () => new Promise<RpcOutcome<unknown>>((r) => (started = r))
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false, where: () => place });
    store.start();
    await settle();
    const asked = store.newTerminal({ key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null });
    place = 'chat';
    started(ok({ processId: 'p-started', sessionManagerId: 'sm-1' }));
    expect(await asked).toBeNull();
    expect(store.opened).toBeNull();
    expect(store.open('p-started')).toBe(true);
    store.stop();
  });

  it('says why when the web host refuses it (no Full terminal scope)', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:spawnInProject': () => ({ ok: false, error: new RpcError('backend', 'process:spawnInProject', 'c', 'Turn on Full terminal for this phone') })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    expect(await store.newTerminal({ key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null })).toMatch(/Full terminal/);
    expect(store.opened).toBeNull();
    store.stop();
  });
});

describe('answering from the inbox card', () => {
  const waiting = { processId: 'p-ask', sessionManagerId: 'sm-r', state: 'needs-input', agent: 'claude', project: { key: 'repo:/w/demo', name: 'demo' } };

  it('a one-tap answer is the phone’s keys into that terminal, routed to its host', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'screen:input': () => ok({})
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const a = { ...(await import('./inbox-model')).parseActivity(waiting, NOW, undefined, { key: 'buildhost3', via: 'host:buildhost3' })! };
    expect(await store.quickKeys(a, '1', 'term:p-ask')).toBeNull();
    expect(t.sent.find((s) => s.method === 'screen:input')?.payload).toEqual({ processId: 'p-ask', data: btoa('1'), sessionManagerId: 'host:buildhost3' });
    store.stop();
  });

  it('a quick reply goes into the agent’s terminal at once as the user’s words, and a refusal is said in words', async () => {
    let reply: RpcOutcome<unknown> = ok({ status: 'delivered', submitted: true });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'msg:send': () => reply
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    const a = (await import('./inbox-model')).parseActivity(waiting, NOW)!;
    expect(await store.quickReply(a, ' continue ', 'term:p-ask')).toBeNull();
    expect(t.sent.find((s) => s.method === 'msg:send')?.payload).toEqual({ processId: 'p-ask', text: 'continue' });
    reply = { ok: false, error: new RpcError('backend', 'msg:send', 'c', 'refused', { code: 'draft-present' }) };
    expect(await store.quickReply(a, 'yes', 'term:p-ask')).toMatch(/unsent line/);
    expect(store.rowStatus('term:p-ask')?.error).toMatch(/unsent line/);
    store.stop();
  });

  it('a one-tap answer refused as held is not sent after all when its question has changed', async () => {
    let lines = ['Do you want to proceed?', '❯ 1. Yes', '  2. No'];
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'process:listActivity': () => ok({ processes: [waiting] }),
      'process:preview': () => ok({ previews: { 'p-ask': { lines } } }),
      'msg:send': () => ({ ok: false, error: new RpcError('backend', 'msg:send', 'c', 'refused', { code: 'held', holderClientId: 'win-1' }) }),
      'screen:input': (p) => (p.force ? ok({})
        : { ok: false, error: new RpcError('backend', 'screen:input', 'c', 'refused', { code: 'held', holderClientId: 'win-1' }) })
    });
    vi.useFakeTimers({ now: NOW });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => true });
    store.start();
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS);
    expect(store.preview('p-ask')).toEqual(lines);
    const a = (await import('./inbox-model')).parseActivity(waiting, NOW)!;
    const typed = () => t.sent.filter((s) => s.method === 'screen:input').map((s) => s.payload.force);

    expect(await store.quickKeys(a, '1', 'term:p-ask')).toMatch(/Type here anyway/);
    expect(await store.typeAnyway('term:p-ask')).toBeNull();
    expect(typed()).toEqual([undefined, 'win-1']);

    await store.quickKeys(a, '1', 'term:p-ask');
    // The same entries, as agents' menus have: only the question above them differs.
    lines = ['Delete the branch?', '❯ 1. Yes', '  2. No'];
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS);
    expect(await store.typeAnyway('term:p-ask')).toMatch(/Nothing was sent. The terminal asks something else/);
    expect(typed()).toEqual([undefined, 'win-1', undefined]);
    expect(store.rowStatus('term:p-ask')?.held).toBeNull();

    // A quick reply was meant for that question too.
    await store.quickReply(a, 'yes', 'term:p-ask');
    lines = ['Push to main?', '❯ 1. Yes', '  2. No'];
    await vi.advanceTimersByTimeAsync(PREVIEW_INTERVAL_MS);
    expect(await store.typeAnyway('term:p-ask')).toMatch(/Nothing was sent/);
    expect(t.sent.filter((s) => s.method === 'msg:send')).toHaveLength(1);

    // Changed since the last look at it: the prompt is read again before anything goes in.
    await store.quickReply(a, 'yes', 'term:p-ask');
    lines = ['Force the push?', '❯ 1. Yes', '  2. No'];
    expect(await store.typeAnyway('term:p-ask')).toMatch(/Nothing was sent/);

    // The link was lost and the prompt cannot be read: not sent, and still offered.
    await store.quickReply(a, 'yes', 'term:p-ask');
    t.link('disconnected');
    lines = null as never;
    expect(await store.typeAnyway('term:p-ask')).toMatch(/not here yet/);
    expect(store.rowStatus('term:p-ask')?.held).not.toBeNull();
    expect(t.sent.filter((s) => s.method === 'msg:send' && s.payload.force)).toHaveLength(0);

    // And it can be let go.
    await store.quickReply(a, 'yes', 'term:p-ask');
    store.dismissHeld('term:p-ask');
    expect(store.rowStatus('term:p-ask')).toBeUndefined();
    store.stop();
  });

  it('a project’s messages are its posts and its terminals’ questions', async () => {
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [askPost({ projectKey: 'repo:/w/demo' }), askPost({ id: 'n-other', projectKey: 'repo:/w/web' })] }),
      'process:listActivity': () => ok({ sessionManagerId: 'sm-1', processes: [{ ...waiting, sessionManagerId: 'sm-1' }] })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    expect(store.rowsForProject('repo:/w/demo', 'local').map((r) => r.key).sort()).toEqual(['post:n-ask', 'term:p-ask']);
    store.stop();
  });

  it('a project’s Messages lists its notices, and looking reads them on their host; post:changed turns them read', async () => {
    const news = (id: string, over: Record<string, unknown> = {}) => ({
      id, projectKey: 'repo:/w/demo', projectName: 'demo', kind: 'update', title: `News ${id}`, state: 'open', readAt: null,
      createdAt: new Date(NOW - 30_000).toISOString(), updatedAt: new Date(NOW - 30_000).toISOString(), from: { processId: 'p-claude' }, ...over
    });
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [news('s1'), news('s2', { readAt: new Date(NOW).toISOString() })] }),
      'post:read': () => ok({ ids: ['s1'] })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    await settle();
    const rows = store.rowsForProject('repo:/w/demo', 'local');
    expect(rows.map((r) => `${r.section}:${r.key}`).sort()).toEqual(['notice:post:s1', 'notice:post:s2']);
    // The phone's inbox is unchanged: informing notices are the project sheet's, not Needs you / Done.
    expect([...store.inbox.needs, ...store.inbox.done]).toEqual([]);

    const unread = rows.flatMap((r) => (r.kind === 'post' && r.post.readAt === null ? [r.post] : []));
    expect(await store.readNotices(unread)).toBeNull();
    expect(t.sent.filter((s) => s.method === 'post:read').map((s) => s.payload)).toEqual([{ sessionManagerId: 'sm-1', ids: ['s1'] }]);
    // Nothing is marked by the page: the daemon's frame is what turns it read.
    const readAtOf = (key: string) => store.rowsForProject('repo:/w/demo', 'local').flatMap((r) => (r.kind === 'post' && r.key === key ? [r.post.readAt] : []))[0];
    expect(readAtOf('post:s1')).toBeNull();
    t.emit('post:changed', { sessionManagerId: 'sm-1', post: news('s1', { readAt: new Date(NOW).toISOString(), updatedAt: new Date(NOW).toISOString() }) });
    const now = store.rowsForProject('repo:/w/demo', 'local');
    expect(now.every((r) => r.kind === 'post' && r.post.readAt !== null)).toBe(true);
    store.stop();
  });

  describe('project summary', () => {
    it('asks the project’s host for that project, through the web host (no routing id), and reads it', async () => {
      const { fixtureReply } = await import('$lib/components/project/project-fixtures');
      const t = fakeTransport({ 'project:summary': () => ok(fixtureReply()) });
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      const s = await store.projectSummary({ hostKey: 'wsl:Ubuntu', key: 'origin:github.com/acme/web' });
      expect(t.sent.filter((x) => x.method === 'project:summary').map((x) => x.payload))
        .toEqual([{ hostKey: 'wsl:Ubuntu', key: 'origin:github.com/acme/web' }]);
      expect(s.error).toBeNull();
      expect(s.view?.state).toBe('needs-input');
    });

    it('a failed ask is an error in words, never an empty project', async () => {
      const t = fakeTransport({});
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      const s = await store.projectSummary({ hostKey: 'local', key: 'repo:demo' });
      expect(s.view).toBeNull();
      expect(s.error).toContain('project:summary');
    });

    it('open says whether the phone lists the terminal', async () => {
      const t = fakeTransport({
        'process:listActivity': () => ok({ processes: [{ processId: 'p-1', sessionManagerId: 'sm-1', state: 'idle' }] })
      });
      const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
      store.start();
      await settle();
      expect(store.open('p-unknown')).toBe(false);
      expect(store.open('p-1')).toBe(true);
    });
  });
});

/** Replies and pushes reach the phone by two ways nothing orders, over a slow link. */
describe('a listing older than a push', () => {
  const consentSurface = () => ({ id: 'beagle-consent-1', ownerProcessId: 'p-asks', carrier: 'daemon', kind: 'markdown', placement: 'panel', title: 'Allow?', data: { markdown: 'x' }, actions: [], state: 'fresh', seq: 1 });
  const quiet = { 'surface:list': () => ok({ surfaces: [] }), 'project:list': () => ok({ projects: [] }), 'process:listActivity': () => ok({ processes: [] }) };

  it('a question posted while the host is being listed again reaches the phone', async () => {
    const answers: Array<(v: RpcOutcome<unknown>) => void> = [];
    let first = true;
    const list = (rev: number, ...posts: unknown[]) => ok({ sessionManagerId: 'sm-1', daemonInstanceId: 'd', rev, posts });
    const t = fakeTransport({
      ...quiet,
      'post:list': () => {
        if (first) { first = false; return list(5); }
        return new Promise<RpcOutcome<unknown>>((r) => { answers.push(r); });
      }
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.emit('post:changed', { sessionManagerId: 'sm-1', daemonInstanceId: 'd', rev: 7, post: askPost({ id: 'n-7' }) });   // 6 was lost
    t.emit('post:changed', { sessionManagerId: 'sm-1', daemonInstanceId: 'd', rev: 8, post: askPost({ id: 'n-8' }) });
    answers[0](list(7, askPost({ id: 'n-7' })));
    await settle();
    expect(answers).toHaveLength(2);
    answers[1](list(8, askPost({ id: 'n-7' }), askPost({ id: 'n-8' })));
    await settle();
    expect(store.inbox.needs.map((r) => r.key).sort()).toEqual(['post:n-7', 'post:n-8']);
    store.stop();
  });

  it('a terminal that ended, and a consent answered, while they were being listed do not come back', async () => {
    let activity!: (v: RpcOutcome<unknown>) => void;
    let surfaces!: (v: RpcOutcome<unknown>) => void;
    const t = fakeTransport({
      'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
      'project:list': () => ok({ projects: [] }),
      'surface:list': () => new Promise<RpcOutcome<unknown>>((r) => { surfaces = r; }),
      'process:listActivity': () => new Promise<RpcOutcome<unknown>>((r) => { activity = r; })
    });
    const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false });
    store.start();
    await settle();
    t.emit('process:exited', { processId: 'p-gone' });
    t.emit('surface:removed', { id: 'beagle-consent-1', ownerProcessId: 'p-asks' });
    activity(ok({ processes: [{ processId: 'p-gone', state: 'needs-input' }, { processId: 'p-here', state: 'needs-input' }] }));
    surfaces(ok({ surfaces: [consentSurface()] }));
    await settle();
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['term:p-here']);
    store.stop();
  });
});
