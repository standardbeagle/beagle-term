/**
 * The window's half of the shared model of what waits on the user (docs/design/shared-attention.md): it renders the
 * daemon's posts and never decides on its own that one is settled. A lost `post:changed` is noticed by its revision
 * and repaired by listing again; an answer that lost the race to another client shows the post as it now stands,
 * never an error.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));
const attention = vi.hoisted(() => ({ request: vi.fn(), clear: vi.fn() }));
vi.mock('./attention.svelte', () => ({ attentionStore: attention }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: { locateDaemonProcess: () => undefined, locateDaemonProcessPane: () => undefined, desktops: [] }
}));

import { asksUser } from './post-model';
import { createPostsStore } from './posts.svelte';
import { answerSummary, closedWord } from '$lib/utils/post-answer';

const INSTANCE = 'daemon-1';
const question = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  projectKey: 'origin:github.com/acme/app',
  projectName: 'app',
  kind: 'action',
  severity: 'info',
  title: 'Which database?',
  actions: [],
  from: { processId: 'p-agent', name: 'claude · app', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z',
  updatedAt: '2026-12-01T09:00:00Z',
  readAt: null,
  state: 'open',
  question: { options: [{ id: 'pg', label: 'Postgres' }, { id: 'sqlite', label: 'SQLite' }], recommended: ['pg'], multiple: false, freeText: false },
  answerable: true,
  ...extra
});
const answered = (id: string, on: 'desktop' | 'web') => question(id, {
  state: 'answered',
  answerable: false,
  updatedAt: '2026-12-01T09:01:00Z',
  readAt: '2026-12-01T09:01:00Z',
  resolved: { reason: 'answered', at: '2026-12-01T09:01:00Z', on },
  answer: { choices: ['sqlite'], labels: ['SQLite'], via: 'event', at: '2026-12-01T09:01:00Z' }
});

describe('posts: the shared model in a window', () => {
  let posts: ReturnType<typeof createPostsStore>;
  async function listAt(rev: number, list: unknown[]) {
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: list, rev, daemonInstanceId: INSTANCE } });
    await posts.refresh('sm1', null);
  }

  beforeEach(() => {
    mockTryRequest.mockReset();
    posts = createPostsStore();
    posts.reset();
  });

  it('applies the next revision, and skips one the list already holds', async () => {
    await listAt(5, [question('q1')]);
    posts.changed({ sessionId: 'sm1', rev: 5, daemonInstanceId: INSTANCE, post: answered('q1', 'web') });
    expect(posts.find('local', 'q1')!.state).toBe('open');   // rev 5 is in the list
    posts.changed({ sessionId: 'sm1', rev: 6, daemonInstanceId: INSTANCE, post: answered('q1', 'web') });
    expect(posts.find('local', 'q1')!.state).toBe('answered');
    expect(posts.questions).toEqual([]);
    expect(mockTryRequest).toHaveBeenCalledTimes(1);
  });

  it('lists the host again when a revision is skipped (a lost frame), instead of keeping a settled question open', async () => {
    await listAt(5, [question('q1')]);
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [answered('q1', 'desktop')], rev: 8, daemonInstanceId: INSTANCE } });
    posts.changed({ sessionId: 'sm1', rev: 8, daemonInstanceId: INSTANCE, post: question('q2') });
    await vi.waitFor(() => expect(posts.find('local', 'q1')!.state).toBe('answered'));
    expect(mockTryRequest).toHaveBeenLastCalledWith('post:list', { sessionManagerId: 'sm1' });
    // The list is current to rev 8: the next change applies in order.
    posts.removed({ sessionId: 'sm1', rev: 9, daemonInstanceId: INSTANCE, ids: ['q1'], reason: 'over-cap' });
    expect(posts.find('local', 'q1')).toBeUndefined();
  });

  it('lists again when the daemon is a new one (it restarted)', async () => {
    await listAt(5, [question('q1')]);
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [], rev: 1, daemonInstanceId: 'daemon-2' } });
    posts.changed({ sessionId: 'sm1', rev: 1, daemonInstanceId: 'daemon-2', post: question('q3') });
    await vi.waitFor(() => expect(posts.find('local', 'q1')).toBeUndefined());
  });

  it('takes changes from a daemon before revisions as they come', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [question('q1')] } });
    await posts.refresh('sm1', null);
    posts.changed({ sessionId: 'sm1', post: answered('q1', 'desktop') });
    expect(posts.find('local', 'q1')!.state).toBe('answered');
  });

  it('an answer that lost the race shows how the question was settled, with no error', async () => {
    await listAt(1, [question('q1')]);
    mockTryRequest
      .mockResolvedValueOnce({ ok: false, error: { message: 'Already answered on the web client', payload: { code: 'answered' } } })
      .mockResolvedValueOnce({ ok: true, value: { post: answered('q1', 'web') } });
    const refused = await posts.answer(posts.find('local', 'q1')!, { choices: ['pg'] });
    expect(refused).toBeNull();
    expect(mockTryRequest.mock.calls[1][0]).toBe('post:answer');
    expect(mockTryRequest.mock.calls[1][1]).toMatchObject({ id: 'q1', choices: ['pg'], seen: '2026-12-01T09:00:00Z' });
    const now = posts.find('local', 'q1')!;
    expect(now.state).toBe('answered');
    expect(answerSummary(now)).toBe('You answered on the web client: SQLite (delivered).');
  });

  it('a question that changed since it was read is refused as superseded: re-read, and the user is told', async () => {
    await listAt(1, [question('q1')]);
    mockTryRequest
      .mockResolvedValueOnce({ ok: false, error: { message: 'This question changed since you saw it. Read it again before answering', payload: { code: 'superseded' } } })
      .mockResolvedValueOnce({ ok: true, value: { post: question('q1', { title: 'Which database now?', updatedAt: '2026-12-01T09:05:00Z' }) } });
    expect(await posts.answer(posts.find('local', 'q1')!, { choices: ['pg'] })).toMatch(/changed since you saw it/);
    expect(posts.find('local', 'q1')!.title).toBe('Which database now?');
  });

  it('keeps a question that was only opened on the lists, also of a daemon that does not say what was put away', async () => {
    const readAt = '2026-12-01T09:01:00Z';
    await listAt(1, [
      question('opened', { readAt }), question('put-away', { readAt, cleared: true }),
      question('told', { readAt, kind: 'update', answerable: false, question: null })
    ]);
    expect(posts.inInbox.map((p) => p.id)).toEqual(['opened']);
  });

  it('does not bring back what was put away when its daemon confirms it and does not say so, until it is posted anew', async () => {
    await listAt(1, [question('q1')]);
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    await posts.clear([posts.find('local', 'q1')!]);
    expect(posts.inInbox).toEqual([]);
    await listAt(2, [question('q1', { readAt: '2026-12-01T09:01:00Z' })]);
    expect(posts.inInbox).toEqual([]);
    await listAt(3, [question('q1', { updatedAt: '2026-12-01T09:05:00Z' })]);
    expect(posts.inInbox.map((p) => p.id)).toEqual(['q1']);
  });

  it.each<[string, boolean, Record<string, unknown>]>([
    ['a question, read or not', true, { readAt: '2026-12-01T09:01:00Z' }],
    ['an agent that wants something done', false, { question: null, title: 'The nightly crashed' }],
    ['one that asks in plain words', true, { question: null, title: 'Deploy it now?' }],
    ['an update that asks in plain words, read or not', true, { question: null, kind: 'update', title: 'Deploy it now?', readAt: '2026-12-01T09:01:00Z' }],
    ['one whose text ends on a question', true, { question: null, title: 'Deploy', body: 'All green.\nShall I go on?' }],
    ['a poster that says the choice is the user\'s, with buttons alone', true, { question: null, title: 'Deploy', demand: 'decide', answerable: false }],
    ['BeagleTerm\'s own call to act', true, { question: null, title: 'This folder wants to run commands', category: 'beagleterm.trust', answerable: false }],
    ['an update that asks nothing', false, { question: null, kind: 'update', title: 'Done', answerable: false }],
    ['one that was answered', false, { state: 'answered', answerable: false }]
  ])('until its daemon says it, %s: asks the user is %s', async (_, asking, over) => {
    await listAt(1, [question('q1', over)]);
    expect(asksUser(posts.find('local', 'q1')!)).toBe(asking);
  });

  it('phrases a dismissal by where it happened', async () => {
    await listAt(1, [question('q9', { state: 'dismissed', answerable: false, dismissedAt: '2026-12-01T09:02:00Z', resolved: { reason: 'dismissed', at: '2026-12-01T09:02:00Z', on: 'web' } })]);
    expect(closedWord(posts.find('local', 'q9')!)).toBe('Dismissed on the web client without an answer.');
  });
});
