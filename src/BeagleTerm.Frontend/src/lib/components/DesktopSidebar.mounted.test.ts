// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The rail (DesktopSidebar) mounted fresh against the state a user is left in after reading a
 * project notice: the project identified, its queue open in the Projects lens with one notice read,
 * and something still needing them, so the pulse holds the activity clock. It went dark with
 * effect_update_depth_exceeded: the pulse's acquire wrote the clock its own Inbox count is derived
 * from, so it re-ran, released (the clock stopped), acquired (written again), for as long as each
 * re-run took a millisecond. `Date.now` advances on every call here to stand in for that cost.
 */

// Force Svelte's client build and its client reactivity (the server build's SvelteMap/SvelteSet
// notify nobody, so the graph and the tree would never update).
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

const { handlers, mockSend, connection } = vi.hoisted(() => ({
  connection: new Set<(change: { status: string; reconnected: boolean }) => void>(),
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: (f: (change: { status: string; reconnected: boolean }) => void) => { connection.add(f); return () => connection.delete(f); },
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));


import { mount, unmount, tick, flushSync } from 'svelte';
import DesktopSidebar from './DesktopSidebar.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { projectsStore } from '$lib/stores/projects.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { projectRegistry } from '$lib/stores/project-registry.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { RAIL_PREF_COLLAPSED as PREF_KEY_COLLAPSED, RAIL_PREF_WIDTH as PREF_KEY_WIDTH } from '$lib/utils/rail-width';

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

async function settle() {
  for (let i = 0; i < 4; i++) {
    flushSync();
    await tick();
    await Promise.resolve();
  }
}

const project = {
  key: 'origin:github.com/acme/docs', kind: 'git', name: 'docs', originUrl: 'github.com/acme/docs',
  checkouts: [{ root: '/w/docs', lastActive: '2026-12-01T09:01:00Z' }], firstSeen: '', lastActive: '2026-12-01T09:01:00Z', pinned: true };
const notice = (id: string, kind: string, title: string, readAt: string | null) => ({
  id, projectKey: project.key, projectName: 'docs', kind, severity: 'info', title, body: 'The lockfile.', actions: [],
  from: { processId: 'p9', name: 'claude', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z', updatedAt: readAt ?? '2026-12-01T09:00:00Z', readAt });

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  desktopStore.cleanup();
  desktopStore.initialize();
  railStore.reset();
  projectsStore().reset();
  projectRegistry.reset();
  notices.reset();
  mockSend.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  notices.reset();
  vi.restoreAllMocks();
});

describe('the rail over a project notice the user has read', () => {
  it('mounts fresh into the Projects lens and keeps drawing, the pulse holding the clock', async () => {
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w/docs', env: {}, shellPath: 'bash', state: 'connected'
    } as never);
    emit('desktop:restored', {
      desktops: [{ id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes: [], attachments: [] }]
    });
    // The state after the read: the project identified, the notice read, another still needing you.
    emit('project:changed', { sessionManagerId: 'sm1', project });
    emit('notice:changed', { sessionManagerId: 'sm1', notice: notice('n1', 'answer', 'Why the build failed', '2026-12-01T09:01:00Z') });
    emit('notice:changed', { sessionManagerId: 'sm1', notice: notice('n2', 'action', 'Approve the release', null) });
    notices.openPanel(project.key, 'n1');
    flushSync();

    // Every render takes time: each call to the clock finds it a millisecond later (bounded, so a
    // loop that settles only when time stands still ends here and is counted, never hangs the run).
    let t = Date.now();
    let calls = 0;
    vi.spyOn(Date, 'now').mockImplementation(() => (++calls < 2000 ? ++t : t));
    // Each restart of the stopped clock is a setInterval: a holder re-running in a loop starts it
    // over and over. Settled, the rail starts it once.
    // Past a bound the spy throws, so a loop that never settles fails the test instead of hanging it.
    const realSetInterval = globalThis.setInterval;
    let clockStarts = 0;
    const starts = vi.spyOn(globalThis, 'setInterval').mockImplementation(((fn: () => void, ms?: number) => {
      if (ms === 30_000 && ++clockStarts > 200) throw new Error(`the rail clock was restarted ${clockStarts} times`);
      return realSetInterval(fn, ms);
    }) as typeof setInterval);
    const errors: unknown[] = [];
    vi.spyOn(console, 'error').mockImplementation((...args) => { errors.push(args); });

    host = document.createElement('div');
    document.body.appendChild(host);
    try {
      mounted = mount(DesktopSidebar, { target: host, props: {} } as never) as Record<string, unknown>;
      await settle();
      // The daemon's notice.changed and project.changed after the read arrive on a drawn rail too.
      emit('notice:changed', { sessionManagerId: 'sm1', notice: notice('n1', 'answer', 'Why the build failed', '2026-12-01T09:02:00Z') });
      emit('project:changed', { sessionManagerId: 'sm1', project: { ...project, lastActive: '2026-12-01T09:02:00Z' } });
      await settle();
    } catch (e) {
      errors.push(e);
    }

    expect(errors.map((e) => String(Array.isArray(e) ? e.join(' ') : e)).join('\n')).not.toMatch(/effect_update_depth_exceeded/);
    expect(errors).toEqual([]);
    expect(starts.mock.calls.filter(([, ms]) => ms === 30_000).length).toBeLessThanOrEqual(2);
    const queue = host.querySelector<HTMLElement>('[data-testid="project-notices"]');
    expect(queue?.getAttribute('aria-label')).toBe('Notices for docs');
    expect(queue?.querySelector('[data-notice="n1"]')?.classList.contains('unread')).toBe(false);
    expect(queue?.querySelector('[data-notice="n2"]')?.classList.contains('unread')).toBe(true);
  });
});

describe('the tab over the desktops', () => {
  it('is called Desktops, in its label and its tooltip; the id it is saved under stays', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(DesktopSidebar, { target: host, props: {} } as never) as Record<string, unknown>;
    await settle();
    const tab = host.querySelector<HTMLElement>('[data-lens="sessions"]')!;
    expect(tab.querySelector('.lbl')!.textContent?.trim()).toBe('Desktops');
    expect(tab.title).toMatch(/^Desktops/);
    expect(host.querySelector('[data-testid="rail-lenses"]')!.innerHTML).not.toMatch(/Sessions/);
  });
});

describe('opened over the work in a narrow window', () => {
  const desktop = (id: string, sortOrder: number, isActive: boolean) => ({ id, name: id, sortOrder, isActive, foregroundProcessId: null, processes: [], attachments: [] });

  it('stays open as the desktops arrive at start, and goes when another desktop is chosen', async () => {
    const width = window.innerWidth;
    window.innerWidth = 390;
    try {
      host = document.createElement('div');
      document.body.appendChild(host);
      mounted = mount(DesktopSidebar, { target: host, props: {} } as never) as Record<string, unknown>;
      await settle();
      const fold = () => host!.querySelector<HTMLElement>('[data-testid="rail-collapse"]')!;
      expect(fold().getAttribute('aria-label')).toBe('Expand sidebar');
      fold().click();
      await settle();
      expect(fold().getAttribute('aria-label')).not.toBe('Expand sidebar');

      emit('desktop:restored', { desktops: [desktop('dA', 0, true), desktop('dB', 1, false)] });
      await settle();
      expect(desktopStore.activeDesktopId).toBe('dA');
      expect(fold().getAttribute('aria-label')).not.toBe('Expand sidebar');

      desktopStore.setActiveDesktop('dB');
      await settle();
      expect(fold().getAttribute('aria-label')).toBe('Expand sidebar');
    } finally {
      window.innerWidth = width;
    }
  });
});

describe('the tabs as the user arranged them', () => {
  const shown = () => [...host!.querySelectorAll<HTMLElement>('[data-lens]')].map((t) => t.dataset.lens);
  const more = () => host!.querySelector<HTMLButtonElement>('[data-testid="rail-more"]');
  const menu = () => [...host!.querySelectorAll<HTMLButtonElement>('.context-menu-item')];
  const choose = async (label: string) => {
    menu().find((i) => i.textContent?.trim() === label)!.click();
    await settle();
  };
  const saved = () => mockSend.mock.calls.filter(([t, p]) => t === 'ui:pref:set' && p.key === 'rail.tabs').map(([, p]) => JSON.parse(p.value));
  const tabMenu = async (id: string) => {
    host!.querySelector(`[data-lens="${id}"]`)!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true }));
    await settle();
  };

  async function mountRail(stored: object | null) {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(DesktopSidebar, { target: host, props: {} } as never) as Record<string, unknown>;
    await settle();
    const ask = mockSend.mock.calls.find(([t, p]) => t === 'ui:pref:get' && p.key === 'rail.tabs')!;
    const answer = () => emit('ui:pref:value', { ...ask[1], value: stored && JSON.stringify(stored) });
    return { answer: async () => { answer(); await settle(); } };
  }

  it('has every tab and no More button until one is hidden', async () => {
    const rail = await mountRail(null);
    await rail.answer();
    expect(shown()).toEqual(['inbox', 'sessions', 'projects', 'fleet']);
    expect(more()).toBeNull();
    await tabMenu('fleet');
    await choose('Hide');
    expect(shown()).not.toContain('fleet');
    expect(saved()).toEqual([{ order: [], hidden: ['fleet'] }]);
    more()!.click();
    await settle();
    expect(menu().map((i) => i.textContent?.trim())).toEqual(['Fleet', 'Arrange tabs…']);
  });

  it('opens a tab from More, which stays in the bar only while it is open, and saves nothing for it', async () => {
    const rail = await mountRail({ order: ['sessions', 'inbox'], hidden: ['fleet', 'backlog'] });
    await rail.answer();
    // Projects stands after Desktops in the app's own order, and the saved order has never heard of it.
    expect(shown()).toEqual(['sessions', 'projects', 'inbox']);
    more()!.click();
    await settle();
    await choose('Fleet');
    expect(shown()).toContain('fleet');
    expect(host!.querySelector('[data-lens="fleet"]')!.getAttribute('aria-selected')).toBe('true');
    host!.querySelector<HTMLElement>('[data-lens="sessions"]')!.click();
    await settle();
    expect(shown()).not.toContain('fleet');
    expect(saved()).toEqual([]);
  });

  it('what the user did before the saved arrangement arrived is added to it, and nothing saved is lost', async () => {
    const rail = await mountRail({ order: ['sessions', 'old', 'inbox', 'projects', 'backlog', 'fleet'], hidden: ['projects', 'old'] });
    await tabMenu('fleet');
    await choose('Hide');
    expect(shown()).not.toContain('fleet');
    expect(saved()).toEqual([]);
    await rail.answer();
    expect(shown()).toEqual(['sessions', 'inbox']);
    expect(saved()).toEqual([{ order: ['sessions', 'old', 'inbox', 'projects', 'backlog', 'fleet'], hidden: ['projects', 'old', 'fleet'] }]);
  });

  it('a move made before the saved arrangement arrived passes the tab the user saw, not one that arrangement hides', async () => {
    const rail = await mountRail({ order: ['inbox', 'sessions', 'fleet', 'projects', 'backlog'], hidden: ['fleet'] });
    await tabMenu('sessions');
    await choose('Move right');
    expect(shown().slice(0, 3)).toEqual(['inbox', 'projects', 'sessions']);
    await rail.answer();
    expect(shown()).toEqual(['inbox', 'projects', 'sessions']);
  });

  it('reads the saved arrangement again once connected, and saves what was done meanwhile', async () => {
    await mountRail(null);
    await tabMenu('fleet');
    await choose('Hide');
    const asks = () => mockSend.mock.calls.filter(([t, p]) => t === 'ui:pref:get' && p.key === 'rail.tabs');
    emit('ui:pref:error', { ...asks()[0][1], error: 'no' });
    await settle();
    expect(asks()).toHaveLength(1);
    for (const f of connection) f({ status: 'connected', reconnected: true });
    await settle();
    expect(asks()).toHaveLength(2);
    emit('ui:pref:value', { ...asks()[1][1], value: JSON.stringify({ order: [], hidden: ['backlog'] }) });
    await settle();
    expect(saved()).toEqual([{ order: [], hidden: ['backlog', 'fleet'] }]);
  });

  it('an arrangement from when Backlog was a tab of its own hides nothing else, and is kept', async () => {
    const rail = await mountRail({ order: ['backlog', 'sessions', 'inbox', 'projects', 'fleet'], hidden: ['backlog'] });
    await rail.answer();
    expect(shown()).toEqual(['sessions', 'inbox', 'projects', 'fleet']);
    expect(more()).toBeNull();
    await tabMenu('fleet');
    await choose('Hide');
    expect(saved()).toEqual([{ order: ['backlog', 'sessions', 'inbox', 'projects', 'fleet'], hidden: ['backlog', 'fleet'] }]);
  });

  it('says that More is open, and closed again', async () => {
    const rail = await mountRail({ order: [], hidden: ['fleet'] });
    await rail.answer();
    expect(more()!.getAttribute('aria-expanded')).toBe('false');
    more()!.click();
    await settle();
    expect(more()!.getAttribute('aria-expanded')).toBe('true');
    await choose('Arrange tabs…');
    expect(more()!.getAttribute('aria-expanded')).toBe('false');
  });

  it('closes the panel when the keyboard leaves it', async () => {
    const rail = await mountRail(null);
    await rail.answer();
    await tabMenu('sessions');
    await choose('Arrange tabs…');
    expect(host!.querySelector('[data-testid="rail-arrange"]')).not.toBeNull();
    host!.querySelector<HTMLElement>('[data-lens="sessions"]')!.focus();
    await settle();
    expect(host!.querySelector('[data-testid="rail-arrange"]')).toBeNull();
  });

  it('hiding the open tab goes to the desktops', async () => {
    const rail = await mountRail(null);
    await rail.answer();
    host!.querySelector<HTMLElement>('[data-lens="fleet"]')!.click();
    await settle();
    host!.querySelector<HTMLElement>('[data-lens="fleet"]')!.focus();
    await tabMenu('fleet');
    await choose('Hide');
    expect((document.activeElement as HTMLElement).dataset.lens).toBe('sessions');
    expect(host!.querySelector('[data-lens="sessions"]')!.getAttribute('aria-selected')).toBe('true');
    expect(shown()).not.toContain('fleet');
  });

  it('keeps the keyboard in the panel when the saved arrangement arrives and disables the button it is on', async () => {
    const rail = await mountRail({ order: ['sessions', 'inbox'], hidden: [] });
    await tabMenu('sessions');
    await choose('Arrange tabs…');
    const panel = host!.querySelector<HTMLElement>('[data-testid="rail-arrange"]')!;
    const up = panel.querySelector<HTMLButtonElement>('[data-arrange="sessions"] [data-step="-1"]')!;
    up.focus();
    await rail.answer();
    expect(up.disabled).toBe(true);
    expect(document.activeElement).toBe(panel);
  });

  it('arranges from the panel: the keyboard stays with the moved row, Escape gives it back', async () => {
    const rail = await mountRail(null);
    await rail.answer();
    host!.querySelector<HTMLElement>('[data-lens="sessions"]')!.focus();
    await tabMenu('sessions');
    await choose('Arrange tabs…');
    const panel = host!.querySelector<HTMLElement>('[data-testid="rail-arrange"]')!;
    const row = (id: string) => panel.querySelector<HTMLElement>(`[data-arrange="${id}"]`)!;
    expect(row('sessions').querySelector('input')!.disabled).toBe(true);
    row('sessions').querySelector<HTMLButtonElement>('[data-step="-1"]')!.click();
    await settle();
    expect(shown()[0]).toBe('sessions');
    // First now: up is disabled, so the keyboard is on its down.
    expect(document.activeElement).toBe(row('sessions').querySelector('[data-step="1"]'));
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await settle();
    expect(host!.querySelector('[data-testid="rail-arrange"]')).toBeNull();
    expect((document.activeElement as HTMLElement).dataset.lens).toBe('sessions');
  });
});

describe('the rail resized or collapsed before its stored width arrives', () => {
  it('keeps what the user did, and saves it once the stored values are in', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(DesktopSidebar, { target: host, props: {} as never });
    await settle();
    const asked = (key: string) => mockSend.mock.calls.find(([m, p]) => m === 'ui:pref:get' && p.key === key)![1].correlationId;
    const handle = host.querySelector<HTMLElement>('.resize-handle')!;
    handle.dispatchEvent(new MouseEvent('dblclick', { bubbles: true }));
    const width = host.querySelector<HTMLElement>('[style*="width"]')!.style.width;

    emit('ui:pref:value', { correlationId: asked(PREF_KEY_WIDTH), key: PREF_KEY_WIDTH, value: '400' });
    emit('ui:pref:value', { correlationId: asked(PREF_KEY_COLLAPSED), key: PREF_KEY_COLLAPSED, value: null });
    await settle();
    expect(host.querySelector<HTMLElement>('[style*="width"]')!.style.width).toBe(width);
    expect(mockSend.mock.calls.filter(([m, p]) => m === 'ui:pref:set' && p.key === PREF_KEY_WIDTH).map(([, p]) => `${p.value}px`)).toEqual([width]);
  });
});
