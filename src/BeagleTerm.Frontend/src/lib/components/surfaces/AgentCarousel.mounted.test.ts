// @vitest-environment jsdom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * What stands above an agent's terminal, over the REAL posts, surfaces and agent-detail stores: its pinned notes one at a time, only a
 * marker for what it posted (the window's panel shows that), and the collapse is the desktop's (written as its attachment, read back on
 * restore).
 */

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

import { mount, unmount, tick, flushSync } from 'svelte';
Element.prototype.scrollIntoView ??= function scrollIntoView() {};
import AgentCarousel from './AgentCarousel.svelte';
import { posts } from '$lib/stores/posts.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';
import { agentDetail, AGENT_DETAIL_KIND } from '$lib/stores/agent-detail.svelte';

const OWNER = 'p-agent';

const asked = (id: string, extra: Record<string, unknown> = {}) => ({
  id, projectKey: 'origin:github.com/acme/app', projectName: 'app', kind: 'action', severity: 'info', title: `Pick one ${id}`, actions: [],
  from: { processId: OWNER, name: 'claude \u00b7 app', agent: 'claude' }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z',
  readAt: null, state: 'open', answerable: true,
  question: { options: [{ id: 'pg', label: 'Postgres' }, { id: 'sq', label: 'SQLite' }], recommended: ['pg'], multiple: false, freeText: false },
  ...extra
});
const note = (id: string, time: string, extra: Record<string, unknown> = {}) => ({
  id, ownerProcessId: OWNER, kind: 'markdown', placement: 'pinned', state: 'fresh', seq: 1, title: `Note ${id}`,
  data: { markdown: `Body of ${id}` }, actions: [], updatedAt: `2026-12-01T${time}:00Z`, ...extra
});

let host: HTMLElement | null = null;
const mounted: Array<Record<string, unknown>> = [];

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

async function listed(list: unknown[]) {
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { posts: list } });
  await posts.refresh('sm1', null);
  await settle();
}

async function pinned(...notes: unknown[]) {
  for (const surface of notes) surfaces.changed({ sessionId: 'sm1', surface });
  await settle();
}

function render(props: Record<string, unknown>) {
  host ??= document.body.appendChild(document.createElement('div'));
  const target = host.appendChild(document.createElement('div'));
  mounted.push(mount(AgentCarousel as never, { target, props } as never) as Record<string, unknown>);
}

const q = (sel: string) => host?.querySelector<HTMLElement>(sel) ?? null;
const carousel = () => q('[data-testid="agent-carousel"]');
const count = () => q('[data-testid="agent-carousel-count"]')?.textContent?.trim();
const slideTitle = () => q('[data-testid="agent-carousel-slide"]')?.getAttribute('aria-label');

beforeEach(() => {
  // jsdom has no ResizeObserver; the carousel measures its card with one (bind:clientHeight).
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
  posts.reset();
  surfaces.reset();
  agentDetail.reset();
  noticeColumn.reset();
  mockSend.mockClear();
});

afterEach(() => {
  for (const m of mounted.splice(0)) unmount(m);
  host?.remove();
  host = null;
  vi.unstubAllGlobals();
});

describe('AgentCarousel', () => {
  it('does not keep the height of a card that left for the one that comes after it', async () => {
    let height = 281;
    const measured = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockImplementation(() => height);
    try {
      render({ owners: [OWNER], desktopId: 'd1' });
      await pinned(note('tall', '09:00'));
      const room = () => q('[data-testid="agent-carousel-slide"]')?.parentElement?.style.minHeight ?? '';
      expect(room()).toContain('285px');
      await pinned(note('tall', '09:00', { state: 'closed' }));
      height = 97;
      await pinned(note('small', '09:10'));
      expect(slideTitle()).toContain('Note small');
      expect(room()).not.toContain('285px');
    } finally {
      measured.mockRestore();
    }
  });

  it('draws nothing the agent posted: a question, a page and a report are in the panel, and nothing stands above the terminal', async () => {
    const review = { state: 'pending', since: '2026-12-01T09:00:00Z' };
    await listed([
      asked('q1'),
      asked('page', { title: 'Read the plan', surface: { id: 'plan', kind: 'frame', actions: [] } }),
      asked('news', { kind: 'update', answerable: false, question: null, title: 'It is done' })
    ]);
    await pinned(note('plan', '09:00', { kind: 'frame', placement: 'panel', data: { html: '<h1>Plan</h1>' }, review }));
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(carousel()).toBeNull();
    for (const card of ['post-card', 'surface-plan']) expect(q(`[data-testid="${card}"]`)).toBeNull();
    expect(q('iframe')).toBeNull();
    expect(host!.firstElementChild!.childElementCount, 'a row above the terminal').toBe(0);
  });

  it('is empty when the agent has posted and pinned nothing', async () => {
    await listed([asked('other', { from: { processId: 'p-other', name: null, agent: null } })]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(host!.textContent!.trim()).toBe('');
    expect(host!.querySelector('button')).toBeNull();
  });

  it('shows one note at a time, newest first, with a count, prev / next, dots and the panels\' keys', async () => {
    await listed([asked('q1')]);
    await pinned(note('a', '09:00'), note('b', '09:10'), note('c', '09:20'));
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(carousel()!.getAttribute('aria-roledescription')).toBe('carousel');
    expect(host!.querySelectorAll('[data-testid="agent-carousel-slide"]')).toHaveLength(1);
    expect(host!.querySelectorAll('[data-testid="agent-carousel-dot"]')).toHaveLength(3);
    expect(slideTitle()).toBe('1 of 3: Note c');
    expect(q('[data-testid="post-marker"]')).toBeNull();

    const click = (id: string) => q(`[data-testid="agent-carousel-${id}"]`)!.click();
    const key = (k: string) => carousel()!.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
    const steps: Array<[() => unknown, string]> = [
      [() => click('next'), '2 / 3'], [() => click('prev'), '1 / 3'], [() => click('prev'), '3 / 3'], [() => key('ArrowRight'), '1 / 3'],
      [() => key('j'), '2 / 3'], [() => key('k'), '1 / 3'], [() => key('End'), '3 / 3'], [() => key('Home'), '1 / 3']
    ];
    for (const [step, expected] of steps) {
      step();
      await settle();
      expect(count()).toBe(expected);
    }
    key('d');
    key('Escape');
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(true);
    expect(mockTryRequest.mock.calls.some(([m]) => /dismiss|answer|read/.test(m as string))).toBe(false);
  });

  it('makes a note that arrives current without taking focus', async () => {
    await pinned(note('a', '09:00'), note('b', '09:10'));
    const outside = document.body.appendChild(document.createElement('button'));
    outside.focus();
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    await pinned(note('c', '09:20'));
    expect(slideTitle()).toBe('1 of 3: Note c');
    expect(document.activeElement).toBe(outside);
    outside.remove();
  });

  it('a press on its way when the note shown goes by itself never presses the one that came', async () => {
    const button = { actions: [{ id: 'go', label: 'Merge', effect: { type: 'event' } }] };
    await pinned(note('a', '09:00', button), note('b', '09:10', button));
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    const merge = () => [...carousel()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Merge')!;
    vi.useFakeTimers();
    try {
      await pinned(note('b', '09:10', { ...button, state: 'closed', seq: 2 }));
      expect(slideTitle()).toContain('Note a');
      mockTryRequest.mockClear();
      merge().click();
      await settle();
      expect(mockTryRequest).not.toHaveBeenCalled();
      expect(q('[data-testid="question-changed"]')!.textContent).toContain('just changed');
      vi.advanceTimersByTime(701);
      merge().click();
      await settle();
      expect(mockTryRequest.mock.calls.map(([, p]) => (p as { id?: string }).id)).toContain('a');
    } finally {
      vi.useRealTimers();
    }
  });

  it("collapses to a strip, kept as the desktop's attachment, and comes back collapsed on restore", async () => {
    await listed([asked('q')]);
    await pinned(note('a', '09:00'), note('b', '09:10'));
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();

    q('[data-testid="agent-carousel-collapse"]')!.click();
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(true);
    expect(q('[data-testid="agent-carousel-strip-text"]')!.textContent).toBe('2 pinned notes');
    expect(q('[data-testid="post-marker"]')).toBeNull();
    expect(q('[data-testid="agent-carousel-slide"]')).toBeNull();
    expect(mockSend).toHaveBeenCalledWith('desktop:recordAttachment', expect.objectContaining({
      desktopId: 'd1', kind: AGENT_DETAIL_KIND, payload: { collapsed: true, standard: [] }
    }));

    // A reload: the store starts empty and the restored attachment brings the choice back.
    agentDetail.reset();
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(false);
    agentDetail.restore('d1', [{ kind: AGENT_DETAIL_KIND, payload: { collapsed: true, standard: [] } }]);
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(true);

    q('[data-testid="agent-carousel-expand"]')!.click();
    await settle();
    expect(count()).toBe('1 / 2');
    expect(mockSend).toHaveBeenLastCalledWith('desktop:forgetAttachment', { id: 'agent-detail:d1' });
  });
});
