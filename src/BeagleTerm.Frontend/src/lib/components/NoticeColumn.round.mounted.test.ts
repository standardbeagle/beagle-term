// @vitest-environment jsdom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/** The panel's round of questions over the REAL posts and questions stores: a press meant for one question never answers another. */

// Force Svelte's client build (the server build's flushSync never runs its callback, and nothing re-renders).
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

const { handlers, mockSend, mockTryRequest } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockTryRequest: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
vi.mock('$lib/stores/rpc', async (orig) => ({
  ...(await orig<typeof import('$lib/stores/rpc')>()),
  tryRequest: (...a: unknown[]) => mockTryRequest(...a)
}));
vi.mock('mermaid', () => ({ default: { initialize: () => {}, render: async () => ({ svg: '<svg></svg>' }) } }));

vi.mock('$lib/stores/overlay-manager.svelte', async (orig) => ({
  ...(await orig<typeof import('$lib/stores/overlay-manager.svelte')>()),
  getOverlayManager: () => undefined
}));

import { mount, unmount, tick, flushSync } from 'svelte';
Element.prototype.scrollIntoView ??= function scrollIntoView() {};
import NoticeColumn from './NoticeColumn.svelte';
import { posts } from '$lib/stores/posts.svelte';
import { questionsStore } from '$lib/stores/questions.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';

const ask = (id: string, minute: number, extra: Record<string, unknown> = {}) => ({
  id, projectKey: 'origin:github.com/acme/app', projectName: 'app', kind: 'action', severity: 'info', title: `Pick ${id}`, body: null, actions: [],
  from: { processId: `p-${id}`, name: 'claude', agent: 'claude' },
  createdAt: `2026-12-01T09:0${minute}:00Z`, updatedAt: `2026-12-01T09:0${minute}:00Z`, readAt: null, state: 'open', answerable: true,
  question: { options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], recommended: ['a'], multiple: false, freeText: false },
  ...extra
});
const closed = { state: 'answered', answerable: false, answer: { choices: ['b'], text: null, via: 'event', at: 'x' } };

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;
const queue = () => host.querySelector<HTMLElement>('[data-testid="notice-column"]')!;
const shownPost = () => queue().querySelector<HTMLElement>('[data-testid="post-card"]')?.dataset.postId;
const send = () => queue().querySelector<HTMLButtonElement>('[data-testid="post-send"]')!;
const key = (k: string, over: KeyboardEventInit = {}) =>
  (document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...over }));
const answered = () => mockTryRequest.mock.calls.filter(([m]) => /:answer$/.test(m as string)).map(([, p]) => (p as { id: string }).id);
const change = (post: unknown) => { for (const h of [...(handlers.get('post:changed') ?? [])]) h({ sessionManagerId: 'sm1', post }); };
async function settle() {
  for (let i = 0; i < 4; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

beforeEach(async () => {
  posts.reset();
  noticeColumn.reset();
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: [ask('q1', 0), ask('q2', 1), ask('q3', 2)] } });
  await posts.refresh('sm1', null);
  mockTryRequest.mockImplementation(async (m: string, p: { id?: string }) =>
    /:answer$/.test(m) ? { ok: true, value: { post: ask(p.id!, 0, closed) } } : { ok: true, value: {} });
  questionsStore().show('post:local:q1');
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(NoticeColumn as never, { target: host, props: {} } as never) as Record<string, unknown>;
  await settle();
  expect(shownPost()).toBe('q1');
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
  if (mounted) unmount(mounted);
  mounted = null;
  host.remove();
  questionsStore().reset();
});

describe('the round of questions, when the question on screen changes by itself', () => {
  it('Enter, a number and a click meant for the question before answer nothing, and it says so', async () => {
    change(ask('q1', 0, closed));
    await settle();
    expect(shownPost()).toBe('q2');
    key('2');
    key('Enter');
    send().click();
    await settle();
    expect(answered()).toEqual([]);
    expect(queue().querySelector('button[data-option="b"]')!.getAttribute('aria-pressed')).toBe('false');
    expect(queue().querySelector('[data-testid="question-changed"]')!.textContent).toContain('just changed');

    vi.advanceTimersByTime(701);
    key('Enter');
    await settle();
    expect(answered()).toEqual(['q2']);
  });

  it('its own answer opens the next one ready at once, though not to a held Enter', async () => {
    key('Enter');
    await settle();
    expect(shownPost()).toBe('q2');
    key('Enter', { repeat: true });
    await settle();
    expect(answered()).toEqual(['q1']);
    key('Enter');
    await settle();
    expect(answered()).toEqual(['q1', 'q2']);
  });

  it('stepping and skipping hold nothing: the user is where they went', async () => {
    key('j');
    await settle();
    expect(shownPost()).toBe('q2');
    key('s');
    await settle();
    expect(shownPost()).toBe('q3');
    key('Enter');
    await settle();
    expect(answered()).toEqual(['q3']);
  });

  it('an answer that was refused leaves the question to go some other way, and that is held', async () => {
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: new Error('The host said no.') });
    key('Enter');
    await settle();
    expect(shownPost()).toBe('q1');
    change(ask('q1', 0, closed));
    await settle();
    expect(shownPost()).toBe('q2');
    key('Enter');
    await settle();
    expect(answered()).toEqual(['q1']);
  });
});
