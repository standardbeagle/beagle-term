// @vitest-environment jsdom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The agent detail view's top carousel over the REAL posts, surfaces and agent-detail stores: hidden with
 * nothing to show, one card at a time with a count and prev / next, a question answered anywhere leaves it,
 * and the collapse is the desktop's (written as its attachment, read back on restore).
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
import { agentDetail, AGENT_DETAIL_KIND } from '$lib/stores/agent-detail.svelte';

const OWNER = 'p-agent';

const wire = (id: string, at: string, extra: Record<string, unknown> = {}) => ({
  id,
  projectKey: 'origin:github.com/acme/app',
  projectName: 'app',
  kind: 'update',
  severity: 'info',
  title: `Report ${id}`,
  body: `Body of ${id}.`,
  actions: [],
  from: { processId: OWNER, name: 'claude · app', agent: 'claude' },
  createdAt: at,
  updatedAt: at,
  readAt: null,
  state: 'open',
  ...extra
});
const question = (id: string, at: string, extra: Record<string, unknown> = {}) => wire(id, at, {
  kind: 'action', title: `Pick one ${id}`, answerable: true,
  question: { options: [{ id: 'pg', label: 'Postgres' }, { id: 'sq', label: 'SQLite' }], recommended: ['pg'], multiple: false, freeText: false },
  ...extra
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
  mockSend.mockClear();
});

afterEach(() => {
  for (const m of mounted.splice(0)) unmount(m);
  host?.remove();
  host = null;
  vi.unstubAllGlobals();
});

describe('AgentCarousel', () => {
  it('is not drawn at all when the agent has posted nothing', async () => {
    await listed([wire('other', '2026-12-01T09:00:00Z', { from: { processId: 'p-other', name: null, agent: null } })]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(carousel()).toBeNull();
  });

  it('shows one card at a time, question first, with a count, prev / next, and keyboard arrows', async () => {
    await listed([
      wire('older', '2026-12-01T09:00:00Z'),
      wire('newer', '2026-12-01T10:00:00Z'),
      question('q1', '2026-12-01T08:00:00Z')
    ]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();

    const el = carousel()!;
    expect(el.getAttribute('aria-roledescription')).toBe('carousel');
    expect(count()).toBe('1 / 3');
    expect(host!.querySelectorAll('[data-testid="agent-carousel-slide"]')).toHaveLength(1);
    expect(slideTitle()).toBe('1 of 3: Pick one q1');
    expect(q('[data-testid="post-question"]')).not.toBeNull();

    q('[data-testid="agent-carousel-next"]')!.click();
    await settle();
    expect(count()).toBe('2 / 3');
    expect(slideTitle()).toBe('2 of 3: Report newer');

    q('[data-testid="agent-carousel-prev"]')!.click();
    q('[data-testid="agent-carousel-prev"]')!.click();
    await settle();
    expect(count()).toBe('3 / 3');
    expect(slideTitle()).toBe('3 of 3: Report older');

    el.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    await settle();
    expect(count()).toBe('1 / 3');
    expect(host!.querySelectorAll('[data-testid="agent-carousel-dot"]')).toHaveLength(3);
  });

  it("answers the panels' keys: J / K and Home / End between cards, D dismisses a notice, Esc only collapses (as on a question)", async () => {
    await listed([
      wire('older', '2026-12-01T09:00:00Z'),
      wire('newer', '2026-12-01T10:00:00Z'),
      question('q1', '2026-12-01T08:00:00Z')
    ]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    const key = (k: string) => carousel()!.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));

    key('j');
    await settle();
    expect(count()).toBe('2 / 3');
    key('k');
    await settle();
    expect(count()).toBe('1 / 3');
    key('End');
    await settle();
    expect(count()).toBe('3 / 3');
    key('Home');
    await settle();
    expect(count()).toBe('1 / 3');

    // D dismisses a notice; Esc never does (panel-close.ts: closing is never dismissing).
    key('j');
    await settle();
    expect(slideTitle()).toBe('2 of 3: Report newer');
    key('d');
    await settle();
    expect(mockTryRequest.mock.calls.some(([m, p]) => /:dismiss$/.test(m as string) && (p as { ids: string[] }).ids.includes('newer'))).toBe(true);
    expect(count()).toBe('2 / 2');

    key('End');
    await settle();
    key('Escape');
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(true);
    expect(mockTryRequest.mock.calls.filter(([m]) => /:dismiss$/.test(m as string))).toHaveLength(1);
    carousel()!.querySelector<HTMLButtonElement>('[data-testid="agent-carousel-expand"]')!.click();
    await settle();
    key('Home');
    await settle();
    expect(slideTitle()).toContain('Pick one q1');
    key('Escape');
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(true);
    expect(mockTryRequest.mock.calls.filter(([m]) => /:dismiss$/.test(m as string))).toHaveLength(1);
  });

  it('makes a card that arrives current without taking focus', async () => {
    await listed([wire('a', '2026-12-01T09:00:00Z'), wire('b', '2026-12-01T09:10:00Z')]);
    const outside = document.body.appendChild(document.createElement('button'));
    outside.focus();
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(slideTitle()).toContain('Report b');

    await listed([wire('a', '2026-12-01T09:00:00Z'), wire('b', '2026-12-01T09:10:00Z'), wire('c', '2026-12-01T09:20:00Z')]);
    expect(slideTitle()).toBe('1 of 3: Report c');
    expect(document.activeElement).toBe(outside);
    outside.remove();
  });

  it('drops a question answered elsewhere, and is hidden once nothing is left', async () => {
    await listed([question('q1', '2026-12-01T09:00:00Z')]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(count()).toBe('1 / 1');

    await listed([question('q1', '2026-12-01T09:00:00Z', { state: 'answered', answerable: false })]);
    expect(carousel()).toBeNull();
  });

  it('a press on its way when the question shown is answered elsewhere never answers the one that came', async () => {
    const both = (state: Record<string, unknown>) => [question('q1', '2026-12-01T09:00:00Z', state), question('q2', '2026-12-01T09:10:00Z')];
    await listed(both({}));
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(slideTitle()).toContain('q1');
    vi.useFakeTimers();
    try {
      await listed(both({ state: 'answered', answerable: false }));
      await settle();
      expect(slideTitle()).toContain('q2');
      mockTryRequest.mockClear();
      const press = () => {
        carousel()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
        q('[data-testid="post-send"]')!.click();
      };
      press();
      await settle();
      expect(mockTryRequest).not.toHaveBeenCalled();
      expect(q('[data-testid="question-changed"]')!.textContent).toContain('just changed');
      vi.advanceTimersByTime(701);
      press();
      await settle();
      expect(mockTryRequest.mock.calls.map(([, p]) => (p as { id?: string }).id)).toContain('q2');
    } finally {
      vi.useRealTimers();
    }
  });

  it('an interview that has only just come in opens at the first press: opening it answers nothing', async () => {
    const data = { app: 'beagle-interview/1', status: 'asking', title: 'Importer', round: 1, questions: [{ id: 'a', title: 'Which store?', kind: 'text' }] };
    await listed([]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    surfaces.changed({ sessionId: 'sm1', surface: {
      id: 'iv-1', ownerProcessId: OWNER, kind: 'frame', placement: 'panel', state: 'fresh', seq: 1, title: 'Importer', data, actions: [], updatedAt: '2026-12-01T09:00:00Z'
    } });
    await listed([wire('iv', '2026-12-01T09:00:00Z', { kind: 'action', answerable: true, title: 'Importer', surface: { id: 'iv-1', kind: 'frame', data } })]);
    const chip = q('[data-testid="interview-chip"]')!;
    expect(chip).not.toBeNull();
    const heard = vi.fn();
    chip.addEventListener('click', heard);
    chip.click();
    await settle();
    expect(heard).toHaveBeenCalled();
    expect(q('[data-testid="question-changed"]')!.textContent?.trim()).toBe('');
  });

  it("a panel this page closed itself gives way at once, with nothing said", async () => {
    await listed([question('q2', '2026-12-01T09:00:00Z')]);
    const panel = {
      id: 'panel', ownerProcessId: OWNER, kind: 'markdown', placement: 'pinned', state: 'fresh', seq: 1, title: 'Merge it?',
      data: { markdown: 'All green' }, actions: [{ id: 'go', label: 'Merge', effect: { type: 'event' } }], updatedAt: '2026-12-01T08:00:00Z'
    };
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    surfaces.changed({ sessionId: 'sm1', surface: panel });
    await settle();
    expect(slideTitle()).toContain('Merge it?');
    mockTryRequest.mockImplementation(async (type: string) => {
      if (type === 'surface:action') surfaces.changed({ sessionId: 'sm1', surface: { ...panel, seq: 2, state: 'closed' } });
      return { ok: true, value: {} };
    });
    [...carousel()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Merge')!.click();
    await settle();
    expect(slideTitle()).toContain('q2');
    expect(q('[data-testid="question-changed"]')!.textContent).toBe('');
    mockTryRequest.mockClear();
    q('[data-testid="post-send"]')!.click();
    await settle();
    expect(mockTryRequest.mock.calls.map(([, p]) => (p as { id?: string }).id)).toContain('q2');
  });

  it("collapses to a strip, kept as the desktop's attachment, and comes back collapsed on restore", async () => {
    await listed([wire('a', '2026-12-01T09:00:00Z'), question('q', '2026-12-01T09:05:00Z'), wire('b', '2026-12-01T09:10:00Z')]);
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();

    q('[data-testid="agent-carousel-collapse"]')!.click();
    await settle();
    expect(carousel()!.hasAttribute('data-collapsed')).toBe(true);
    expect(q('[data-testid="agent-carousel-strip-text"]')!.textContent).toBe('3 notices · 1 needs you');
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
    expect(count()).toBe('1 / 3');
    expect(mockSend).toHaveBeenLastCalledWith('desktop:forgetAttachment', { id: 'agent-detail:d1' });
  });

  it("shows the agent's pinned notes and panels as cards beside its posts", async () => {
    await listed([wire('a', '2026-12-01T09:00:00Z')]);
    surfaces.changed({ sessionId: 'sm1', surface: {
      id: 'note', ownerProcessId: OWNER, kind: 'markdown', placement: 'pinned', state: 'fresh', seq: 1,
      title: 'Scorecard', data: { markdown: 'weighted 7.88' }, actions: [], updatedAt: '2026-12-01T10:00:00Z'
    } });
    render({ owners: [OWNER], desktopId: 'd1' });
    await settle();
    expect(count()).toBe('1 / 2');
    expect(slideTitle()).toBe('1 of 2: Scorecard');
    expect(q('[data-testid="agent-carousel-slide"]')!.dataset.kind).toBe('surface');
  });
});
