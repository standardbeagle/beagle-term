// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * Posts never render among the terminals (post-placement.ts): a terminal's title bar has only a button for
 * the posts it owns, and no row above the output says it; the button opens the post column at that terminal's post; another agent's posts never
 * count on it; a new post never takes focus from a terminal the user is typing in; and a request for the
 * old placements (an interview popup, a review card in the pane) is redirected to the column.
 */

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

const { handlers, mockSend, mockTryRequest, overlays } = vi.hoisted(() => ({
  overlays: { current: undefined as unknown },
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

vi.mock('$lib/stores/overlay-manager.svelte', async (orig) => ({
  ...(await orig<typeof import('$lib/stores/overlay-manager.svelte')>()),
  windowOverlayManager: () => overlays.current
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import SurfaceStrip from '$lib/components/surfaces/SurfaceStrip.svelte';
import NoticeColumn from '$lib/components/NoticeColumn.svelte';
import PostCard from '$lib/components/posts/PostCard.svelte';
import PostMarker from '$lib/components/posts/PostMarker.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railSources } from '$lib/stores/rail-sources';
import { performInboxAct } from '$lib/utils/inbox-open';

const post = (id: string, owner: string, extra: Record<string, unknown> = {}) => ({
  id,
  projectKey: 'origin:github.com/acme/app',
  projectName: 'app',
  kind: 'action',
  severity: 'info',
  title: `Question ${id}`,
  actions: [],
  from: { processId: owner, name: `claude · ${owner}`, agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z',
  updatedAt: '2026-12-01T09:00:00Z',
  readAt: null,
  answerable: true,
  state: 'open',
  ...extra
});

const surface = (id: string, owner: string, extra: Record<string, unknown> = {}) => ({
  id, ownerProcessId: owner, kind: 'markdown', placement: 'panel', state: 'fresh', seq: 1, title: id,
  emitter: { name: owner }, actions: [{ id: 'approve', label: 'Approve', effect: { type: 'event' } }], data: { markdown: `# ${id}` },
  ...extra
});

const mounted: Array<Record<string, unknown>> = [];
let host: HTMLElement | null = null;

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

function render<P extends Record<string, unknown>>(component: unknown, props: P): HTMLElement {
  host ??= document.body.appendChild(document.createElement('div'));
  const target = host.appendChild(document.createElement('div'));
  mounted.push(mount(component as never, { target, props } as never) as Record<string, unknown>);
  return target;
}

async function listed(list: unknown[]) {
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: list } });
  await notices.refresh('sm1', null);
}

beforeEach(() => {
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
  desktopStore.cleanup();
  desktopStore.initialize();
  for (const h of handlers.get('desktop:restored') ?? [])
    h({ desktops: [{ id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] }] });
  flushSync();
  notices.reset();
  surfaces.reset();
  noticeColumn.reset();
  overlays.current = undefined;
});

afterEach(() => {
  for (const m of mounted.splice(0)) unmount(m);
  host?.remove();
  host = null;
});

describe('where a post may show', () => {
  it('a question renders no card among the terminals, only its owner\'s marker; a live display stays', async () => {
    await listed([
      post('q-plan', 'p-a', { surface: { id: 'plan', kind: 'markdown', actions: [] }, thread: 'plan', createdAt: '2026-12-01T08:00:00Z' }),
      post('q-iv', 'p-a', { surface: { id: 'iv', kind: 'frame', actions: [] }, thread: 'iv' })
    ]);
    // A review its emitter waits on (asked for placement panel), an interview (asked for overlay), and a pinned note.
    surfaces.changed({ sessionId: 'sm1', surface: surface('plan', 'p-a', { review: { state: 'pending', since: '2026-12-01T09:00:00Z' } }) });
    surfaces.changed({ sessionId: 'sm1', surface: surface('iv', 'p-a', { kind: 'frame', placement: 'overlay', data: { app: 'beagle-interview/1', status: 'asking', questions: [] } }) });
    surfaces.changed({ sessionId: 'sm1', surface: surface('note', 'p-a', { placement: 'pinned', actions: [] }) });
    const pane = render(SurfaceStrip, { processId: 'p-a', panels: false });
    const title = render(PostMarker, { owners: ['p-a'], inTitle: true });
    await settle();

    expect(pane.querySelector('[data-testid="surface-plan"]')).toBeNull();
    expect(pane.querySelector('[data-testid="interview-chip"]')).toBeNull();
    expect(pane.querySelector('[data-testid="post-card"]')).toBeNull();
    expect(pane.querySelector('[data-testid="surface-note"]')).not.toBeNull();
    expect(pane.querySelector('[data-testid="post-marker"]'), 'a row above the terminal').toBeNull();
    const marker = title.querySelector<HTMLElement>('[data-testid="post-marker"]')!;
    expect(marker.dataset).toMatchObject({ count: '2', waits: 'new', postId: 'q-plan' });
    expect(marker.getAttribute('aria-label')).toBe('Asks you 2 things: Question q-plan');
  });

  it('says nothing of a terminal for a question no terminal asked', async () => {
    await listed([post('plan', '', { from: { processId: null, name: 'BeagleTerm', agent: null } })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'plan')!);
    await settle();
    const asker = document.querySelector('[data-testid="notice-column"] [data-testid="post-asker"]')!;
    expect(asker.textContent).toContain('BeagleTerm');
    expect(asker.textContent).not.toContain('terminal is not');
  });

  it.each([
    ['acp', 'acp-s1', 's1'],
    ['claude', 'p-claude', 'p-claude']
  ] as const)('the question of an /%s chat on a desktop here leads to the chat', async (kind, poster, sessionId) => {
    const selectChat = vi.fn();
    overlays.current = { getOrCreateOverlay: (id: string) => ({ selectChat: (...a: unknown[]) => selectChat(id, ...a) }) };
    const gone = railSources.registerChats('dA', () => [{ id: 'slot-1', kind, ownerProcessId: null, processId: null, session: { sessionId } } as never]);
    await listed([post('q', poster)]);
    const card = render(PostCard, { post: notices.all[0] });
    await settle();
    const button = card.querySelector<HTMLButtonElement>('[data-testid="post-owner-link"]')!;
    expect(button.textContent).toBe('Show chat');
    button.click();
    expect(selectChat).toHaveBeenCalledExactlyOnceWith('dA', kind, 'slot-1');

    gone();
    await settle();
    expect(card.querySelector('[data-testid="post-owner-link"]')).toBeNull();
  });

  it('says nothing of a terminal for a chat that is not open here', async () => {
    await listed([post('q', 'acp-elsewhere')]);
    const card = render(PostCard, { post: notices.all[0] });
    await settle();
    const asker = card.querySelector('[data-testid="post-asker"]')!;
    expect(asker.textContent).toContain('its chat is not open in this window');
    expect(asker.textContent).not.toContain('terminal');
  });

  it("the marker opens the post column at that terminal's post, focused, with who asked", async () => {
    await listed([post('qa', 'p-a'), post('qb', 'p-b')]);
    const paneA = render(PostMarker, { owners: ['p-a'], inTitle: true });
    const paneB = render(PostMarker, { owners: ['p-b'], inTitle: true });
    render(NoticeColumn, {});
    await settle();

    paneB.querySelector<HTMLButtonElement>('[data-testid="post-marker"]')!.click();
    await vi.waitFor(() => expect(noticeColumn.ref?.noticeId).toBe('qb'));
    await settle();
    await vi.waitFor(() => expect(document.activeElement?.getAttribute('data-testid')).toBe('post-card'));
    const card = document.querySelector<HTMLElement>('[data-testid="notice-column"] [data-testid="post-card"]')!;
    expect(card.dataset.owner).toBe('p-b');
    expect(card.querySelector('[data-testid="post-asker"]')?.textContent).toContain('claude · p-b');
    expect(card.querySelector('[data-testid="post-asker"]')?.textContent).toContain('app');
    expect(document.activeElement).toBe(card);

    // Two askers stay two posts: A's marker opens A's, in its own card.
    expect(card.querySelector('[data-testid="post-owner-link"], .muted')).not.toBeNull();
    paneA.querySelector<HTMLButtonElement>('[data-testid="post-marker"]')!.click();
    await vi.waitFor(() => expect(noticeColumn.ref?.noticeId).toBe('qa'));
    await settle();
    expect(document.querySelectorAll('[data-testid="post-card"]')).toHaveLength(1);
    expect(document.querySelector<HTMLElement>('[data-testid="post-card"]')!.dataset.owner).toBe('p-a');
  });

  it('beside options, a notice says the field for the user\'s own words is optional; with nothing to choose it does not', async () => {
    const question = (options: unknown[]) => ({ question: { options, multiple: false, freeText: true } });
    await listed([
      post('choose', 'p-a', question([{ id: 'ship', label: 'Ship it' }])),
      post('words', 'p-a', question([]))
    ]);
    const optional = async (id: string) => {
      const target = render(PostCard, { post: notices.all.find((p) => p.id === id)! });
      await settle();
      expect(target.querySelector('[data-testid="post-reply"]')).not.toBeNull();
      return target.querySelectorAll('.reply [data-testid="optional-mark"]').length;
    };
    expect(await optional('choose')).toBe(1);
    expect(await optional('words')).toBe(0);
  });

  it('on a host from before posts a panel that asks is in the panel too, and the marker leads there', async () => {
    const review = { state: 'pending', since: '2026-12-01T09:00:00Z' };
    for (const placement of ['panel', 'pinned']) surfaces.changed({ sessionId: 'sm-old', surface: surface(`old-${placement}`, 'p-a', { placement, review }) });
    const pane = render(SurfaceStrip, { processId: 'p-a', panels: false });
    const title = render(PostMarker, { owners: ['p-a'], inTitle: true });
    await settle();
    expect(pane.querySelector('[data-testid^="surface-old"]')).toBeNull();
    const marker = title.querySelector<HTMLElement>('[data-testid="post-marker"]')!;
    expect(marker.dataset.count).toBe('2');
    marker.click();
    expect(noticeColumn.otherKey).toBe('surface:p-a:old-panel');
  });

  it("another agent's question beside a terminal never counts on that terminal's marker", async () => {
    await listed([post('qb', 'p-b')]);
    const paneA = render(PostMarker, { owners: ['p-a'], inTitle: true });
    const paneB = render(PostMarker, { owners: ['p-b'], inTitle: true });
    await settle();
    expect(paneA.querySelector('[data-testid="post-marker"]')).toBeNull();
    expect(paneB.querySelector<HTMLElement>('[data-testid="post-marker"]')?.dataset.count).toBe('1');
  });

  it('a question arriving while the user types in a terminal takes no focus and opens nothing', async () => {
    await listed([]);
    render(PostMarker, { owners: ['p-a'], inTitle: true });
    render(NoticeColumn, {});
    const typing = host!.appendChild(document.createElement('textarea'));
    typing.focus();
    await settle();

    notices.changed({ sessionId: 'sm1', post: post('qa', 'p-a') });
    surfaces.changed({ sessionId: 'sm1', surface: surface('iv', 'p-a', { kind: 'frame', data: { app: 'beagle-interview/1', status: 'asking', questions: [] } }) });
    await settle();

    expect(document.activeElement).toBe(typing);
    expect(noticeColumn.isOpen).toBe(false);
    expect(host!.querySelector('[data-testid="post-marker"]')).not.toBeNull();
  });

  it('a request for the old placements — the interview popup, a review card in its pane — opens the column instead', async () => {
    await listed([post('r1', 'p-a', { surface: { id: 'iv', kind: 'frame', actions: [] }, thread: 'iv' })]);
    surfaces.changed({ sessionId: 'sm1', surface: surface('iv', 'p-a', { kind: 'frame', placement: 'overlay', data: { app: 'beagle-interview/1', status: 'asking', questions: [] } }) });
    render(NoticeColumn, {});
    await settle();

    performInboxAct({ act: 'answer-interview', ownerProcessId: 'p-a', surfaceId: 'iv' });
    await vi.waitFor(() => expect(noticeColumn.ref?.noticeId).toBe('r1'));
    expect(noticeColumn.otherKey).toBeNull();

    noticeColumn.reset();
    performInboxAct({ act: 'open-review', ref: null, ownerProcessId: 'p-a', surfaceId: 'iv' });
    await vi.waitFor(() => expect(noticeColumn.ref?.noticeId).toBe('r1'));
  });

  it('a card whose holder says nothing (the carousel) says itself that the terminal it is about is gone', async () => {
    // The host answers, and knows no such terminal.
    mockTryRequest.mockImplementation(async (type: unknown) =>
      ({ ok: true, value: type === 'process:unplaced' ? { status: 'ok', processes: [] } : {} }));
    const target = document.body.appendChild(document.createElement('div'));
    const card = mount(PostCard, { target, props: { post: { ...post('n1', 'p1'), hostKey: 'local', sessionManagerId: 'sm1', terminal: { processId: 'gone', name: 'neon' } } as never } });
    try {
      flushSync();
      const button = target.querySelector<HTMLButtonElement>('[data-testid="post-owner-link"]')!;
      expect(button.textContent).toBe('Go to neon');
      button.click();
      await vi.waitFor(() => { flushSync(); expect(target.querySelector('[data-testid="post-refusal"]')?.textContent).toContain('“neon” is on no desktop'); });
    } finally {
      await unmount(card);
      target.remove();
    }
  });
});
