import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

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

import { notices } from './posts.svelte';
import { UNDO_MS } from './dismiss-all.svelte';
import { onlyInforms } from './post-model';
import { hostLinks } from './host-links.svelte';

const AT = '2026-12-01T09:00:00Z';
const LATER = '2026-12-01T09:00:02Z';
const HOST = 'dev@buildhost1:22';
const ROUTE = `host:${HOST}`;

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id, projectKey: 'host:', projectName: 'this machine', kind: 'update', severity: 'error', demand: 'outcome', key: `beagleterm.server.service.added.${id}`,
  title: `The service ${id} was added or changed in services.kdl`, actions: [], from: { processId: null, name: 'BeagleTerm', agent: null },
  createdAt: AT, updatedAt: AT, postedAt: AT, readAt: null, cleared: false, waits: 'none', ...extra
});
const asked = { options: [{ id: 'a', label: 'A' }], recommended: [], multiple: false, freeText: true };
/** Everything that waits for an answer, by the way it asks. */
const WAITING: Record<string, Record<string, unknown>> = {
  question: { key: null, kind: 'action', demand: null, question: asked, answerable: true, waits: 'new' },
  'question already looked at': { key: null, question: asked, answerable: true, waits: 'seen', readAt: AT },
  'question in plain words': { key: null, demand: 'decide', title: 'Which one first' },
  'reply box': { key: null, replyable: true, answerable: true, waits: 'new' },
  errand: { key: null, errand: { url: 'https://example.com/device', state: 'waiting', watched: false } },
  'permission request': { key: 'beagleterm.server.trust.x', kind: 'action', demand: null, actions: [{ id: 'trust', label: 'Trust', effect: 'event' }] },
  'news with a button its agent waits on': { key: null, actions: [{ id: 'go', label: 'Go on', effect: 'event' }] },
  'something to be done': { key: null, kind: 'action', demand: 'blocked' },
  'add-on that does not work': { key: 'beagleterm.server.addon.state.web' }
};

async function listed(route: string, host: string | null, list: unknown[]) {
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: list } });
  await notices.refresh(route, host);
}
const dismissals = () => mockTryRequest.mock.calls.filter(([t]) => t === 'post:dismiss').map(([, p]) => p as { sessionManagerId: string; ids: string[]; versions: Record<string, string> });
const shown = () => notices.inInbox.map((n) => n.id).sort();

describe('dismiss all: every notice that only wants to be read, in one press', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    notices.reset();
    mockTryRequest.mockReset();
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    hostLinks.start();
  });
  afterEach(() => {
    emit('host:unlinked', { connectionKey: HOST });
    vi.useRealTimers();
  });

  it.each(Object.entries(WAITING))('leaves a %s', async (_what, extra) => {
    await listed('sm1', null, [wire('news'), wire('waits', extra)]);
    expect(notices.all.filter(onlyInforms).map((n) => n.id)).toEqual(['news']);
    // Even when it is handed one.
    notices.dismissAll(notices.all);
    await vi.advanceTimersByTimeAsync(UNDO_MS);
    expect(dismissals().map((d) => d.ids)).toEqual([['news']]);
    expect(notices.find('local', 'waits')).toMatchObject({ state: 'open', dismissedAt: null });
  });

  it('a button that only opens something asks nothing', async () => {
    await listed('sm1', null, [wire('a', { actions: [{ id: 'log', label: 'Open the log', effect: 'open-file:/srv/log' }] })]);
    expect(notices.all.filter(onlyInforms)).toHaveLength(1);
  });

  it('takes them off every list at once, and off their host when the time to undo has passed', async () => {
    await listed('sm1', null, [wire('a'), wire('b')]);
    notices.dismissAll(notices.all);
    expect(notices.dismissedAll).toMatchObject({ text: '2 notices dismissed.', undo: expect.any(Function) });
    expect(shown()).toEqual([]);
    expect(notices.unreadCount(notices.find('local', 'a')!.windowKey)).toBe(0);
    await vi.advanceTimersByTimeAsync(UNDO_MS - 1);
    expect(dismissals()).toEqual([]);
    await vi.advanceTimersByTimeAsync(1);
    expect(dismissals()).toEqual([{ sessionManagerId: 'sm1', ids: expect.arrayContaining(['a', 'b']), versions: { a: AT, b: AT } }]);
    expect(notices.gone('local', 'a')?.reason).toBe('dismissed');
    expect(notices.dismissedAll).toBeNull();
  });

  it('undone, all of them are back as they were and their host heard nothing', async () => {
    await listed('sm1', null, [wire('a'), wire('b')]);
    notices.dismissAll(notices.all);
    notices.dismissedAll!.undo!();
    expect(notices.dismissedAll).toBeNull();
    expect(shown()).toEqual(['a', 'b']);
    expect(notices.unread).toHaveLength(2);
    await vi.advanceTimersByTimeAsync(UNDO_MS * 2);
    expect(dismissals()).toEqual([]);
  });

  it('leaves what comes in after the press, also when it is posted again under the key of one that went', async () => {
    await listed('sm1', null, [wire('a'), wire('b')]);
    notices.dismissAll(notices.all);
    emit('post:changed', { sessionId: 'sm1', post: wire('c') });
    emit('post:changed', { sessionId: 'sm1', post: wire('b', { title: 'It was changed once more', postedAt: LATER, updatedAt: LATER }) });
    expect(shown()).toEqual(['b', 'c']);
    await vi.advanceTimersByTimeAsync(UNDO_MS);
    expect(dismissals().map((d) => d.ids)).toEqual([['a']]);
    expect(shown()).toEqual(['b', 'c']);
  });

  it('leaves one that says something else since the press, and one that asks since', async () => {
    await listed('sm1', null, [wire('a'), wire('b'), wire('c')]);
    notices.dismissAll(notices.all);
    // Redrawn under its id: `postedAt` stands (PostStore.Refresh).
    emit('post:changed', { sessionId: 'sm1', post: wire('b', { title: 'Another line', updatedAt: LATER }) });
    emit('post:changed', { sessionId: 'sm1', post: wire('c', { question: asked, answerable: true, waits: 'new' }) });
    expect(shown()).toEqual(['b', 'c']);
    await vi.advanceTimersByTimeAsync(UNDO_MS);
    expect(dismissals().map((d) => d.ids)).toEqual([['a']]);
    expect(shown()).toEqual(['b', 'c']);
  });

  it('a second press does not wait for the first, and only it can be undone', async () => {
    await listed('sm1', null, [wire('a'), wire('b')]);
    notices.dismissAll([notices.find('local', 'a')!]);
    const first = notices.dismissedAll!;
    notices.dismissAll([notices.find('local', 'b')!]);
    await vi.advanceTimersByTimeAsync(0);
    expect(dismissals().map((d) => d.ids)).toEqual([['a']]);
    first.undo!();
    expect(notices.dismissedAll).not.toBeNull();
    notices.dismissedAll!.undo!();
    expect(shown()).toEqual(['b']);
  });

  it('asks a host for no more than it takes in one request', async () => {
    await listed('sm1', null, Array.from({ length: 501 }, (_, i) => wire(`n${i}`)));
    notices.dismissAll(notices.all);
    await vi.advanceTimersByTimeAsync(UNDO_MS);
    expect(dismissals().map((d) => d.ids.length)).toEqual([500, 1]);
    expect(notices.all).toEqual([]);
  });

  it('why the first press left something is still said after the second', async () => {
    await listed('sm1', null, [wire('a'), wire('b')]);
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'Not now.' } });
    notices.dismissAll([notices.find('local', 'a')!]);
    notices.dismissAll([notices.find('local', 'b')!]);
    await vi.advanceTimersByTimeAsync(UNDO_MS);
    expect(shown()).toEqual(['a']);
    expect(notices.dismissedAll).toEqual({ text: expect.stringMatching(/^1 on .+ stayed: Not now\.$/), undo: null });
  });

  describe('on several hosts', () => {
    const linkUp = () => emit('host:linked', { sessionManagerId: ROUTE, connectionKey: HOST, hostLabel: 'buildhost1', epoch: 1 });

    it('one that is away keeps its notices, and that is said; the others go', async () => {
      await listed('sm1', null, [wire('here')]);
      await listed(ROUTE, HOST, [wire('there'), wire('there-too')]);
      notices.dismissAll(notices.all);
      expect(notices.dismissedAll?.text).toBe('1 notice dismissed. 2 on buildhost1 stayed: it is not connected.');
      expect(shown()).toEqual(['there', 'there-too']);
      await vi.advanceTimersByTimeAsync(UNDO_MS);
      expect(dismissals().map((d) => d.ids)).toEqual([['here']]);
      // What stayed is said until it is closed.
      expect(notices.dismissedAll).toEqual({ text: '2 on buildhost1 stayed: it is not connected.', undo: null });
      notices.closeDismissedAll();
      expect(notices.dismissedAll).toBeNull();
    });

    it('with every host away nothing goes and there is nothing to undo', async () => {
      await listed(ROUTE, HOST, [wire('there')]);
      notices.dismissAll(notices.all);
      expect(notices.dismissedAll).toEqual({ text: '1 on buildhost1 stayed: it is not connected.', undo: null });
      expect(shown()).toEqual(['there']);
    });

    it('one that does not answer holds nobody up, and its notices are listed again with the reason', async () => {
      linkUp();
      await listed('sm1', null, [wire('here')]);
      await listed(ROUTE, HOST, [wire('there')]);
      let refuse: (v: unknown) => void = () => {};
      mockTryRequest.mockImplementation((type: string, p: { sessionManagerId: string }) =>
        type === 'post:dismiss' && p.sessionManagerId === ROUTE ? new Promise((r) => (refuse = r)) : Promise.resolve({ ok: true, value: {} }));
      notices.dismissAll(notices.all);
      await vi.advanceTimersByTimeAsync(UNDO_MS);
      expect(notices.find('local', 'here')).toBeUndefined();
      expect(shown()).toEqual([]);
      refuse({ ok: false, error: { message: 'No answer in time' } });
      await vi.advanceTimersByTimeAsync(0);
      expect(notices.dismissedAll).toEqual({ text: '1 on buildhost1 stayed: No answer in time', undo: null });
      expect(shown()).toEqual(['there']);
    });
  });
});
