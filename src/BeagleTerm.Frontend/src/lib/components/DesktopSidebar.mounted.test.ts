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

const { handlers, mockSend } = vi.hoisted(() => ({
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
  onConnectionChange: () => () => {},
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
