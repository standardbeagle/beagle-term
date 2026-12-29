// @vitest-environment jsdom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The desktop's notice column over the REAL notices, notice-column and desktop stores: opened from the
 * rail's queue, it follows the notice live (a re-post by key replaces it in place), shows a withdrawn
 * or vanished notice as such instead of disappearing, and its actions, Mark read and Dismiss do what
 * the rail's do.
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

// Mermaid needs a layout engine happy-dom lacks; the column's part is placing what it returns.
const mermaidRender = vi.hoisted(() => vi.fn(async () => ({ svg: '<svg id="m"><rect width="4" height="4"/><text>Deploy</text><script>alert(1)</script></svg>' })));
vi.mock('mermaid', () => ({ default: { initialize: () => {}, render: mermaidRender } }));

const { planItems, planRefusal } = vi.hoisted(() => ({ planItems: [] as unknown[], planRefusal: { why: null as string | null } }));
vi.mock('$lib/stores/plan-item-open', () => ({ openPlanItem: (i: unknown) => { planItems.push(i); return planRefusal.why; } }));

import { mount, unmount, tick, flushSync } from 'svelte';

// jsdom (this file's environment: DOMPurify needs a DOM happy-dom does not get right, see markdown.ts)
// has no layout, so no scrollIntoView; ProjectNotices scrolls the notice it opens into view.
Element.prototype.scrollIntoView ??= function scrollIntoView() {};
import { askingPostsOf } from '$lib/utils/post-placement';
import { cardDrafts, draftKeyOf } from '$lib/stores/post-drafts';
// Loaded here first, as in MobileApp.mounted.test.ts: on a busy machine its first load can take over 5 s.
import './surfaces/interview/InterviewSurface.svelte';
import NoticeColumn from './NoticeColumn.svelte';
import ProjectNotices from './rail/ProjectNotices.svelte';
import NotificationToast from './NotificationToast.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { noticeColumn } from '$lib/stores/notice-column.svelte';
import { given } from '$lib/stores/given.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { questionsStore } from '$lib/stores/questions.svelte';
import { needsUser } from '$lib/stores/post-model';
import { RpcError } from '$lib/stores/rpc';
import { shownIn } from '../../test-setup/program-page';
import { waiting } from './plan/plan-fixtures';

const mockToast = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/notifications.svelte', async (orig) => {
  const real = await orig<typeof import('$lib/stores/notifications.svelte')>();
  real.notificationStore.showToast = mockToast;
  return real;
});

const PROJECT = 'origin:github.com/acme/app';

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id,
  projectKey: PROJECT,
  projectName: 'app',
  kind: 'update',
  severity: 'info',
  key: 'report',
  title: `Report ${id}`,
  body: 'The long report body.',
  actions: [],
  from: { processId: 'p-agent', name: 'claude · app', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z',
  updatedAt: '2026-12-01T09:00:00Z',
  readAt: null,
  ...extra
});

const mounted: Array<Record<string, unknown>> = [];
let host: HTMLElement | null = null;

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

async function settle() {
  for (let i = 0; i < 3; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

async function listed(list: unknown[]) {
  mockTryRequest.mockResolvedValueOnce({ ok: true, value: { notices: list } });
  await notices.refresh('sm1', null);
}

function render<P extends Record<string, unknown>>(component: unknown, props: P) {
  host ??= document.body.appendChild(document.createElement('div'));
  const target = host.appendChild(document.createElement('div'));
  mounted.push(mount(component as never, { target, props } as never) as Record<string, unknown>);
}

const column = () => host?.querySelector<HTMLElement>('[data-testid="notice-column"]') ?? null;
const button = (root: Element, label: string) =>
  [...root.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim() === label);

beforeEach(() => {
  mockTryRequest.mockReset();
  mockTryRequest.mockResolvedValue({ ok: true, value: {} });
  desktopStore.cleanup();
  desktopStore.initialize();
  emit('desktop:restored', {
    desktops: [{ id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] }]
  });
  flushSync();
  notices.reset();
  noticeColumn.reset();
  mockSend.mockClear();
  mockTryRequest.mockClear();
});

afterEach(() => {
  for (const m of mounted.splice(0)) unmount(m);
  host?.remove();
  host = null;
});

describe('NoticeColumn', () => {
  it("opens from the rail's queue on the active desktop, reads the notice, and shows its body", async () => {
    await listed([wire('n1')]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    render(NoticeColumn, {});
    await settle();
    expect(column()).toBeNull();

    host!.querySelector<HTMLButtonElement>('[data-testid="notice-open-beside"]')!.click();
    await settle();

    expect(noticeColumn.ref).toMatchObject({ hostKey: 'local', noticeId: 'n1', windowKey: PROJECT });
    expect(mockSend).toHaveBeenCalledWith('ui:pref:set', { key: 'noticeColumn.shown', value: JSON.stringify({ hostKey: 'local', noticeId: 'n1', windowKey: PROJECT }) });
    expect(mockTryRequest).toHaveBeenCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['n1'] });
    const col = column()!;
    expect(col.dataset.status).toBe('live');
    expect(col.textContent).toContain('Report n1');
    expect(col.querySelector('[data-testid="notice-column-body"]')?.textContent).toContain('The long report body.');
  });

  it('draws a rich body: markdown, a table, a file tree, a chart and a mermaid diagram, all sanitized', async () => {
    const body = [
      '## Result <img src=x onerror=alert(1)>',
      '| suite | passed |\n|---|---|\n| unit | 4012 |',
      '```tree\nsrc/\n  app.ts\n```',
      '```chart\n{"type":"bar","series":[{"name":"ms","points":[["a",1],["b",2]]}]}\n```',
      '```mermaid\ngraph TD; Build-->Deploy\n```'
    ].join('\n\n');
    await listed([wire('n1', { body })]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    render(NoticeColumn, {});
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="notice-open-beside"]')!.click();
    await settle();
    const bodyEl = () => column()!.querySelector<HTMLElement>('[data-testid="notice-column-body"]')!;
    await vi.waitFor(() => expect(bodyEl().classList.contains('rich-body')).toBe(true), { timeout: 20_000 });
    await vi.waitFor(() => {
      expect(bodyEl().querySelector('.md-rich[data-rich="chart"]')?.getAttribute('data-rich-state')).toBe('drawn');
      expect(bodyEl().querySelector('.md-rich[data-rich="mermaid"]')?.getAttribute('data-rich-state')).toBe('drawn');
    }, { timeout: 20_000 });
    const el = bodyEl();
    expect(el.querySelector('h2')?.textContent).toContain('<img src=x onerror=alert(1)>');
    expect(el.querySelector('img, script')).toBeNull();
    expect(el.querySelectorAll('td')).toHaveLength(2);
    expect(el.querySelector('.md-tree summary')?.textContent).toBe('src');
    expect(el.querySelectorAll('.md-rich-chart svg rect')).toHaveLength(2);
    const shadow = el.querySelector('.md-rich-diagram')!.shadowRoot!;
    expect(shadow.textContent).toContain('Deploy');
    expect(shadow.innerHTML).not.toContain('<script');
    expect(mermaidRender).toHaveBeenCalledWith(expect.any(String), 'graph TD; Build-->Deploy');
  }, 45_000);

  it('is one column: opening another notice switches it', async () => {
    await listed([wire('n1'), wire('n2', { key: 'other', updatedAt: '2026-12-01T09:01:00Z' })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    noticeColumn.open(notices.find('local', 'n2')!);
    await settle();
    expect(host!.querySelectorAll('[data-testid="notice-column"]')).toHaveLength(1);
    expect(column()!.dataset.noticeId).toBe('n2');
    expect(column()!.textContent).toContain('Report n2');
  });

  it('follows a re-post under the same key in place', async () => {
    await listed([wire('n1')]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();

    emit('notice:changed', { sessionManagerId: 'sm1', notice: wire('n1', { title: 'Report, revised', body: 'Second pass.', updatedAt: '2026-12-01T09:30:00Z' }) });
    await settle();

    const col = column()!;
    expect(col.dataset.status).toBe('live');
    expect(col.textContent).toContain('Report, revised');
    expect(col.querySelector('[data-testid="notice-column-body"]')?.textContent).toContain('Second pass.');
    expect(col.textContent).toContain('(updated)');
  });

  it('shows a withdrawn notice as withdrawn, keeping its last copy, instead of vanishing', async () => {
    await listed([wire('n1')]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();

    emit('notice:removed', { sessionManagerId: 'sm1', ids: ['n1'], reason: 'withdrawn' });
    await settle();

    const col = column()!;
    expect(col.dataset.status).toBe('withdrawn');
    expect(col.querySelector('[data-testid="notice-column-gone"]')?.textContent).toMatch(/Withdrawn/);
    expect(col.textContent).toContain('Report n1');
    // Nothing to act on any more; the column stays until the user closes it.
    expect(button(col, 'Dismiss')).toBeUndefined();
    host!.querySelector<HTMLButtonElement>('[data-testid="notice-column-close"]')!.click();
    await settle();
    expect(column()).toBeNull();
    expect(mockSend).toHaveBeenLastCalledWith('ui:pref:set', { key: 'noticeColumn.shown', value: 'closed' });
  });

  it('restored for a notice its host no longer has, it says so — never dropped silently', async () => {
    noticeColumn.load();
    noticeColumn.restore('dA', [{ kind: 'notice', payload: { hostKey: 'local', noticeId: 'n-gone', windowKey: PROJECT } }]);
    render(NoticeColumn, {});
    await vi.waitFor(() => expect(column()).not.toBeNull());
    expect(column()!.dataset.status).toBe('waiting');

    await listed([wire('n1')]);
    await settle();
    expect(column()!.dataset.status).toBe('missing');
    expect(column()!.querySelector('[data-testid="notice-column-gone"]')?.textContent).toMatch(/no longer posted/);
  });

  it.each(['before', 'after'])('restored for a notice its host no longer has, it goes to a question that came %s the list', async (when) => {
    const question = wire('q1', { kind: 'action', demand: 'decide', key: 'q1', actions: [{ id: 'ok', label: 'Approve', effect: 'event' }] });
    noticeColumn.load();
    noticeColumn.restore('dA', [{ kind: 'notice', payload: { hostKey: 'local', noticeId: 'n-gone', windowKey: PROJECT } }]);
    render(NoticeColumn, {});
    await vi.waitFor(() => expect(column()).not.toBeNull());
    await listed(when === 'before' ? [question] : [wire('n1')]);
    await settle();
    if (when === 'after') {
      expect(column()!.dataset.status).toBe('missing');
      await listed([wire('n1'), question]);
      await settle();
    }
    expect(noticeColumn.ref?.noticeId).toBe('q1');
    expect(column()!.dataset.status).toBe('live');
  });

  it('presses actions, marks read and dismisses through the host, as the rail does', async () => {
    await listed([wire('n1', { kind: 'action', actions: [{ id: 'ok', label: 'Approve', effect: 'event' }] })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    const col = column()!;

    button(col, 'Approve')!.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:action', { sessionManagerId: 'sm1', id: 'n1', actionId: 'ok', seen: '2026-12-01T09:00:00Z' });

    // Mark read moves on; with nothing else waiting the column has nothing to show and goes.
    button(col, 'Mark read')!.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['n1'], clear: true, versions: { n1: '2026-12-01T09:00:00Z' } });
    expect(column()).toBeNull();

    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    button(column()!, 'Dismiss')!.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:dismiss', { sessionManagerId: 'sm1', ids: ['n1'], versions: { n1: '2026-12-01T09:00:00Z' } });
    // The user's own dismissal closes the column.
    expect(column()).toBeNull();
    expect(noticeColumn.ref).toBeUndefined();
  });

  describe('a press on a notice of its own answers on screen', () => {
    const trust = { kind: 'action', title: 'Trust this config?', from: { processId: null, name: 'BeagleTerm', agent: null },
      actions: [{ id: 'trust', label: 'Trust', effect: 'event' }, { id: 'ignore', label: 'Ignore', effect: 'event' }] };
    const said = 'Trusted: app. This is saved, and its results now show in Checks.';
    const acceptedLine = () => column()?.querySelector('[data-testid="post-accepted"]')?.textContent ?? null;
    const pressed = (id: string, over: Record<string, unknown> = {}) => emit('notice:changed', { sessionManagerId: 'sm1', notice: wire(id, {
      ...trust, readAt: '2026-12-01T09:05:00Z', pressed: { actionId: 'trust', at: '2026-12-01T09:05:00Z', said },
      resolved: { reason: 'pressed', at: '2026-12-01T09:05:00Z' }, ...over }) });
    async function open(...more: unknown[]) {
      await listed([wire('n1', trust), ...more]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'n1')!);
      await settle();
    }

    it('at once, then with what was saved, then goes by itself', async () => {
      await open();
      vi.useFakeTimers();
      try {
        let reply: (v: unknown) => void = () => {};
        mockTryRequest.mockReturnValueOnce(new Promise((r) => (reply = r)));
        button(column()!, 'Trust')!.click();
        await settle();
        expect(button(column()!, 'Sending…')!.disabled).toBe(true);
        expect(button(column()!, 'Ignore')!.disabled).toBe(true);
        expect(acceptedLine()).toBeNull();

        pressed('n1');
        reply({ ok: true, value: { said } });
        await settle();
        expect(acceptedLine()).toContain(said);
        expect(button(column()!, 'Trust')).toBeUndefined();
        expect(button(column()!, 'Ignore')).toBeUndefined();

        vi.advanceTimersByTime(3900);
        await settle();
        expect(acceptedLine()).toContain(said);
        vi.advanceTimersByTime(200);
        await settle();
        expect(column()).toBeNull();
      } finally {
        vi.useRealTimers();
      }
    });

    it('needs nobody any more, at once: not in the column, not in the rail, and its question is gone', async () => {
      const body = 'It is **ignored until you trust it**.';
      await open();
      render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
      pressed('n1', { body, readAt: null, pressed: null, resolved: null });
      await settle();
      const row = () => host!.querySelector<HTMLElement>('[data-testid="project-notice"][data-notice="n1"]')!;
      const verb = () => row().querySelector('[data-testid="notice-open-beside"]')!.textContent;
      expect(column()!.querySelector('header')!.textContent).toContain('Needs you');
      expect(column()!.textContent).toContain('ignored until you trust it');
      expect(row().textContent).toContain('Needs you');
      expect(verb()).toContain('Act');

      pressed('n1', { body });
      await settle();
      expect(acceptedLine()).toContain(said);
      expect(column()!.textContent).not.toContain('Needs you');
      expect(column()!.textContent).not.toContain('ignored until you trust it');
      expect(row().textContent).not.toContain('Needs you');
      expect(row().classList.contains('action')).toBe(false);
      expect(verb()).toContain('Read');
    });

    it('then the next notice opens', async () => {
      await open(wire('n2', { key: 'k2', title: 'Report n2' }));
      vi.useFakeTimers();
      try {
        pressed('n1');
        await settle();
        expect(column()!.dataset.noticeId).toBe('n1');
        vi.advanceTimersByTime(4100);
        await settle();
        expect(column()!.dataset.noticeId).toBe('n2');
      } finally {
        vi.useRealTimers();
      }
    });

    it('a refused press keeps the notice, its buttons and the reason', async () => {
      await open();
      vi.useFakeTimers();
      try {
        mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'Nothing was saved: the files changed.' } });
        button(column()!, 'Trust')!.click();
        await settle();
        vi.advanceTimersByTime(10_000);
        await settle();
        expect(column()!.querySelector('[role="alert"]')?.textContent).toContain('Nothing was saved');
        expect(button(column()!, 'Trust')!.disabled).toBe(false);
        expect(acceptedLine()).toBeNull();
      } finally {
        vi.useRealTimers();
      }
    });

    it('the reason stays, and a second click trusts nothing, when it was asked anew before the refusal came', async () => {
      await open();
      vi.useFakeTimers();
      try {
        let reply: (v: unknown) => void = () => {};
        mockTryRequest.mockReturnValueOnce(new Promise((r) => (reply = r)));
        button(column()!, 'Trust')!.click();
        await settle();
        const at = '2026-12-01T09:05:00Z';
        emit('notice:changed', { sessionManagerId: 'sm1', notice: wire('n1', { ...trust, body: 'Other files.', updatedAt: at, postedAt: at }) });
        reply({ ok: false, error: { message: 'Nothing was saved: the files changed.' } });
        await settle();
        expect(column()!.querySelector('[role="alert"]')?.textContent).toContain('Nothing was saved');
        const presses = () => mockTryRequest.mock.calls.filter(([m]) => m === 'post:action' || m === 'notice:action').length;
        expect(presses()).toBe(1);
        button(column()!, 'Trust')!.click();
        await settle();
        expect(presses()).toBe(1);
        vi.advanceTimersByTime(1000);
        await settle();
        button(column()!, 'Trust')!.click();
        await settle();
        expect(presses()).toBe(2);
      } finally {
        vi.useRealTimers();
      }
    });

    it.each(['before', 'after'])('one refused after it was recorded says only the refusal, and stays (its change comes %s the refusal)', async (order) => {
      await open();
      vi.useFakeTimers();
      try {
        let reply: (v: unknown) => void = () => {};
        mockTryRequest.mockReturnValueOnce(new Promise((r) => (reply = r)));
        button(column()!, 'Trust')!.click();
        await settle();
        if (order === 'before') pressed('n1');
        reply({ ok: false, error: { message: 'The terminal that asked has ended' } });
        await settle();
        if (order === 'after') pressed('n1');
        await settle();
        vi.advanceTimersByTime(10_000);
        await settle();
        expect(acceptedLine()).toBeNull();
        expect(column()!.querySelector('[role="alert"]')?.textContent).toContain('has ended');
      } finally {
        vi.useRealTimers();
      }
    });

    it("an agent's notice says it and stays: its buttons can be pressed again", async () => {
      const from = { processId: 'p1', name: 'claude', agent: 'claude' };
      await listed([wire('n1', { ...trust, from })]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'n1')!);
      await settle();
      vi.useFakeTimers();
      try {
        pressed('n1', { from, pressed: { actionId: 'trust', at: '2026-12-01T09:05:00Z' } });
        await settle();
        vi.advanceTimersByTime(10_000);
        await settle();
        expect(acceptedLine()).toContain('Sent to claude: Trust.');
        expect(button(column()!, 'Ignore')!.disabled).toBe(false);
      } finally {
        vi.useRealTimers();
      }
    });

    it('one that was pressed earlier says so and stays', async () => {
      await listed([wire('n1', trust)]);
      pressed('n1');
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'n1')!);
      await settle();
      vi.useFakeTimers();
      try {
        vi.advanceTimersByTime(10_000);
        await settle();
        expect(acceptedLine()).toContain(said);
      } finally {
        vi.useRealTimers();
      }
    });
  });

  it('says why an action was refused', async () => {
    await listed([wire('n1', { actions: [{ id: 'ok', label: 'Approve', effect: 'event' }] })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    mockTryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'No such notice or action' } });
    button(column()!, 'Approve')!.click();
    await settle();
    expect(column()!.querySelector('[role="alert"]')?.textContent).toContain('No such notice or action');
  });
});

/**
 * The rail is ~220px wide: a notice body there wraps into an unreadable strip. A queue row is a TL;DR
 * (kind, headline, the poster's summary, who and when) and a link; the notice is read in the column.
 */
describe('one act puts the column away (model question-panel-close)', () => {
  const question = { options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], recommended: ['a'], multiple: false, freeText: false };
  const closeButton = () => host!.querySelector<HTMLButtonElement>('[data-testid="notice-column-close"]')!;

  async function answerShown(id: string) {
    mockTryRequest.mockResolvedValueOnce({
      ok: true,
      value: { post: wire(id, { kind: 'action', title: `Pick ${id}`, body: null, question, state: 'answered', answer: { choices: ['a'], text: null, via: 'event', at: 'x' } }) }
    });
    column()!.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!.click();
    await settle();
  }

  afterEach(() => vi.useRealTimers());

  // The rule (panel-close.ts): × closes the panel in one press, whatever is queued, and never moves to
  // another item. What waits stays in the queue, so nothing is lost and nothing is asked.
  it('× on a notice only to read closes the column in one press and dismisses nothing; its card keeps its own Dismiss', async () => {
    await listed([wire('n1')]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    expect(button(column()!, 'Dismiss')).toBeDefined();
    expect(closeButton().dataset.panelClose).toBeDefined();

    closeButton().click();
    await settle();
    expect(column()).toBeNull();
    expect(mockTryRequest).not.toHaveBeenCalledWith('post:dismiss', expect.anything());
    expect(notices.find('local', 'n1')).toBeDefined();
    expect(mockSend).toHaveBeenLastCalledWith('ui:pref:set', { key: 'noticeColumn.shown', value: 'closed' });
  });

  it('Esc on a notice only to read does the same', async () => {
    await listed([wire('n1')]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    column()!.focus();
    column()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await settle();
    expect(column()).toBeNull();
    expect(mockTryRequest).not.toHaveBeenCalledWith('post:dismiss', expect.anything());
  });

  it('Esc on a half-filled question keeps the terminal marked, and the answer as it was left', async () => {
    const question = { options: [{ id: 'pg', label: 'Postgres' }, { id: 'my', label: 'MySQL' }], recommended: [], multiple: false, freeText: true };
    await listed([wire('q1', { kind: 'action', title: 'Which store?', question, answerable: true })]);
    render(NoticeColumn, {});
    const mark = () => askingPostsOf(notices.all, [notices.find('local', 'q1')!.from.processId]).map((p) => p.waits);
    expect(mark()).toEqual(['new']);
    // Marked read, it still waits.
    noticeColumn.open(notices.find('local', 'q1')!);
    void notices.markRead([notices.find('local', 'q1')!]);
    await settle();
    expect(mark()).toEqual(['seen']);
    column()!.querySelector<HTMLElement>('[data-option="my"]')!.click();
    const box = () => column()!.querySelector<HTMLTextAreaElement>('[data-testid="post-reply"]')!;
    box().value = 'for the small one';
    box().dispatchEvent(new Event('input'));
    await settle();
    column()!.focus();
    column()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await settle();
    expect(column()).toBeNull();
    expect(mark()).toEqual(['seen']);

    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    expect(box().value).toBe('for the small one');
    expect(column()!.querySelector('[data-option="my"]')!.getAttribute('aria-pressed')).toBe('true');
    // Sent, it asks no more, and nothing is left of the draft.
    button(column()!, 'Answer')!.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:answer', expect.objectContaining({ id: 'q1', choices: ['my'], text: 'for the small one' }));
    expect(cardDrafts.get(draftKeyOf(notices.find('local', 'q1')!))).toBeUndefined();
  });

  it('with other messages waiting, × still closes the whole column, and they stay in the queue', async () => {
    await listed([wire('n1'), wire('n2', { key: 'other', title: 'Report n2' }), wire('n3', { key: 'third', title: 'Report n3' })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    closeButton().click();
    await settle();
    expect(column()).toBeNull();
    expect(noticeColumn.ref).toBeUndefined();
    expect(mockTryRequest).not.toHaveBeenCalledWith('post:dismiss', expect.anything());
    expect(['n1', 'n2', 'n3'].every((id) => notices.find('local', id))).toBe(true);
  });

  it('moving between messages is its own control, "1 of 3" with previous and next — never the ×', async () => {
    await listed([wire('n1'), wire('n2', { key: 'other', title: 'Report n2' }), wire('n3', { key: 'third', title: 'Report n3' })]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    render(NoticeColumn, {});
    await settle();
    host!.querySelector<HTMLButtonElement>('[data-testid="notice-open-beside"]')!.click();
    await settle();
    const first = column()!.dataset.noticeId;
    expect(column()!.querySelector('[data-testid="notice-column-count"]')?.textContent).toMatch(/^\s*1 of 3\s*$/);
    column()!.querySelector<HTMLButtonElement>('[data-testid="notice-column-next"]')!.click();
    await settle();
    expect(column()!.dataset.noticeId).not.toBe(first);
    expect(column()!.querySelector('[data-testid="notice-column-count"]')?.textContent).toMatch(/2 of 3/);
    column()!.querySelector<HTMLButtonElement>('[data-testid="notice-column-prev"]')!.click();
    await settle();
    expect(column()!.dataset.noticeId).toBe(first);
  });

  // Two Mark read buttons, the card's at the bottom and one in the header: both mark the message read and
  // move on. The header's is a labelled ✓ pill, never a glyph like the × it sits near.
  for (const where of ['header', 'card'] as const) {
    it(`Mark read in the ${where} marks the message read and moves on to the next; × still only closes`, async () => {
      await listed([wire('n1'), wire('n2', { key: 'other', title: 'Report n2' })]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'n1')!);
      await settle();
      mockTryRequest.mockClear();
      const markRead = where === 'header'
        ? column()!.querySelector<HTMLButtonElement>('header [data-testid="notice-column-mark-read"]')!
        : column()!.querySelector<HTMLButtonElement>('[data-testid="post-card"] [data-testid="post-mark-read"]')!;
      expect(markRead, `no Mark read in the ${where}`).not.toBeNull();
      markRead.click();
      await settle();
      expect(mockTryRequest).toHaveBeenCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['n1'], clear: true, versions: { n1: '2026-12-01T09:00:00Z' } });
      expect(column()!.dataset.noticeId).toBe('n2');
      expect(mockTryRequest).not.toHaveBeenCalledWith('post:dismiss', expect.anything());
    });
  }

  it('the header Mark read cannot be taken for the ×: its own label, a ✓ icon, its own text, apart from the ×', async () => {
    await listed([wire('n1'), wire('n2', { key: 'other', title: 'Report n2' })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    const mark = column()!.querySelector<HTMLButtonElement>('header [data-testid="notice-column-mark-read"]')!;
    expect(mark.getAttribute('aria-label')).toMatch(/^Mark read/);
    expect(mark.title).toMatch(/Mark read/);
    expect(mark.textContent).toContain('✓');
    expect(mark.textContent).toContain('Mark read');
    expect(mark.textContent).not.toMatch(/[×✕]/);
    expect(mark.hasAttribute('data-panel-close')).toBe(false);
    // Not the ×'s neighbour: another control stands between them.
    expect(mark.nextElementSibling).not.toBe(closeButton());
  });

  it("the card's Dismiss on a notice moves on to the next one (that is Dismiss's act, not the ×'s)", async () => {
    await listed([wire('n1'), wire('n2', { key: 'other', title: 'Report n2' })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    button(column()!, 'Dismiss')!.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:dismiss', { sessionManagerId: 'sm1', ids: ['n1'], versions: { n1: '2026-12-01T09:00:00Z' } });
    expect(column()!.dataset.noticeId).toBe('n2');
  });

  it('a notice with an action of its own keeps × as close only, and its Dismiss', async () => {
    await listed([wire('n1', { kind: 'action', actions: [{ id: 'ok', label: 'Approve', effect: 'event' }] })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    expect(button(column()!, 'Dismiss')).toBeDefined();
    closeButton().click();
    await settle();
    expect(column()).toBeNull();
    expect(mockTryRequest).not.toHaveBeenCalledWith('post:dismiss', expect.anything());
  });

  it('answering the last question says All caught up, then the column closes by itself', async () => {
    await listed([wire('q1', { kind: 'action', title: 'Pick q1', body: null, question, answerable: true })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    vi.useFakeTimers();
    await answerShown('q1');
    expect(column()!.querySelector('[data-testid="notice-column-caught-up"]')?.textContent).toContain('All caught up');
    vi.advanceTimersByTime(2600);
    await settle();
    expect(column()).toBeNull();
    expect(noticeColumn.ref).toBeUndefined();
  });

  it("an answer never leads to the asking terminal's own row, which goes a moment later", async () => {
    await listed([wire('q1', { kind: 'action', title: 'Pick q1', body: null, question, answerable: true, from: { processId: 'dp1', name: 'claude' } })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    const next = vi.spyOn(questionsStore(), 'nextAfter');
    await answerShown('q1');
    const only = next.mock.calls.at(-1)![1]!.only!;
    const row = (daemonProcessId: string) => ({ kind: 'thread', key: 't', since: 0, entry: { item: { daemonProcessId } } }) as never;
    expect(only(row('dp1'))).toBe(false);
    expect(only(row('dp2'))).toBe(true);
    next.mockRestore();
  });

  describe('a press on its way when the question changes by itself', () => {
    const ask = (id: string, over: Record<string, unknown> = {}) =>
      wire(id, { kind: 'action', key: id, title: `Pick ${id}`, body: null, question: { ...question, recommended: ['a'] }, answerable: true, ...over });
    const elsewhere = (id: string) => emit('post:changed', { sessionManagerId: 'sm1',
      post: ask(id, { state: 'answered', answerable: false, answer: { choices: ['a'], text: null, via: 'event', at: 'x' } }) });
    const press = (over: KeyboardEventInit = {}) => column()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true, ...over }));
    const sendButton = () => column()!.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!;
    const answersSent = () => mockTryRequest.mock.calls.filter(([m]) => m === 'post:answer' || m === 'notice:answer').map(([, p]) => (p as { id: string }).id);
    const said = () => column()!.querySelector('[data-testid="question-changed"]')!.textContent!.trim();

    beforeEach(async () => {
      await listed([ask('p1'), ask('p2', { createdAt: '2026-12-01T09:01:00Z' })]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'p1')!);
      await settle();
      vi.useFakeTimers();
    });

    it('never answers the question that came, and says that it changed', async () => {
      elsewhere('p1');
      await settle();
      expect(column()!.dataset.noticeId).toBe('p2');
      press();
      press({ key: '2' });
      sendButton().click();
      await settle();
      expect(answersSent()).toEqual([]);
      expect(column()!.querySelector('button[data-option="b"]')!.getAttribute('aria-pressed')).toBe('false');
      expect(said()).toContain('just changed');

      vi.advanceTimersByTime(701);
      press();
      await settle();
      expect(answersSent()).toEqual(['p2']);
    });

    it('the one the user then chooses is answered by the next press', async () => {
      elsewhere('p1');
      await settle();
      noticeColumn.open(notices.find('local', 'p2')!);
      noticeColumn.enter();
      await settle();
      press();
      await settle();
      expect(answersSent()).toEqual(['p2']);
    });

    it('says nothing of a change when nothing took its place', async () => {
      elsewhere('p2');
      elsewhere('p1');
      await settle();
      expect(column()!.dataset.noticeId).toBe('p1');
      expect(said()).toBe('');
    });

    it('holds also when the same question is asked anew', async () => {
      emit('post:changed', { sessionManagerId: 'sm1', post: ask('p1', { title: 'Pick another', postedAt: '2026-12-01T10:00:00Z', updatedAt: '2026-12-01T10:00:00Z' }) });
      await settle();
      sendButton().click();
      await settle();
      expect(answersSent()).toEqual([]);
    });

    it('lets Enter on the panel’s own buttons through, once: they answer nothing', async () => {
      emit('post:changed', { sessionManagerId: 'sm1', post: ask('p1', { title: 'Pick another', postedAt: '2026-12-01T10:00:00Z', updatedAt: '2026-12-01T10:00:00Z' }) });
      await settle();
      const enterOn = (el: HTMLElement, over: KeyboardEventInit = {}) => {
        el.focus();
        return el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true, ...over }));
      };
      const close = column()!.querySelector<HTMLElement>('[data-testid="notice-column-close"]')!;
      expect(enterOn(close)).toBe(true);
      expect(enterOn(close, { repeat: true })).toBe(false);
      expect(enterOn(column()!.querySelector<HTMLElement>('button[data-option="a"]')!)).toBe(false);
      expect(answersSent()).toEqual([]);
    });

    it('holds the question that takes over All caught up', async () => {
      elsewhere('p2');
      await answerShown('p1');
      vi.advanceTimersByTime(1000);
      emit('post:changed', { sessionManagerId: 'sm1', post: ask('p3', { createdAt: '2026-12-01T09:05:00Z' }) });
      await settle();
      expect(column()!.dataset.noticeId).toBe('p3');
      press();
      await settle();
      expect(answersSent()).toEqual(['p1']);
    });

    it('an answer given here opens the next one ready, but not to the same press', async () => {
      await answerShown('p1');
      expect(column()!.dataset.noticeId).toBe('p2');
      press({ repeat: true });
      sendButton().dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 2 }));
      await settle();
      expect(answersSent()).toEqual(['p1']);
      expect(said()).toBe('');
      press();
      await settle();
      expect(answersSent()).toEqual(['p1', 'p2']);
    });
  });

  describe('an answer for a computer that is away', () => {
    const asks = { kind: 'action', title: 'Pick q1', body: null, question };
    const item = (state: string, extra = {}) =>
      ({ id: 'd-9', kind: 'answer', to: 'q1', host: 'box', hostNames: ['local'], state, at: '2026-12-01T10:00:00Z', ...extra });
    const caughtUp = () => column()?.querySelector('[data-testid="notice-column-caught-up"]') ?? null;
    const givenLine = () => column()?.querySelector('[data-testid="given-note"]')?.textContent ?? '';
    let rev = 0;
    const deliveries = (...items: object[]) => given.apply({ daemonInstanceId: 'w9', rev: ++rev, items });
    const changed = (extra: object) => emit('notice:changed', { sessionManagerId: 'sm1', notice: wire('q1', { ...asks, ...extra }) });
    const arrived = { state: 'answered', answer: { choices: ['a'], text: null, via: 'event', at: 'x' } };
    async function wait(ms: number) {
      vi.advanceTimersByTime(ms);
      await settle();
    }
    async function opened(...items: object[]) {
      deliveries(...items);
      await listed([wire('q1', { ...asks, answerable: true })]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'q1')!);
      await settle();
      vi.useFakeTimers();
    }
    afterEach(() => deliveries());

    it('keeps the column while it waits; once it arrived the column says so and goes', async () => {
      await opened();
      deliveries(item('waiting'));
      await settle();
      await wait(60_000);
      expect(column()?.querySelector('[data-testid="given-take-back"]')).toBeTruthy();
      expect(caughtUp()).toBeNull();

      changed(arrived);
      deliveries(item('delivered'));
      await settle();
      expect(caughtUp()?.textContent).toContain('All caught up');
      await wait(2600);
      expect(column()).toBeNull();
    });

    it('something to read does not take its place while it waits, and opens once it arrived', async () => {
      await opened();
      emit('notice:changed', { sessionManagerId: 'sm1', notice: wire('u1', { kind: 'update', title: 'Tests passed', body: null }) });
      await settle();
      deliveries(item('waiting'));
      await settle();
      await wait(60_000);
      expect(column()!.dataset.noticeId).toBe('q1');
      expect(givenLine()).toContain('Waiting for');

      changed(arrived);
      deliveries(item('delivered'));
      await settle();
      expect(column()!.dataset.noticeId).toBe('q1');
      expect(caughtUp()?.textContent).toContain('Answered');
      await wait(2600);
      expect(column()!.dataset.noticeId).toBe('u1');
    });

    it('is not what is next to read once the last question is answered', async () => {
      deliveries();
      await listed([wire('q1', { ...asks, answerable: true }), wire('q2', { ...asks, title: 'Pick q2', answerable: true, createdAt: '2026-12-01T09:01:00Z' })]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'q1')!);
      await settle();
      vi.useFakeTimers();
      deliveries(item('waiting'));
      noticeColumn.open(notices.find('local', 'q2')!);
      await settle();
      await answerShown('q2');
      expect(column()!.dataset.noticeId).toBe('q2');
      expect(caughtUp()).toBeTruthy();
    });

    it('keeps the column for good when it came too late', async () => {
      await opened();
      deliveries(item('waiting'));
      await settle();
      emit('notice:removed', { sessionManagerId: 'sm1', ids: ['q1'], reason: 'withdrawn' });
      deliveries(item('refused', { note: 'The agent took the question back' }));
      await settle();
      await wait(60_000);
      expect(givenLine()).toContain('came too late');
      expect(caughtUp()).toBeNull();
    });

    it('a question opened again while its answer waits closes once it arrived', async () => {
      await opened(item('waiting'));
      await wait(60_000);
      expect(givenLine()).toContain('Waiting for');
      changed(arrived);
      deliveries(item('delivered'));
      await settle();
      expect(caughtUp()?.textContent).toContain('All caught up');
      await wait(2600);
      expect(column()).toBeNull();
    });

    it('when the answer of a question opened again arrives, a press does not answer the next question', async () => {
      await opened(item('waiting'));
      emit('notice:changed', { sessionManagerId: 'sm1', notice: wire('q2', { ...asks, title: 'Pick q2', answerable: true, question: { ...question, recommended: ['a'] } }) });
      noticeColumn.open(notices.find('local', 'q1')!);
      await settle();
      changed(arrived);
      deliveries(item('delivered'));
      await settle();
      expect(column()!.dataset.noticeId).toBe('q2');
      column()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
      await settle();
      expect(mockTryRequest.mock.calls.filter(([m]) => m === 'post:answer' || m === 'notice:answer')).toEqual([]);
      expect(column()!.querySelector('[data-testid="question-changed"]')!.textContent).toContain('just changed');
    });

    it('a question dismissed after an answer to it came too late does not hold the column', async () => {
      await opened(item('refused', { note: 'The question changed' }));
      expect(givenLine()).toContain('came too late');
      changed({ state: 'dismissed', dismissedAt: '2026-12-01T10:05:00Z' });
      await settle();
      expect(caughtUp()?.textContent).toContain('All caught up');
      await wait(2600);
      expect(column()).toBeNull();
    });
  });

  it('a notice opened while All caught up is said keeps the column', async () => {
    await listed([wire('q1', { kind: 'action', title: 'Pick q1', body: null, question, answerable: true })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    vi.useFakeTimers();
    await answerShown('q1');
    emit('notice:changed', { sessionManagerId: 'sm1', notice: wire('n9', { key: 'late', title: 'Late news' }) });
    await settle();
    noticeColumn.open(notices.find('local', 'n9')!);
    await settle();
    vi.advanceTimersByTime(5000);
    await settle();
    expect(column()!.dataset.noticeId).toBe('n9');
  });

  it.each([['of its project', {}], ['of another project', { projectKey: 'repo:other', projectName: 'other' }]])('answering the last question while a notice %s waits opens the notice', async (_, where) => {
    await listed([wire('q1', { kind: 'action', title: 'Pick q1', body: null, question, answerable: true }), wire('n2', { key: 'other', title: 'Report n2', ...where })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    await answerShown('q1');
    expect(column()!.dataset.noticeId).toBe('n2');
    expect(column()!.querySelector('[data-testid="notice-column-caught-up"]')).toBeNull();
  });
});

describe('a page and its question', () => {
  const HASH = 'c'.repeat(64);
  const html = '<!doctype html><title>Backlog</title><h1>Two layouts</h1>';
  const asks = {
    kind: 'action', title: 'Which layout?', body: null, hasHtml: true, page: { hash: HASH, bytes: html.length }, answerable: true,
    question: { options: [{ id: 'board', label: 'Board' }, { id: 'list', label: 'List' }], recommended: ['board'], multiple: false, freeText: true }
  };
  const host = (over: Record<string, unknown> = {}) => mockTryRequest.mockImplementation(async (method: string) =>
    method === 'page:read' ? { ok: true, value: { hash: HASH, offset: 0, bytes: html.length, data: btoa(html), ...over } } : { ok: true, value: {} });

  it('shows the page in the panel beside the question, with nothing to press first and no address', async () => {
    await listed([wire('q1', asks)]);
    host();
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    await vi.waitFor(() => expect(shownIn(column()!.querySelector('[data-testid="post-page"] iframe'))).toContain('Two layouts'));
    expect(column()!.textContent).toContain('Board');
    expect(column()!.querySelector('textarea')).not.toBeNull();
    expect(column()!.textContent).not.toContain('127.0.0.1');
    expect(mockTryRequest.mock.calls.filter((c) => c[0] === 'page:read')).toEqual([['page:read', { sessionManagerId: 'sm1', hash: HASH, offset: 0 }]]);
  });

  it('closing it answers nothing, and it is read from here when it opens again', async () => {
    await listed([wire('q1', asks)]);
    host();
    render(NoticeColumn, {});
    for (let i = 0; i < 2; i++) {
      noticeColumn.open(notices.find('local', 'q1')!);
      await settle();
      await vi.waitFor(() => expect(column()!.querySelector('[data-testid="post-page"] iframe')).not.toBeNull());
      noticeColumn.close();
      await settle();
      expect(column()).toBeNull();
    }
    expect(notices.find('local', 'q1')!.answerable).toBe(true);
    expect(mockTryRequest.mock.calls.map((c) => c[0]).filter((m) => /answer|dismiss/.test(m))).toEqual([]);
  });

  it('going to the next post shows its own page, though the first one was still on its way', async () => {
    const other = '<!doctype html><title>Keys</title><h1>Three keys</h1>';
    const OTHER = 'e'.repeat(64);
    await listed([wire('q1', asks), wire('q2', { ...asks, title: 'Which keys?', page: { hash: OTHER, bytes: other.length } })]);
    let first: (v: unknown) => void = () => {};
    mockTryRequest.mockImplementation((method: string, payload: { hash?: string }) => {
      if (method !== 'page:read') return Promise.resolve({ ok: true, value: {} });
      const answer = (hash: string, page: string) => ({ ok: true, value: { hash, offset: 0, bytes: page.length, data: btoa(page) } });
      return payload.hash === OTHER ? Promise.resolve(answer(OTHER, other)) : new Promise((r) => { first = () => r(answer(HASH, html)); });
    });
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    noticeColumn.open(notices.find('local', 'q2')!);
    await settle();
    const shown = () => shownIn(column()!.querySelector('[data-testid="post-page"] iframe'));
    await vi.waitFor(() => expect(shown()).toContain('Three keys'));
    first(null);
    await settle();
    expect(shown()).toContain('Three keys');
    expect(shown()).not.toContain('Two layouts');
  });

  it('says why a page cannot be read, with the question still to answer', async () => {
    await listed([wire('q1', { ...asks, page: { hash: 'd'.repeat(64), bytes: html.length } })]);
    mockTryRequest.mockImplementation(async (method: string) =>
      method === 'page:read' ? { ok: false, error: { message: 'That page is no longer on this host' } } : { ok: true, value: {} });
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();
    await vi.waitFor(() => expect(column()!.querySelector('[data-testid="post-page"]')!.textContent).toContain('no longer on this host'));
    expect(button(column()!, 'Try again')).toBeTruthy();
    expect(column()!.textContent).toContain('Board');
  });
});

describe("the rail's queue: a TL;DR and a link, never the body", () => {
  const rail = () => host!.querySelector<HTMLElement>('[data-testid="project-notices"]')!;

  it('never renders a body, a page or an action button in the rail', async () => {
    await listed([
      wire('n1', { body: '# Heading\n\nThe long report body, **in markdown**.' }),
      wire('n2', { key: 'k2', kind: 'action', body: 'Do the thing.', actions: [{ id: 'ok', label: 'Approve', effect: 'event' }] }),
      wire('n3', { key: 'k3', body: null, hasHtml: true, htmlPath: '/work/p.html' })
    ]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    await settle();
    const r = rail();
    expect(r.querySelectorAll('[data-testid="project-notice"]')).toHaveLength(3);
    expect(r.textContent).not.toContain('The long report body');
    expect(r.textContent).not.toContain('Do the thing.');
    expect(r.querySelector('.md, .rich-body, .md-rich, .md-tree, svg.md-tree-icon, pre, iframe, [aria-expanded]')).toBeNull();
    expect(button(r, 'Approve')).toBeUndefined();
    expect(button(r, 'Open page')).toBeUndefined();
    // Clicking a row opens the column; it never unfolds the body in place.
    r.querySelector<HTMLButtonElement>('[data-notice="n1"] [data-testid="notice-row"]')!.click();
    await settle();
    expect(rail().textContent).not.toContain('The long report body');
  });

  it('shows the title, and the summary under it when the poster gave one', async () => {
    await listed([
      wire('n1', { title: 'Gate green', summary: '4012 passed; two known flakes.' }),
      wire('n2', { key: 'k2', title: 'Plain title' }),
      wire('n3', { key: 'k3', title: null, summary: 'Summary stands in for a missing title.' })
    ]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    await settle();
    const row = (id: string) => rail().querySelector<HTMLElement>(`[data-notice="${id}"]`)!;
    expect(row('n1').querySelector('.t')?.textContent).toBe('Gate green');
    expect(row('n1').querySelector('[data-testid="notice-tldr"]')?.textContent).toBe('4012 passed; two known flakes.');
    expect(row('n2').querySelector('.t')?.textContent).toBe('Plain title');
    expect(row('n2').querySelector('[data-testid="notice-tldr"]')).toBeNull();
    expect(row('n3').querySelector('.t')?.textContent).toBe('Summary stands in for a missing title.');
    expect(row('n3').querySelector('[data-testid="notice-tldr"]')).toBeNull();
    expect(row('n1').textContent).toContain('claude · app');
  });

  it('clicking the row opens the notice in the column and reads it', async () => {
    await listed([wire('n1')]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    render(NoticeColumn, {});
    await settle();

    rail().querySelector<HTMLButtonElement>('[data-testid="notice-row"]')!.click();
    await settle();

    expect(noticeColumn.ref).toMatchObject({ hostKey: 'local', noticeId: 'n1' });
    expect(mockTryRequest).toHaveBeenCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['n1'] });
    expect(column()!.querySelector('[data-testid="notice-column-body"]')?.textContent).toContain('The long report body.');
    // The row of the notice the column shows is marked.
    expect(rail().querySelector('[data-notice="n1"]')!.classList.contains('shown')).toBe(true);
  });

  it('an action notice says the user must act, and acting is opening it', async () => {
    await listed([wire('n1', { kind: 'action', title: 'Approve the deploy?', actions: [{ id: 'ok', label: 'Approve', effect: 'event' }] })]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    render(NoticeColumn, {});
    await settle();
    const row = rail().querySelector<HTMLElement>('[data-notice="n1"]')!;
    expect(row.classList.contains('action')).toBe(true);
    expect(row.textContent).toContain('Needs you');
    const open = row.querySelector<HTMLButtonElement>('[data-testid="notice-open-beside"]')!;
    expect(open.textContent).toContain('Act');
    open.click();
    await settle();
    expect(button(column()!, 'Approve')).toBeDefined();
  });

  it('dismisses from the row without opening it', async () => {
    await listed([wire('n1')]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app' });
    await settle();
    rail().querySelector<HTMLButtonElement>('[data-testid="notice-dismiss"]')!.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:dismiss', { sessionManagerId: 'sm1', ids: ['n1'], versions: { n1: '2026-12-01T09:00:00Z' } });
    expect(noticeColumn.ref).toBeUndefined();
  });

  it('a notice brought in from the Inbox opens in the column', async () => {
    await listed([wire('n1'), wire('n2', { key: 'k2' })]);
    render(ProjectNotices, { windowKey: PROJECT, name: 'app', focusId: 'n2' });
    await settle();
    expect(noticeColumn.ref).toMatchObject({ noticeId: 'n2' });
    expect(mockTryRequest).toHaveBeenCalledWith('post:read', { sessionManagerId: 'sm1', ids: ['n2'] });
  });

  it('answers a question in place: the recommended option is picked, Answer sends it, and the answered post says so', async () => {
    const question = { options: [{ id: 'pg', label: 'Postgres', detail: 'what prod runs' }, { id: 'sqlite', label: 'SQLite' }], recommended: ['pg'], multiple: false, freeText: true };
    await listed([wire('q1', { kind: 'action', title: 'Which database?', body: null, question, answerable: true })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q1')!);
    await settle();

    const col = column()!;
    // Drawn by the interview's option cards (ChoiceKind), the recommendation picked.
    const options = [...col.querySelectorAll<HTMLButtonElement>('[data-testid="post-question"] button[data-option]')];
    expect(options.map((o) => o.getAttribute('aria-pressed'))).toEqual(['true', 'false']);
    expect(options[0].textContent).toContain('recommended');
    options[1].click();
    await settle();
    col.querySelector<HTMLTextAreaElement>('[data-testid="post-reply"]')!.value = 'small data set';
    col.querySelector<HTMLTextAreaElement>('[data-testid="post-reply"]')!.dispatchEvent(new Event('input'));
    mockTryRequest.mockResolvedValueOnce({
      ok: true,
      value: { post: wire('q1', { kind: 'action', title: 'Which database?', body: null, question, state: 'answered', answer: { choices: ['sqlite'], text: 'small data set', via: 'event', at: 'x' } }) }
    });
    col.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!.click();
    await settle();

    expect(mockTryRequest).toHaveBeenCalledWith('post:answer', { sessionManagerId: 'sm1', id: 'q1', choices: ['sqlite'], text: 'small data set', seen: expect.any(String), answerId: expect.stringMatching(/^d-[0-9a-f]{32}$/) });
    expect(col.querySelector('[data-testid="post-answered"]')?.textContent).toContain('SQLite');
    expect(col.querySelector('[data-testid="post-send"]')).toBeNull();
    // The answered post still shows the cards, locked, with what was chosen.
    const after = [...col.querySelectorAll<HTMLButtonElement>('[data-testid="post-question"] button[data-option]')];
    expect(after.map((o) => [o.getAttribute('aria-pressed'), o.disabled])).toEqual([['false', true], ['true', true]]);
  });

  it('an answer that waits for its computer shows so in place of the controls, can be taken back, and says why when it came too late', async () => {
    const question = { options: [{ id: 'pg', label: 'Postgres' }], recommended: [], multiple: false, freeText: true };
    await listed([wire('w1', { kind: 'action', title: 'Which database?', body: null, question, answerable: true })]);
    const post = notices.find('local', 'w1')!;
    const item = (state: string, extra = {}) => ({ id: 'd-1', kind: 'answer', to: 'w1', host: 'box', hostNames: [post.hostKey], state, at: '2026-12-01T10:00:00Z', ...extra });
    given.apply({ daemonInstanceId: 'w', rev: 1, items: [item('waiting')] });
    render(NoticeColumn, {});
    noticeColumn.open(post);
    await settle();

    const col = column()!;
    const note = () => col.querySelector<HTMLElement>('[data-testid="given-note"]');
    const takeBack = () => col.querySelector<HTMLButtonElement>('[data-testid="given-take-back"]');
    expect(note()?.textContent).toMatch(/Answered\. Waiting for .* to connect/);
    expect(col.querySelector('[data-testid="post-send"]')).toBeNull();

    // A courier has it: nothing to take back any more.
    given.apply({ daemonInstanceId: 'w', rev: 2, items: [item('in-hand')] });
    await settle();
    expect(takeBack()).toBeNull();

    given.apply({ daemonInstanceId: 'w', rev: 3, items: [item('refused', { reason: 'superseded', note: 'The question changed after you read it' })] });
    await settle();
    expect(note()?.textContent).toContain('came too late: the question changed after you read it');
    expect(col.querySelector('[data-testid="post-send"]')).not.toBeNull();

    given.apply({ daemonInstanceId: 'w', rev: 4, items: [item('waiting')] });
    await settle();
    // Another window answered, and its Take back came where this page's Send was: a press on its way is not one on it.
    takeBack()!.click();
    await settle();
    expect(mockTryRequest).not.toHaveBeenCalledWith('delivery:takeBack', { id: 'd-1' });
    const later = vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 701);
    mockTryRequest.mockResolvedValueOnce({ ok: true, value: {} });
    takeBack()!.click();
    later.mockRestore();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('delivery:takeBack', { id: 'd-1' });
    expect(note()).toBeNull();
    expect(col.querySelector('[data-testid="post-send"]')).not.toBeNull();
  });

  it('an answered card says that the answer given while its computer was away arrived, and not that an earlier one came too late', async () => {
    const question = { options: [{ id: 'pg', label: 'Postgres' }], recommended: [], multiple: false, freeText: true };
    await listed([wire('w2', { kind: 'action', title: 'Which database?', body: null, question, answerable: false, state: 'answered', answer: { choices: ['pg'], via: 'event', at: 'x' } })]);
    const post = notices.find('local', 'w2')!;
    const item = (state: string, extra = {}) => ({ id: 'd-2', kind: 'answer', to: 'w2', host: 'box', hostNames: [post.hostKey], state, at: '2026-12-01T10:00:00Z', ...extra });
    given.apply({ daemonInstanceId: 'w2', rev: 1, items: [item('delivered')] });
    render(NoticeColumn, {});
    noticeColumn.open(post);
    await settle();
    const text = (id: string) => column()!.querySelector(`[data-testid="${id}"]`)?.textContent;
    expect(text('post-answered')).toContain('Postgres');
    expect(text('given-note')).toMatch(/^Delivered to /);
    given.apply({ daemonInstanceId: 'w2', rev: 2, items: [item('refused', { note: 'The question changed after you read it' })] });
    await settle();
    expect(text('given-note')).toBeUndefined();
  });

  it('a notice that asks with no options shows a reply box, counts as a question, and sends the reply', async () => {
    // n-ee7229dc304f43af: decisions written into a body with nothing to choose. The daemon says it takes a reply.
    await listed([
      wire('d1', { kind: 'action', key: 'd1', title: 'Merge and deploy the fix?', body: 'Branch fix/placement, gate green.', replyable: true, answerable: true }),
      wire('r1', { key: 'r1', title: 'Gate green' })
    ]);
    expect(notices.questions.map((p) => p.id)).toEqual(['d1']);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'd1')!);
    await settle();

    const col = column()!;
    const box = col.querySelector<HTMLTextAreaElement>('[data-testid="post-reply"]')!;
    expect(box).not.toBeNull();
    expect(box.placeholder).toContain('claude · app');
    const send = col.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!;
    expect(send.textContent?.trim()).toBe('Send reply');
    expect(send.disabled).toBe(true);
    box.value = 'yes, after the gate';
    box.dispatchEvent(new Event('input'));
    await settle();
    expect(send.disabled).toBe(false);
    send.click();
    await settle();
    expect(mockTryRequest).toHaveBeenCalledWith('post:answer', { sessionManagerId: 'sm1', id: 'd1', text: 'yes, after the gate', seen: expect.any(String), answerId: expect.stringMatching(/^d-[0-9a-f]{32}$/) });

    // A report the daemon does not call replyable has no box.
    noticeColumn.open(notices.find('local', 'r1')!);
    await settle();
    expect(column()!.querySelector('[data-testid="post-reply"]')).toBeNull();
    expect(column()!.querySelector('[data-testid="post-send"]')).toBeNull();
  });

  describe('a notice whose terminal ends while a reply is being written', () => {
    const alert = { kind: 'action', title: 'Runner buildhost1 is over its booking', replyable: true, answerable: true, actions: [{ id: 'show', label: 'Show details', effect: 'open-file:/tmp/a.md' }] };
    const gone = { ...alert, replyable: false, answerable: false };
    const settledGone = { ...gone, readAt: '2026-12-01T09:05:00Z', resolved: { reason: 'poster-gone', at: '2026-12-01T09:05:00Z' } };
    const words = 'leave it running until six';

    async function typed(): Promise<HTMLElement> {
      await listed([wire('g1', alert)]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'g1')!);
      await settle();
      const box = column()!.querySelector<HTMLTextAreaElement>('[data-testid="post-reply"]')!;
      box.value = words;
      box.dispatchEvent(new Event('input'));
      await settle();
      return column()!;
    }
    const replyBox = () => column()!.querySelector<HTMLTextAreaElement>('[data-testid="post-reply"]')!;

    it('keeps the words when the notice is only read, and drops them when another is posted in its place', async () => {
      await typed();
      const changed = async (over: Record<string, unknown>) => {
        await listed([wire('g1', { ...alert, updatedAt: '2026-12-01T09:06:00Z', ...over })]);
        await settle();
      };
      await changed({ readAt: '2026-12-01T09:06:00Z', postedAt: '2026-12-01T09:00:00Z' });
      expect(replyBox().value).toBe(words);
      await changed({ title: 'Runner buildhost2 is over its booking', postedAt: '2026-12-01T09:06:00Z' });
      expect(replyBox().value).toBe('');
    });

    const button = (label: string) => [...column()!.querySelectorAll('button')].find((b) => b.textContent?.trim() === label);

    it('says the refused reply was not sent, keeps its words, leaves Needs you, and is dismissed in one press', async () => {
      const col = await typed();
      mockTryRequest.mockImplementation(async (method: string) => method === 'post:answer'
        ? { ok: false, error: new RpcError('backend', 'post:answer', 'c', 'The terminal that asked has ended, so nobody can hear the answer', { code: 'poster-gone' }) }
        : method === 'post:get' ? { ok: true, value: { post: wire('g1', settledGone) } } : { ok: true, value: {} });
      col.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!.click();
      await settle();

      expect(column()!.querySelector('[data-testid="post-unsent"]')?.textContent).toContain('its terminal ended');
      expect(column()!.querySelector('[data-testid="post-unsent-text"]')?.textContent).toBe(words);
      expect(column()!.querySelector('[data-testid="post-reply"]')).toBeNull();
      expect(column()!.querySelector('[data-testid="post-send"]')).toBeNull();
      expect(needsUser(notices.find('local', 'g1')!)).toBe(false);
      expect(button('Show details')).toBeDefined();
      button('Dismiss')!.click();
      await settle();
      expect(mockTryRequest).toHaveBeenCalledWith('post:dismiss', expect.objectContaining({ ids: ['g1'] }));
    });

    it('keeps the words when it is told before anything is sent', async () => {
      await typed();
      emit('post:changed', { sessionId: 'sm1', post: wire('g1', gone) });
      await settle();
      expect(column()!.querySelector('[data-testid="post-reply"]')).toBeNull();
      expect(column()!.querySelector('[data-testid="post-unsent-text"]')?.textContent).toBe(words);
    });
  });

  it('draws an option\'s preview inside its card, as an interview does', async () => {
    const question = {
      options: [
        { id: 'a', label: 'Top bar', previewMarkdown: '`[? 3 questions]`' },
        { id: 'b', label: 'Inbox only' }
      ],
      recommended: ['a'], multiple: false, freeText: false
    };
    await listed([wire('q2', { kind: 'action', title: 'Where do questions go?', body: null, question, answerable: true })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q2')!);
    await settle();

    const cards = [...column()!.querySelectorAll<HTMLElement>('[data-testid="post-question"] .opt')];
    expect(cards).toHaveLength(2);
    expect(cards[0].querySelector('button[data-option="a"] ~ *')).not.toBeNull();
    expect(cards[1].children).toHaveLength(1);
  });

  it('opens the backlog item whose plan asks on an older host, and says why when it cannot', async () => {
    const item = { ...waiting('question', 'Which store?', { itemId: 'b1' }), hostKey: 'local', hostLabel: 'this PC' };
    const key = 'listed:local:b1';
    const items = vi.spyOn(questionsStore(), 'items', 'get').mockReturnValue(
      [{ kind: 'listed', key, since: item.since, title: item.title, asker: null, where: null, group: null, item }] as never);
    try {
      render(NoticeColumn, {});
      noticeColumn.openOther(key);
      await settle();
      const go = column()!.querySelector<HTMLButtonElement>('[data-testid="notice-column-go"]')!;
      expect(go.textContent?.trim()).toBe('See the question');
      go.click();
      await settle();
      expect(planItems).toEqual([item]);
      planRefusal.why = 'It is not in the backlog any more.';
      go.click();
      await settle();
      expect(column()!.textContent).toContain('It is not in the backlog any more.');
    } finally {
      items.mockRestore();
      planItems.length = 0;
      planRefusal.why = null;
    }
  });

  it('presses no button of an interview for Enter on a message that asks nothing any more', async () => {
    try {
      emit('surface:changed', { sessionManagerId: 'sm1', surface: {
        id: 'iv', ownerProcessId: 'p-agent', kind: 'frame', placement: 'panel', actions: [], state: 'fresh', seq: 1,
        data: { app: 'beagle-interview/1', html: '<p>page</p>', title: 'Plan', round: 1, status: 'asking',
          questions: [{ id: 'look', title: 'Which look?', kind: 'choice', options: [{ id: 'a', label: 'A', recommended: true }, { id: 'b', label: 'B' }] }] }
      } });
      await listed([wire('i1', { title: 'Plan', body: null, answerable: false, surface: { id: 'iv', kind: 'frame', actions: [] } })]);
      render(NoticeColumn, {});
      noticeColumn.open(notices.find('local', 'i1')!);
      const enabled = () => [...column()!.querySelectorAll<HTMLButtonElement>('[data-testid="panel-acts"] [data-interview-act]')].filter((b) => !b.disabled);
      await vi.waitFor(async () => { await settle(); expect(enabled().length).toBeGreaterThan(0); }, { timeout: 5000 });
      const pressed = vi.fn();
      for (const b of enabled()) b.addEventListener('click', pressed);
      column()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
      await settle();
      expect(pressed).not.toHaveBeenCalled();
    } finally {
      surfaces.reset();
    }
  });
});

describe('Dismiss all in the panel', () => {
  const question = { kind: 'action', title: 'Which region?', question: { options: [{ id: 'eu', label: 'Europe' }], recommended: ['eu'], multiple: false, freeText: false }, answerable: true, waits: 'new' };
  const all = () => column()?.querySelector<HTMLButtonElement>('[data-testid="notice-column-dismiss-all"]') ?? null;

  it('takes the listed notices that only inform and opens the question that stays', async () => {
    await listed([wire('n1'), wire('n2'), wire('n3'), wire('q', question)]);
    render(NoticeColumn, {});
    render(NotificationToast, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    expect(all()?.textContent?.trim()).toBe('Dismiss all 3');
    expect(all()?.title).toMatch(/questions.*stay/i);
    all()!.click();
    await settle();
    expect(noticeColumn.ref?.noticeId).toBe('q');
    expect(all()).toBeNull();
    const said = () => host!.querySelector<HTMLElement>('[data-testid="dismissed-all"]');
    expect(said()?.textContent).toContain('3 notices dismissed.');
    button(said()!, 'Undo')!.click();
    await settle();
    expect(said()).toBeNull();
    expect(all()?.textContent?.trim()).toBe('Dismiss all 3');
    expect(mockTryRequest.mock.calls.filter(([t]) => /dismiss/.test(String(t)))).toEqual([]);
  });

  it('stays on a question that is shown, and goes when nothing is left', async () => {
    await listed([wire('n1'), wire('n2'), wire('q', question)]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'q')!);
    await settle();
    all()!.click();
    await settle();
    expect(noticeColumn.ref?.noticeId).toBe('q');

    notices.dismissedAll!.undo!();
    await listed([wire('n1'), wire('n2')]);
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    all()!.click();
    await settle();
    expect(column()).toBeNull();
  });

  it('goes on as well when it was pressed in the Inbox, and Ctrl+Z brings everything back', async () => {
    await listed([wire('n1'), wire('n2'), wire('q', question)]);
    render(NoticeColumn, {});
    render(NotificationToast, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    notices.dismissAll(notices.all);
    await settle();
    expect(noticeColumn.ref?.noticeId).toBe('q');
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'z', ctrlKey: true, cancelable: true }));
    await settle();
    expect(notices.all).toHaveLength(3);
    expect(notices.dismissedAll).toBeNull();
  });

  it("the project's list has the same button, and its question stays", async () => {
    await listed([wire('n1'), wire('n2'), wire('q', question)]);
    render(ProjectNotices, { windowKey: notices.find('local', 'n1')!.windowKey, name: 'app' });
    await settle();
    const press = host!.querySelector<HTMLButtonElement>('[data-testid="notices-dismiss-all"]')!;
    expect(press.textContent?.trim()).toBe('Dismiss all 2');
    press.click();
    await settle();
    expect([...host!.querySelectorAll<HTMLElement>('[data-testid="project-notice"]')].map((n) => n.dataset.notice)).toEqual(['q']);
  });
});

/** A press whose refusal comes back once the column shows another message is said about its own, never on that one. */
describe('a refusal that comes back after the column moved on', () => {
  it.each(['the card\'s Dismiss', 'the D key'])('is not shown on the message on screen by then (%s)', async (by) => {
    mockToast.mockReset();
    await listed([wire('n1'), wire('n2', { key: 'other', updatedAt: '2026-12-01T09:01:00Z' })]);
    render(NoticeColumn, {});
    noticeColumn.open(notices.find('local', 'n1')!);
    await settle();
    let refuse!: (outcome: unknown) => void;
    const held = new Promise((r) => (refuse = r));
    mockTryRequest.mockImplementation((type: string) => type === 'post:dismiss' || type === 'notice:dismiss' ? held : Promise.resolve({ ok: true, value: {} }));
    if (by === 'the D key') column()!.dispatchEvent(new KeyboardEvent('keydown', { key: 'd', bubbles: true, cancelable: true }));
    else button(column()!.querySelector('[data-testid="post-card"]')!, 'Dismiss')!.click();
    await settle();
    noticeColumn.open(notices.find('local', 'n2')!);
    await settle();

    refuse({ ok: false, error: { message: 'Not now.', payload: {} } });
    await settle();
    await vi.waitFor(() => expect(mockToast).toHaveBeenCalledWith('About: Report n1', 'Not now.', 'warning'));
    expect(noticeColumn.ref?.noticeId).toBe('n2');
    expect(column()!.querySelectorAll('[role="alert"]')).toHaveLength(0);
  });
});
