// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * Fleet runs as Projects info lines, over the REAL lens and stores: fleet registers its run-line source
 * from its own code (`fleet-run-lines.ts`) and core never names it.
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

const { openChecksPanel } = vi.hoisted(() => ({ openChecksPanel: vi.fn((_run: unknown) => null) }));
vi.mock('$lib/utils/checks-open', () => ({ openChecksPanel }));

vi.mock('$lib/utils/start-session', async (orig) => ({ ...(await orig<typeof import('$lib/utils/start-session')>()), startSessionRunning }));

import { mount, unmount, tick, flushSync } from 'svelte';
import ProjectsLens from '../rail/ProjectsLens.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { projectsStore } from '$lib/stores/projects.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { projectRegistry } from '$lib/stores/project-registry.svelte';
import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
// What wires fleet's info lines into the lens in the app (FleetPanel.svelte imports it).
import './fleet-run-lines';
import { notices } from '$lib/stores/posts.svelte';
import { checksStore } from '$lib/stores/checks.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let onFocusWork: ReturnType<typeof vi.fn>;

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

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  onFocusWork = vi.fn();
  mounted = mount(ProjectsLens, { target: host, props: { onFocusWork, onMenu: vi.fn() } } as never) as Record<string, unknown>;
  await settle();
  return mounted as unknown as { focusFirst(): boolean };
}

function restore(processes: unknown[]) {
  emit('desktop:restored', {
    desktops: [{ id: 'dA', name: 'Alpha', sortOrder: 0, isActive: true, foregroundProcessId: null, processes, attachments: [] }]
  });
  flushSync();
}

const pinned = { state: 'repo' as const, root: '/w/docs', mainRoot: '/w/docs', originUrl: 'github.com/acme/docs' };

beforeEach(() => {
  desktopStore.cleanup();
  desktopStore.initialize();
  railStore.reset();
  projectsStore().reset();
  projectRegistry.reset();
  notices.reset();
  checksStore.reset();
  fleetAllocationStore.reset();
  fleetPanel.close();
  mockSend.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  projectsStore().reset();
  railStore.reset();
  mockSend.mockReset();
  sessionManagerStore.cleanup();
});

describe('fleet runs as info lines under their project (§6.6)', () => {
  function docsProject() {
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w/docs', env: {}, shellPath: 'pwsh', state: 'connected',
      repo: { state: 'repo', root: '/w/docs', mainRoot: '/w/docs', branch: 'main', originUrl: 'github.com/acme/docs' }
    });
    restore([]);
    projectsStore().pinRepo(pinned, null, null);
  }

  it('a fleet run for the repository shows while it runs, and opens the Fleet panel at its host', async () => {
    docsProject();
    fleetAllocationStore.apply({
      rev: 1, instanceId: 'i1',
      machines: [{ name: 'buildhost3', role: 'runner', state: 'ok', host: 'buildhost3' } as never],
      allocations: [
        { id: 'a1', machine: 'buildhost3', kind: 'test', state: 'running', name: 'proj-info', group: 'test', repo: 'docs', admittedAt: Date.now() - 60_000 },
        { id: 'a2', machine: 'buildhost3', kind: 'agent', state: 'running', name: 'claude', repo: 'docs' }
      ],
      agents: []
    });
    await render();
    const lines = [...host!.querySelectorAll<HTMLElement>('[data-testid="project-run"]')];
    expect(lines).toHaveLength(1);
    expect(lines[0].textContent).toContain('proj-info');
    expect(lines[0].textContent).toContain('on buildhost3');
    lines[0].click();
    await settle();
    expect(fleetPanel.isOpen).toBe(true);
    expect(fleetPanel.host).toBe('buildhost3');
    // The Fleet panel opens over the window: the work area is not where focus goes.
    expect(onFocusWork).not.toHaveBeenCalled();
  });

  it('the lens keeps the allocation store fed while it is shown, and lets go when it goes', async () => {
    const release = vi.fn();
    const start = vi.spyOn(fleetAllocationStore, 'start').mockReturnValue(release);
    try {
      restore([]);
      await render();
      expect(start).toHaveBeenCalledTimes(1);
      expect(release).not.toHaveBeenCalled();
      unmount(mounted!);
      mounted = null;
      expect(release).toHaveBeenCalledTimes(1);
    } finally {
      start.mockRestore();
    }
  });
});
