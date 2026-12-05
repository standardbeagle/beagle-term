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

const { handlers, mockSend, startSessionRunning } = vi.hoisted(() => ({
  startSessionRunning: vi.fn(async () => ({ ok: true, desktopId: 'dNew' })),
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
import { notices } from '$lib/stores/notices.svelte';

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

    // Every render takes time: each call to the clock finds it a millisecond later.
    let t = Date.now();
    vi.spyOn(Date, 'now').mockImplementation(() => ++t);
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
    const queue = host.querySelector<HTMLElement>('[data-testid="project-notices"]');
    expect(queue?.getAttribute('aria-label')).toBe('Notices for docs');
    expect(queue?.querySelector('[data-notice="n1"]')?.classList.contains('unread')).toBe(false);
    expect(queue?.querySelector('[data-notice="n2"]')?.classList.contains('unread')).toBe(true);
  });
});
