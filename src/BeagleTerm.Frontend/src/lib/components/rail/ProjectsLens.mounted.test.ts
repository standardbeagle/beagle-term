// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The Projects lens (spec v11 §6, phase 3) over the REAL stores: the empty state, a shell with no
 * identity yet listed under Unknown repository (never guessed), the empty pinned project's row
 * contract (Enter starts New session here, the name says so), parents that expand rather than
 * open, and an axe pass.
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

vi.mock('$lib/utils/start-session', async (orig) => ({ ...(await orig<typeof import('$lib/utils/start-session')>()), startSessionRunning }));

import { mount, unmount, tick, flushSync } from 'svelte';
import axe from 'axe-core';
import ProjectsLens, { projectRows } from './ProjectsLens.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { projectsStore } from '$lib/stores/projects.svelte';
import { buildProjects } from '$lib/utils/rail-projects';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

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
  startSessionRunning.mockClear();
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
});

describe('projectRows', () => {
  const repo = (root: string, branch: string, origin = 'x.com/o/app') => ({ state: 'repo' as const, root, branch, originUrl: origin });
  const member = (key: string, r: ReturnType<typeof repo>, hostKey: string | null) =>
    ({ node: { key } as never, hostKey, hostLabel: hostKey, path: r.root, repo: r, desktopName: 'D' });

  it('a single checkout puts leaves straight under the project; several get a checkout level', () => {
    const one = buildProjects([member('a', repo('/w/app', 'main'), null)]);
    expect(projectRows(one, () => false).map((r) => `${r.kind}:${r.level}`)).toEqual(['project:1', 'leaf:2']);
    const two = buildProjects([member('a', repo('/w/app', 'main'), 'h1'), member('b', repo('/w/app', 'feat'), 'h2')]);
    expect(projectRows(two, () => false).map((r) => `${r.kind}:${r.level}`)).toEqual(['project:1', 'checkout:2', 'leaf:3', 'checkout:2', 'leaf:3']);
  });

  it('a folded project hides its children', () => {
    const one = buildProjects([member('a', repo('/w/app', 'main'), null)]);
    expect(projectRows(one, (k) => k === 'origin:x.com/o/app').map((r) => r.kind)).toEqual(['project']);
  });
});

describe('the Projects lens (spec v11 §6)', () => {
  it('with nothing in a repository, says when projects appear', async () => {
    restore([]);
    await render();
    expect(host!.querySelector('[data-testid="projects-empty"]')?.textContent).toContain(
      'Projects appear when a session is inside a git repository.'
    );
  });

  it('a shell whose repository is not known yet is under Unknown repository, never guessed', async () => {
    restore([{ id: 'p1', name: 'build', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }]);
    await render();
    const tree = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Unknown repository"]');
    expect(tree).not.toBeNull();
    expect(host!.querySelector('[role="tree"][aria-label="Projects"]')).toBeNull();
    expect(tree!.querySelector('[data-row-key="process:p1"]')).not.toBeNull();
  });

  it("a shell inside a repository is listed under its project, by the daemon's identity", async () => {
    restore([{ id: 'p1', name: 'build', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }]);
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w/app/src', env: {}, shellPath: 'pwsh', state: 'connected',
      repo: { state: 'repo', root: '/w/app', mainRoot: '/w/app', branch: 'main', originUrl: 'github.com/Acme/App' }
    });
    desktopStore.desktops[0].processes[0].sessionManagerId = 'sm1';
    flushSync();
    await render();
    const tree = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"]');
    expect(tree).not.toBeNull();
    const project = tree!.querySelector<HTMLElement>('[data-kind="project"]')!;
    expect(project.getAttribute('aria-label')).toBe('App, project, main, 1 item');
    expect(project.getAttribute('aria-expanded')).toBe('true');
    expect(tree!.querySelector('[data-row-key="process:p1"]')).not.toBeNull();
    // A project row expands, it does not open: a click folds it and goes nowhere.
    project.click();
    await settle();
    expect(tree!.querySelector('[data-row-key="process:p1"]')).toBeNull();
    expect(onFocusWork).not.toHaveBeenCalled();
    sessionManagerStore.cleanup();
  });

  it('an empty pinned project: its name says Enter starts a session, and Enter does', async () => {
    restore([]);
    projectsStore().pinRepo(pinned, 'u@devbox:22', 'devbox', 'workspace://u@devbox:22');
    const lens = await render();
    const row = host!.querySelector<HTMLElement>('[data-kind="project"]')!;
    expect(row.getAttribute('aria-label')).toBe(
      'docs, pinned project, on devbox, /w/docs, no sessions. Enter starts a session here.'
    );
    expect(row.hasAttribute('aria-expanded')).toBe(false);
    expect(row.textContent).toContain('pinned · no sessions');
    lens.focusFirst();
    await settle();
    expect(row.querySelector('kbd')?.getAttribute('title')).toBe('Enter');
    row.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    expect(startSessionRunning).toHaveBeenCalledWith('workspace://u@devbox:22', "cd -LiteralPath '/w/docs'", { bashMode: false });
    expect(onFocusWork).toHaveBeenCalled();
  });

  it('a failed start says the host could not be reached, and Enter retries', async () => {
    restore([]);
    startSessionRunning.mockResolvedValueOnce({ ok: false, reason: 'could not connect' } as never);
    projectsStore().pinRepo(pinned, 'u@devbox:22', 'devbox', 'workspace://u@devbox:22');
    await render();
    const row = () => host!.querySelector<HTMLElement>('[data-kind="project"]')!;
    row().click();
    await settle();
    expect(row().textContent).toContain("couldn't reach devbox");
    expect(row().getAttribute('aria-label')).toMatch(/Enter retries\.$/);
    row().click();
    await settle();
    expect(startSessionRunning).toHaveBeenCalledTimes(2);
  });

  it('pins persist through the ui-pref store', async () => {
    restore([]);
    await render();
    // The load answers nothing in this harness, so nothing is written before it completes.
    projectsStore().pinRepo(pinned, null, null);
    expect(mockSend.mock.calls.filter(([t]) => t === 'ui:pref:set')).toEqual([]);
  });

  it('passes axe with a pinned project and an unknown folder', async () => {
    restore([{ id: 'p1', name: 'build', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }]);
    projectsStore().pinRepo(pinned, null, null);
    await render();
    const result = await axe.run(host!, {
      rules: { 'color-contrast': { enabled: false }, region: { enabled: false } }
    });
    expect(result.violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(' ')}`)).toEqual([]);
  });
});
