// @vitest-environment jsdom
import { afterAll, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

/** The one list of what waits for the user, over the real stores it reads: when the daemons are asked, and what ends a wait. */

// Force Svelte's client build (see QuestionQueueDialog.mounted.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const { handlers, mockTryRequest } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockTryRequest: vi.fn()
}));
vi.mock('./messages', () => ({
  send: () => {},
  on: (type: string, handler: (payload: unknown) => void) => {
    handlers.set(type, (handlers.get(type) ?? new Set()).add(handler));
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
vi.mock('./rpc', async (orig) => ({
  ...(await orig<typeof import('./rpc')>()),
  tryRequest: (...a: unknown[]) => mockTryRequest(...a)
}));

import { flushSync } from 'svelte';
import { hostLinks } from './host-links.svelte';
import { inboxStore } from './inbox.svelte';
import { PLAN_CHANGED_MS } from './plan-source.svelte';
import { posts } from './posts.svelte';
import { processActivity } from './process-activity.svelte';
import { questionsStore } from './questions.svelte';

const emit = (type: string, payload: unknown) => { for (const h of [...(handlers.get(type) ?? [])]) h(payload); };
const asks = () => mockTryRequest.mock.calls.filter(([type]) => type === 'plan:attention').length;
/** The terminals this computer's daemon says are at a prompt. */
let atPrompt: string[] = [];
/** The notices, and the items whose plan asks something, that it lists. */
let asking: string[] = [];
let planned: string[] = [];
/** Its answers wait for this, whatever it read when it was asked. */
let held: Promise<void> | null = null;
let silent = false;
const answer = () => {
  const needsYou = [
    ...atPrompt.map((id) => ({ kind: 'waiting', title: `${id} asks`, since: 1, owner: { processId: id, name: id } })),
    ...asking.map((id) => ({ kind: 'question', title: `Pick ${id}`, since: 2, noticeId: id })),
    ...planned.map((id) => ({ kind: 'question', title: `About ${id}`, since: 3, itemId: id }))
  ];
  return { hosts: [{ hostKey: 'local', label: 'This computer', kind: 'local', error: null, result: { at: 1, daemonInstanceId: 'd1', needsYouTotal: needsYou.length, needsYou } }] };
};
const attention = async () => {
  if (silent) return { ok: false, error: new Error('no answer') };
  const read = answer();
  await held;
  return { ok: true, value: read };
};
const pass = async (ms: number) => { await vi.advanceTimersByTimeAsync(ms); flushSync(); };

beforeAll(async () => {
  vi.useFakeTimers();
  mockTryRequest.mockImplementation(async (type: string) => (type === 'plan:attention' ? attention() : { ok: true, value: type === 'post:list' ? { posts: [] } : {} }));
  hostLinks.start();
  questionsStore();
  flushSync();
  await pass(0);
});
afterAll(() => {
  hostLinks.stop();
  vi.useRealTimers();
});
beforeEach(async () => {
  atPrompt = [];
  asking = [];
  planned = [];
  held = null;
  silent = false;
  processActivity.reset();
  posts.reset();
  await posts.refresh('sm1', null);
  await askAgain();
  inboxStore().reset();
});

/** Past the ask that a change brings, and answered. */
const settled = () => pass(2 * PLAN_CHANGED_MS);
const askAgain = async () => { emit('backlog:changed', {}); await settled(); };

const question = (id: string, over: Record<string, unknown> = {}) => ({
  id, projectKey: 'origin:github.com/acme/app', projectName: 'app', kind: 'action', severity: 'info', title: `Pick ${id}`, body: null, actions: [],
  from: { processId: null, name: 'claude', agent: 'claude' }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null, cleared: false,
  state: 'open', answerable: true, question: { options: [{ id: 'a', label: 'A' }], recommended: [], multiple: false, freeText: false }, ...over
});
const posted = (id: string, over: Record<string, unknown> = {}) => { emit('post:changed', { sessionManagerId: 'sm1', post: question(id, over) }); flushSync(); };
const removed = (id: string) => { emit('post:removed', { sessionManagerId: 'sm1', ids: [id], reason: 'dismissed' }); flushSync(); };

/** The rows under Needs you, after checking that the badge, the bar and Ctrl+Alt+J say and go the same. */
function rows(): string[] {
  const inbox = inboxStore();
  const keys = inbox.lists.needs.map((e) => e.key);
  expect(inbox.count).toBe(keys.length);
  expect(questionsStore().total).toBe(keys.length);
  inbox.reset();
  expect(keys.map(() => inbox.advance()?.key)).toEqual(keys);
  return keys;
}
/** Sends an ask whose answer is what the daemon knows now, and arrives when the returned function is called. */
async function askNow(): Promise<() => Promise<void>> {
  let arrive = () => {};
  held = new Promise((r) => { arrive = r; });
  emit('backlog:changed', {});
  await pass(PLAN_CHANGED_MS);
  held = null;
  return async () => { arrive(); await pass(0); };
}

describe('what waits for the user', () => {
  it('asks again soon after a host has connected, not only at the next poll', async () => {
    const before = asks();
    emit('host:linked', { sessionManagerId: 'host:second', connectionKey: 'second', epoch: 1 });
    await pass(PLAN_CHANGED_MS);
    expect(asks()).toBe(before + 1);
  });

  it('drops a prompt that was answered elsewhere, although the window asks for a secret on that terminal', async () => {
    atPrompt = ['p1'];
    processActivity.apply({ processId: 'p1', state: 'needs-input', evidence: 'Do you want to proceed?' });
    processActivity.hold('p1', 'Asking whether KEY may be used on this host', 'consent-1');
    flushSync();
    await settled();
    expect(questionsStore().total).toBe(1);

    // The daemon's own word, before it is asked again.
    processActivity.apply({ processId: 'p1', state: 'working' });
    flushSync();
    expect(questionsStore().total).toBe(0);
  });
});

/** The steps of tests/Statewalk/models/checked/needs-you-one-list.kdl. */
describe('when a question has a row in the Inbox', () => {
  it('has one from the push on, and an answer that was asked for before it came does not take it away', async () => {
    const arrives = await askNow();
    posted('q1');
    expect(rows()).toEqual(['project-notice:q1']);
    asking = ['q1'];
    await arrives();
    expect(rows()).toEqual(['project-notice:q1']);
    await settled();
    expect(rows()).toEqual(['project-notice:q1']);
  });

  it('has none from its end on, and an answer that was asked for before that does not bring it back', async () => {
    asking = ['q1'];
    posted('q1');
    await settled();
    const arrives = await askNow();
    asking = [];
    removed('q1');
    expect(rows()).toEqual([]);
    await arrives();
    expect(rows()).toEqual([]);
    await settled();
    expect(rows()).toEqual([]);
  });

  it('leaves at once when the user puts it away, and comes back when it is asked anew', async () => {
    asking = ['q1'];
    posted('q1');
    await settled();
    expect(rows()).toHaveLength(1);
    posted('q1', { readAt: '2026-12-01T09:01:00Z', cleared: true });
    expect(rows()).toEqual([]);
    posted('q1', { updatedAt: '2026-12-01T09:05:00Z' });
    expect(rows()).toHaveLength(1);
  });

  it('goes by the daemon for what the window is never told of', async () => {
    planned = ['b1'];
    await askAgain();
    expect(rows()).toEqual(['listed:local:b1']);
    planned = [];
    await askAgain();
    expect(rows()).toEqual([]);
  });

  it('leaves out what the window holds and its daemon, asked since, does not list', async () => {
    posted('q1');
    expect(rows()).toHaveLength(1);
    await settled();
    expect(rows()).toEqual([]);
  });

  it('keeps the last word of a daemon that gives no answer', async () => {
    planned = ['b1'];
    await askAgain();
    silent = true;
    planned = [];
    await askAgain();
    expect(rows()).toEqual(['listed:local:b1']);
  });

  it('lists a message that asks nothing under To review, not counted', async () => {
    // As a live agent posts it: the user could write back to it, which does not make it a question.
    posted('n1', { question: null, replyable: true, title: 'The nightly crashed', from: { processId: 'p1', name: 'claude', agent: 'claude' } });
    expect(rows()).toEqual([]);
    await settled();
    expect(rows()).toEqual([]);
    expect(inboxStore().lists.review.map((e) => e.title)).toEqual(['The nightly crashed']);
  });
});
