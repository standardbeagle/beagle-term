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

const { openChecksPanel } = vi.hoisted(() => ({ openChecksPanel: vi.fn((_run: unknown) => null) }));
vi.mock('$lib/utils/checks-open', () => ({ openChecksPanel }));

vi.mock('$lib/utils/start-session', async (orig) => ({ ...(await orig<typeof import('$lib/utils/start-session')>()), startSessionRunning }));

import { mount, unmount, tick, flushSync } from 'svelte';
import axe from 'axe-core';
import ProjectsLens, { projectRows } from './ProjectsLens.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { projectsStore } from '$lib/stores/projects.svelte';
import { buildProjects } from '$lib/utils/rail-projects';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { projectRegistry } from '$lib/stores/project-registry.svelte';
import { notices } from '$lib/stores/posts.svelte';
import { checksStore } from '$lib/stores/checks.svelte';
import { PREF_KEY_OTHER_TERMINALS_OPEN } from '$lib/stores/projects.svelte';
import { projectPanel } from '$lib/stores/project-summary.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { addWork } from '$lib/stores/add-work.svelte';
import { backlogStore } from '$lib/stores/backlog.svelte';
import { projectPlanStore } from '$lib/stores/project-plan.svelte';
import { answerPlan, scenes, ORCHARD } from '$lib/components/plan/plan-fixtures';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let onFocusWork: ReturnType<typeof vi.fn>;
let onMenu: ReturnType<typeof vi.fn>;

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
  onMenu = vi.fn();
  mounted = mount(ProjectsLens, { target: host, props: { onFocusWork, onMenu } } as never) as Record<string, unknown>;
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
  openChecksPanel.mockClear();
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
      'Projects appear when a session is open in a repository, or in a folder you pin.'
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

  it('a shell whose host is down stays under the project its row last recorded, never Unknown repository', async () => {
    // A reload with the host unreachable: no session manager, only the layout row's `place`.
    const place = JSON.stringify({
      cwd: '/home/dev/work/app/src',
      repo: { state: 'repo', root: '/home/dev/work/app', mainRoot: '/home/dev/work/app', branch: 'main', originUrl: 'github.com/acme/app', projectKey: 'origin:github.com/acme/app' }
    });
    restore([
      { id: 'p1', name: 'pwsh', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'workspace', sourceUri: 'workspace://dev@buildbox', place },
      // A tile on the same host, started in the same repository: its repository travels with its row too.
      { id: 't1', name: 'claude', type: 'pty', state: 'running', isForeground: false, sourceKind: 'workspace', sourceUri: 'workspace://dev@buildbox',
        cwd: '/home/dev/work/app', args: [], daemonProcessId: 'dp1', place: JSON.stringify({ cwd: '/home/dev/work/app', repo: { state: 'repo', root: '/home/dev/work/app', originUrl: 'github.com/acme/app', projectKey: 'origin:github.com/acme/app' } }) }
    ]);
    await render();
    expect(host!.querySelector('[role="tree"][aria-label="Unknown repository"]')).toBeNull();
    const tree = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"]');
    expect(tree).not.toBeNull();
    expect(tree!.querySelector<HTMLElement>('[data-kind="project"]')!.getAttribute('aria-label')).toMatch(/^app, project, main/);
    expect(tree!.querySelector('[data-row-key="process:p1"]')).not.toBeNull();
    expect(tree!.querySelector('[data-row-key="process:t1"]')).not.toBeNull();
  });

  it("records a shell's live place on its row, once, and keeps it when the session goes", async () => {
    const { startProcessPlaces } = await import('$lib/stores/process-places.svelte');
    restore([{ id: 'p1', name: 'build', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }]);
    const stop = startProcessPlaces();
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w/app/src', env: {}, shellPath: 'pwsh', state: 'connected',
      repo: { state: 'repo', root: '/w/app', mainRoot: '/w/app', branch: 'main', originUrl: 'github.com/Acme/App' }
    });
    desktopStore.desktops[0].processes[0].sessionManagerId = 'sm1';
    flushSync();
    await settle();
    const updates = () => mockSend.mock.calls.filter(([t, p]) => t === 'desktop:updateProcess' && (p as { place?: string }).place);
    expect(updates()).toHaveLength(1);
    const sent = JSON.parse((updates()[0][1] as { place: string }).place);
    expect(sent).toEqual({ cwd: '/w/app/src', repo: { state: 'repo', root: '/w/app', mainRoot: '/w/app', branch: 'main', originUrl: 'github.com/Acme/App' } });
    // The session goes (its host dropped): nothing new is recorded, and the shell stays in its project.
    sessionManagerStore.cleanup();
    flushSync();
    await settle();
    expect(updates()).toHaveLength(1);
    await render();
    expect(host!.querySelector('[role="tree"][aria-label="Unknown repository"]')).toBeNull();
    expect(host!.querySelector('[role="tree"][aria-label="Projects"] [data-row-key="process:p1"]')).not.toBeNull();
    stop();
  });

  it("a project's name opens its page, keyed as the window keys it, and so does 'Project summary' in its menu", async () => {
    restore([{ id: 'p1', name: 'build', type: 'powershell', state: 'running', isForeground: true, sourceKind: 'local' }]);
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w/app/src', env: {}, shellPath: 'pwsh', state: 'connected',
      repo: { state: 'repo', root: '/w/app', mainRoot: '/w/app', branch: 'main', originUrl: 'github.com/Acme/App', projectKey: 'origin:github.com/acme/app' }
    });
    desktopStore.desktops[0].processes[0].sessionManagerId = 'sm1';
    flushSync();
    await render();
    projectPanel.close();
    const tree = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"]')!;
    tree.querySelector<HTMLElement>('[data-testid="project-open-summary"]')!.click();
    await settle();
    expect([planView.page, planView.projectKey]).toEqual(['project', 'origin:github.com/acme/app']);
    planView.close();
    // The name opened the project and did not fold the project.
    expect(tree.querySelector('[data-row-key="process:p1"]')).not.toBeNull();
    const project = tree.querySelector<HTMLElement>('[data-kind="project"]')!;
    project.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 5, clientY: 5 }));
    await settle();
    const items = onMenu.mock.calls.at(-1)?.[2] as Array<{ label: string; action: () => void }> | undefined;
    expect(items?.map((i) => i.label)).toEqual(expect.arrayContaining(['Open the project', 'Project summary']));
    items!.find((i) => i.label === 'Project summary')!.action();
    expect([planView.page, planView.projectKey]).toEqual(['project', 'origin:github.com/acme/app']);
    expect(projectPanel.isOpen).toBe(false);
    planView.close();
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
    expect(startSessionRunning).toHaveBeenCalledWith('workspace://u@devbox:22', "Set-Location -LiteralPath '/w/docs'", { bashMode: false });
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

/** The `project:identify` requests sent so far: their manager, their paths and their correlation id. */
function identifyRequests(): Array<{ sessionManagerId: string; paths: string[]; correlationId: string }> {
  return mockSend.mock.calls.filter((c) => c[0] === 'project:identify').map((c) => c[1] as never);
}

function adopt(id: string, connectionKey?: string) {
  sessionManagerStore.adoptSessionManager({
    id, connectionKind: connectionKey ? 'ssh' : 'local', connectionUri: connectionKey ? `workspace://${connectionKey}` : null,
    connectionKey, cwd: '/home/u', env: {}, shellPath: 'bash', state: 'connected'
  } as never);
}

describe('identities a launch path is asked for (the Unknown repository bug)', () => {
  afterEach(() => sessionManagerStore.cleanup());

  /**
   * A tile restored from the layout carries its launch cwd and no `startRepo` (that lives only in the
   * page that spawned it), and a tile spawned by an older build never had one. Nothing vouched for its
   * path unless a shell on that host had stood there, so it sat under "Unknown repository" forever.
   * Now its host is asked, and it joins its project; a folder in no repository becomes its own.
   */
  it('a restored tile with no startRepo is asked of its host and lands in its project; a plain folder is an Other terminal', async () => {
    adopt('sm1');
    restore([
      { id: 't1', name: 'claude', type: 'pty', state: 'running', isForeground: true, sourceKind: 'local', cwd: '/w/beagle-term' },
      { id: 't2', name: 'bash', type: 'pty', state: 'running', isForeground: false, sourceKind: 'local', cwd: '/w/notes' }
    ]);
    await render();
    expect(host!.querySelector('[role="tree"][aria-label="Unknown repository"]')).not.toBeNull();

    const [req] = identifyRequests();
    expect(req.sessionManagerId).toBe('sm1');
    expect([...req.paths].sort()).toEqual(['/w/beagle-term', '/w/notes']);
    emit('project:identify:result', {
      correlationId: req.correlationId,
      identities: [
        { path: '/w/beagle-term', repo: { state: 'repo', root: '/w/beagle-term', mainRoot: '/w/beagle-term', branch: 'main', originUrl: 'github.com/standardbeagle/beagle-term' } },
        { path: '/w/notes', repo: { state: 'none' } }
      ]
    });
    await settle();

    expect(host!.querySelector('[role="tree"][aria-label="Unknown repository"]')).toBeNull();
    const names = [...host!.querySelectorAll<HTMLElement>('[role="tree"][aria-label="Projects"] [data-kind="project"]')]
      .map((r) => r.getAttribute('aria-label'));
    expect(names).toEqual(['beagle-term, project, main, 1 item']);
    // The folder in no repository is a raw terminal: under the folded Other terminals, counted.
    const other = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Other terminals"] [data-kind="other"]')!;
    expect(other.getAttribute('aria-expanded')).toBe('false');
    expect(other.querySelector('[data-testid="projects-other-count"]')?.textContent).toBe('1');
    // Asked once: the answer is kept, not re-asked on every render.
    await settle();
    expect(identifyRequests()).toHaveLength(1);
  });

  it('a read that failed stays Unknown repository, and is never guessed', async () => {
    adopt('sm1');
    restore([{ id: 't1', name: 'claude', type: 'pty', state: 'running', isForeground: true, sourceKind: 'local', cwd: '/w/x' }]);
    await render();
    const [req] = identifyRequests();
    emit('project:identify:result', { correlationId: req.correlationId, identities: [{ path: '/w/x', repo: { state: 'error' } }] });
    await settle();
    expect(host!.querySelector('[role="tree"][aria-label="Unknown repository"]')).not.toBeNull();
    expect(host!.querySelector('[role="tree"][aria-label="Projects"]')).toBeNull();
  });

  it("an agent's launch cwd on a remote host is asked of THAT host's daemon", async () => {
    adopt('sm-local');
    adopt('sm-widgetco', 'u@widgetco:22');
    expect(projectsStore().identityOf('u@widgetco:22', '/home/u/work/client/widgetco/src')).toBeUndefined();
    await settle();
    const [req] = identifyRequests();
    expect(req.sessionManagerId).toBe('sm-widgetco');
    expect(req.paths).toEqual(['/home/u/work/client/widgetco/src']);
    emit('project:identify:result', {
      correlationId: req.correlationId,
      identities: [{ path: '/home/u/work/client/widgetco/src', repo: { state: 'repo', root: '/home/u/work/client/widgetco', mainRoot: '/home/u/work/client/widgetco', originUrl: 'example.com/client/widgetco' } }]
    });
    await settle();
    expect(projectsStore().identityOf('u@widgetco:22', '/home/u/work/client/widgetco/src')?.originUrl).toBe('example.com/client/widgetco');
    // And anything else under that root on that host resolves from the same answer.
    expect(projectsStore().identityOf('u@widgetco:22', '/home/u/work/client/widgetco/docs')?.root).toBe('/home/u/work/client/widgetco');
  });
});

describe('Recent projects (the registry)', () => {
  afterEach(() => sessionManagerStore.cleanup());

  it('lists what a host recorded and nothing open is in, most recent first; Enter starts a session there', async () => {
    adopt('sm1');
    restore([]);
    projectRegistry.changed({ sessionManagerId: 'sm1', project: {
      key: 'repo:/w/old', kind: 'git', name: 'old', checkouts: [{ root: '/w/old', lastActive: '2026-11-01T00:00:00Z' }],
      firstSeen: '2026-10-01T00:00:00Z', lastActive: '2026-11-01T00:00:00Z', pinned: false } });
    projectRegistry.changed({ sessionManagerId: 'sm1', project: {
      key: 'folder:/w/scratch', kind: 'folder', name: 'scratch', folder: '/w/scratch', checkouts: [{ root: '/w/scratch', lastActive: '2026-11-20T00:00:00Z' }],
      firstSeen: '2026-11-20T00:00:00Z', lastActive: '2026-11-20T00:00:00Z', pinned: false } });
    await render();

    const rows = [...host!.querySelectorAll<HTMLElement>('[role="tree"][aria-label="Recent projects"] [data-kind="recent"]')];
    // An unpinned folder is where a raw terminal was, not a project: not listed (§6.6).
    expect(rows.map((r) => r.textContent)).toEqual([expect.stringContaining('old')]);
    rows[0].focus();
    rows[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(startSessionRunning).toHaveBeenCalledWith(null, expect.stringContaining('/w/old'), { bashMode: false });
  });

  it('a pinned registry project with nothing open is an empty pinned project, not Recent', async () => {
    adopt('sm1');
    restore([]);
    projectRegistry.changed({ sessionManagerId: 'sm1', project: {
      key: 'origin:github.com/acme/docs', kind: 'git', name: 'docs', originUrl: 'github.com/acme/docs',
      checkouts: [{ root: '/w/docs', lastActive: '2026-11-01T00:00:00Z' }], firstSeen: '', lastActive: '2026-11-01T00:00:00Z', pinned: true } });
    await render();
    expect(host!.querySelector('[role="tree"][aria-label="Recent projects"]')).toBeNull();
    const row = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"] [data-kind="project"]')!;
    expect(row.getAttribute('aria-label')).toContain('docs, pinned project');
  });

  it("shows a project's unread notices on its row and opens its queue at the top of the lens", async () => {
    adopt('sm1');
    restore([]);
    projectRegistry.changed({ sessionManagerId: 'sm1', project: {
      key: 'origin:github.com/acme/docs', kind: 'git', name: 'docs', originUrl: 'github.com/acme/docs',
      checkouts: [{ root: '/w/docs', lastActive: '2026-11-01T00:00:00Z' }], firstSeen: '', lastActive: '2026-11-01T00:00:00Z', pinned: true } });
    notices.changed({ sessionManagerId: 'sm1', notice: {
      id: 'n1', projectKey: 'origin:github.com/acme/docs', projectName: 'docs', kind: 'answer', severity: 'info',
      title: 'Why the build failed', body: 'The lockfile.', actions: [], from: { processId: 'p9', name: 'claude', agent: 'claude' },
      createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null } });
    await render();
    const row = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"] [data-kind="project"]')!;
    expect(row.getAttribute('aria-label')).toContain('1 unread notice');
    const badge = row.querySelector<HTMLButtonElement>('[data-testid="project-notice-count"]')!;
    expect(badge.textContent).toBe('1');
    badge.click();
    flushSync();
    await tick();
    const panel = host!.querySelector<HTMLElement>('[data-testid="project-notices"]')!;
    expect(panel.getAttribute('aria-label')).toBe('Notices for docs');
    expect(panel.querySelector('[data-testid="project-notice"]')?.textContent).toContain('Why the build failed');
  });

  /**
   * The rail went dark with effect_update_depth_exceeded when a notice was opened from the Inbox: the
   * queue's focus effect read `open` and assigned a new Set to it, so every run invalidated itself.
   * Opening a notice by id, then the host's notice.changed (read) and project.changed that follow,
   * must leave the queue rendered with that notice read.
   */
  it('opening a notice from the Inbox reads it once and the rail keeps rendering', async () => {
    const errors: unknown[] = [];
    const consoleError = vi.spyOn(console, 'error').mockImplementation((...args) => { errors.push(args); });
    const project = {
      key: 'origin:github.com/acme/docs', kind: 'git', name: 'docs', originUrl: 'github.com/acme/docs',
      checkouts: [{ root: '/w/docs', lastActive: '2026-11-01T00:00:00Z' }], firstSeen: '', lastActive: '2026-11-01T00:00:00Z', pinned: true };
    const notice = {
      id: 'n1', projectKey: project.key, projectName: 'docs', kind: 'answer', severity: 'info',
      title: 'Why the build failed', body: 'The lockfile.', actions: [], from: { processId: 'p9', name: 'claude', agent: 'claude' },
      createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', readAt: null };
    try {
      adopt('sm1');
      restore([]);
      emit('project:changed', { sessionManagerId: 'sm1', project });
      emit('notice:changed', { sessionManagerId: 'sm1', notice });
      await render();
      const step = async (act: () => void) => {
        try { act(); await settle(); } catch (e) { errors.push(e); }
      };

      // The Inbox's open-notices act.
      await step(() => notices.openPanel(project.key, 'n1'));
      // The daemon's answer to notice.read, and the registry's re-identify after it.
      await step(() => emit('notice:changed', { sessionManagerId: 'sm1', notice: { ...notice, readAt: '2026-12-01T09:01:00Z', updatedAt: '2026-12-01T09:01:00Z' } }));
      await step(() => emit('project:changed', { sessionManagerId: 'sm1', project: { ...project, lastActive: '2026-12-01T09:01:00Z' } }));

      expect(errors.map(String).join('\n')).not.toMatch(/effect_update_depth_exceeded/);
      expect(errors).toEqual([]);
      const reads = mockSend.mock.calls.filter(([t]) => t === 'notice:read');
      expect(reads).toHaveLength(1);
      const panel = host!.querySelector<HTMLElement>('[data-testid="project-notices"]')!;
      expect(panel).not.toBeNull();
      const item = panel.querySelector<HTMLElement>('[data-notice="n1"]')!;
      expect(item.classList.contains('unread')).toBe(false);
      // The rail shows the TL;DR only; the body is read in the notice column.
      expect(item.textContent).not.toContain('The lockfile.');
      expect(host!.querySelector('[role="tree"][aria-label="Projects"] [data-kind="project"]')).not.toBeNull();
    } finally {
      consoleError.mockRestore();
    }
  });
});

describe('Other terminals (§6.6)', () => {
  afterEach(() => sessionManagerStore.cleanup());

  const raw = [
    { id: 't1', name: 'bash', type: 'pty', state: 'running', isForeground: true, sourceKind: 'local', cwd: '/home/u' },
    { id: 't2', name: 'bash', type: 'pty', state: 'running', isForeground: false, sourceKind: 'local', cwd: '/work' }
  ];

  async function answerNone() {
    const [req] = identifyRequests();
    emit('project:identify:result', {
      correlationId: req.correlationId,
      identities: req.paths.map((path) => ({ path, repo: { state: 'none' } }))
    });
    await settle();
  }

  function prefGets(key: string): string[] {
    return mockSend.mock.calls.filter(([t, p]) => t === 'ui:pref:get' && (p as { key: string }).key === key)
      .map(([, p]) => (p as { correlationId: string }).correlationId);
  }

  it('raw terminals are one folded section at the bottom, with a count; never project rows', async () => {
    adopt('sm1');
    restore(raw);
    await render();
    await answerNone();
    expect(host!.querySelector('[role="tree"][aria-label="Projects"]')).toBeNull();
    // Only raw terminals: the lens still says how projects appear.
    expect(host!.querySelector('[data-testid="projects-empty"]')).not.toBeNull();
    const other = host!.querySelector<HTMLElement>('[data-testid="projects-other"]')!;
    expect(other.getAttribute('aria-expanded')).toBe('false');
    expect(other.getAttribute('aria-label')).toBe('Other terminals, not in a project, 2 terminals');
    expect(host!.querySelector('[data-testid="projects-other-count"]')?.textContent).toBe('2');
    expect(host!.querySelector('[role="tree"][aria-label="Other terminals"] [data-row-key="process:t1"]')).toBeNull();

    other.click();
    await settle();
    expect(other.getAttribute('aria-expanded')).toBe('true');
    expect(host!.querySelector('[data-testid="projects-other-count"]')).toBeNull();
    const tree = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Other terminals"]')!;
    expect(tree.querySelector('[data-row-key="process:t1"]')).not.toBeNull();
    expect(tree.querySelector('[data-row-key="process:t2"]')).not.toBeNull();
  });

  it('whether it is open is remembered as a UI preference, and restored', async () => {
    adopt('sm1');
    restore(raw);
    await render();
    await answerNone();
    const [id] = prefGets(PREF_KEY_OTHER_TERMINALS_OPEN);
    expect(id).toBeTruthy();
    emit('ui:pref:value', { key: PREF_KEY_OTHER_TERMINALS_OPEN, value: 'true', correlationId: id });
    await settle();
    const other = host!.querySelector<HTMLElement>('[data-testid="projects-other"]')!;
    expect(other.getAttribute('aria-expanded')).toBe('true');

    other.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }));
    await settle();
    expect(other.getAttribute('aria-expanded')).toBe('false');
    expect(mockSend.mock.calls.filter(([t]) => t === 'ui:pref:set').map(([, p]) => p))
      .toEqual([{ key: PREF_KEY_OTHER_TERMINALS_OPEN, value: 'false' }]);
  });

  it('a pinned folder stays a project with its terminal in it', async () => {
    adopt('sm1');
    restore([raw[0]]);
    projectsStore().pinRepo({ state: 'repo', root: '/w/docs', originUrl: 'github.com/acme/docs' }, null, null);
    projectRegistry.changed({ sessionManagerId: 'sm1', project: {
      key: 'folder:/home/u', kind: 'folder', name: 'u', folder: '/home/u', checkouts: [{ root: '/home/u', lastActive: '2026-11-20T00:00:00Z' }],
      firstSeen: '2026-11-20T00:00:00Z', lastActive: '2026-11-20T00:00:00Z', pinned: true } });
    await render();
    await answerNone();
    const names = [...host!.querySelectorAll<HTMLElement>('[role="tree"][aria-label="Projects"] [data-kind="project"]')]
      .map((r) => r.getAttribute('aria-label'));
    expect(names).toEqual([expect.stringMatching(/^docs, pinned project/), 'u, pinned folder, on This PC, /home/u, 1 item']);
    expect(host!.querySelector('[data-testid="projects-other"]')).toBeNull();
  });
});

describe('runs as info lines under their project (§6.6)', () => {
  afterEach(() => sessionManagerStore.cleanup());

  function docsProject() {
    sessionManagerStore.adoptSessionManager({
      id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w/docs', env: {}, shellPath: 'pwsh', state: 'connected',
      repo: { state: 'repo', root: '/w/docs', mainRoot: '/w/docs', branch: 'main', originUrl: 'github.com/acme/docs' }
    });
    restore([]);
    projectsStore().pinRepo(pinned, null, null);
  }

  it('a check run in the project is one line: kind, tool, counts, age; Enter opens its checks', async () => {
    docsProject();
    const run = {
      id: 'c1', kind: 'test', tool: 'vitest', state: 'failed', cwd: '/w/docs/src',
      repoRoot: '/w/docs', startedAt: new Date(Date.now() - 5 * 60_000).toISOString(), endedAt: new Date(Date.now() - 4 * 60_000).toISOString(),
      counts: { failed: 2, passed: 10 }, exitCode: 1,
      outcome: { outcome: 'failed-verdict', cause: 'tests-failed', alerts: false }
    };
    checksStore.changed({ sessionManagerId: 'sm1', run });
    await render();
    const line = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"] [data-testid="project-run"]')!;
    expect(line).not.toBeNull();
    expect(line.dataset.state).toBe('failed');
    expect(line.textContent).toContain('vitest');
    expect(line.textContent).toContain('2 failed · 10 passed');
    expect(line.textContent).toContain('4m');
    expect(line.getAttribute('aria-label')).toMatch(/^test vitest, failed, 2 failed · 10 passed, .*Enter opens its checks\.$/);
    const project = host!.querySelector<HTMLElement>('[data-kind="project"]')!;
    // Failing tests are a finding the run delivered, never "failing": that word is the machinery's.
    expect(project.getAttribute('aria-label')).toContain('1 with findings');
    expect(project.getAttribute('aria-label')).not.toContain('failing');
    expect(line.classList).toContain('finding');
    expect(line.classList).not.toContain('failed');

    line.focus();
    line.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await settle();
    expect(openChecksPanel).toHaveBeenCalledTimes(1);
    expect((openChecksPanel.mock.calls[0][0] as { id: string }).id).toBe('c1');
  });
});


describe("a terminal is filed under the project its daemon says it is in", () => {
  it('a tile started in one folder whose program works in a repository is listed under that repository, by the daemon\'s word', async () => {
    const { terminalPlaces } = await import('$lib/stores/terminal-places.svelte');
    restore([
      { id: 't1', name: 'claude', type: 'pty', state: 'running', isForeground: true, sourceKind: 'local', cwd: '/home/u/client/site', daemonProcessId: 'dp1', args: [] }
    ]);
    terminalPlaces.note('dp1', { project: { key: 'origin:github.com/acme/tool', name: 'tool', branch: 'fix/deploy' }, folder: null }, true);
    await render();
    const tree = host!.querySelector<HTMLElement>('[role="tree"][aria-label="Projects"]');
    expect(tree).not.toBeNull();
    expect([...tree!.querySelectorAll<HTMLElement>('[data-kind="project"]')].map((r) => r.getAttribute('aria-label')))
      .toEqual(['tool, project, fix/deploy, 1 item']);
    expect(tree!.querySelector('[data-row-key="process:t1"]')).not.toBeNull();
    expect(host!.querySelector('[role="tree"][aria-label="Unknown repository"]')).toBeNull();
    terminalPlaces.clear();
  });
});

describe('the planning pages', () => {
  afterEach(() => { planView.close(); projectPlanStore.reset(); });

  it('has the pages there are at the top, also before the first project, and opens one', async () => {
    await render();
    const nav = host!.querySelector<HTMLElement>('[data-testid="plan-nav"]')!;
    const first = host!.querySelector('[data-testid="projects-lens"]')!.firstElementChild;
    expect(first).toBe(nav);
    expect([...nav.querySelectorAll<HTMLElement>('button')].map((b) => b.dataset.page)).toEqual(['overview', 'days']);
    nav.querySelector('button')!.click();
    await settle();
    expect([planView.page, nav.querySelector('button')!.getAttribute('aria-current')]).toEqual(['overview', 'page']);
    // Opening a page is not opening work: that would close the page again.
    expect(onFocusWork).not.toHaveBeenCalled();
  });

  it("says on a project's row, and in its name, what it comes to", async () => {
    mockSend.mockImplementation((type: string, payload: Record<string, unknown>) => {
      if (type === 'plan:overview') queueMicrotask(() => emit('plan:overview:result', { ...(answerPlan(scenes.normal(), type, payload) as object), correlationId: payload.correlationId }));
    });
    const { terminalPlaces } = await import('$lib/stores/terminal-places.svelte');
    restore([{ id: 't1', name: 'claude', type: 'pty', state: 'running', isForeground: true, sourceKind: 'local', cwd: '/w/orchard-api', daemonProcessId: 't-auth', args: [] }]);
    terminalPlaces.note('t-auth', { project: { key: ORCHARD, name: 'orchard-api', branch: 'feat/passkeys' }, folder: null }, true);
    await render();
    await settle();
    const line = host!.querySelector<HTMLElement>('[data-testid="project-plan-line"]')!;
    expect(line.dataset.tone).toBe('need');
    expect(line.textContent).toMatch(/Needs you.*1 running, 1 in the backlog, 1 open/);
    expect(line.closest('[data-kind="project"]')!.getAttribute('aria-label')).toMatch(/needs you/);
    terminalPlaces.clear();
  });
});

describe('the backlog in the Projects list', () => {
  const DOCS = 'origin:github.com/acme/docs';
  afterEach(() => { planView.close(); projectPlanStore.reset(); backlogStore.reset(); addWork.close(); });

  async function withWork(states: string[], pinned = true) {
    sessionManagerStore.adoptSessionManager({ id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected' } as never);
    restore([]);
    projectRegistry.changed({ sessionManagerId: 'sm1', project: {
      key: DOCS, kind: 'git', name: 'docs', originUrl: 'github.com/acme/docs',
      checkouts: [{ root: '/w/docs', lastActive: '2026-11-01T00:00:00Z' }], firstSeen: '', lastActive: '2026-11-01T00:00:00Z', pinned } });
    const listed = backlogStore.refresh('sm1');
    await settle();
    const ask = mockSend.mock.calls.filter((c) => c[0] === 'backlog:list').at(-1)![1] as { correlationId: string };
    emit('backlog:list:result', { correlationId: ask.correlationId, paused: { global: false, projects: [] }, maxRunning: 2, running: 0,
      items: states.map((state, n) => ({ id: `i${n}`, project: DOCS, projectName: 'docs', agent: 'claude', prompt: 'p', title: `Task ${n}`, priority: 'normal', rank: n, state, createdAt: '2026-12-08T10:00:00Z' })) });
    await listed;
    await render();
    await settle();
  }
  const work = () => [...host!.querySelectorAll<HTMLElement>('[data-testid="project-work"]')];

  it('lists what waits under its project, what may start first, and opens the item on the project\'s page', async () => {
    await withWork(['entered', 'running', 'ready', 'finished']);
    expect(work().map((r) => r.getAttribute('aria-label'))).toEqual(['Task 2, ready to run. Enter opens it.', 'Task 0, entered. Enter opens it.']);
    expect(host!.querySelector('[data-page="days"]')!.textContent).toContain('1 ready to run, 1 entered');
    work()[0].click();
    await settle();
    expect([planView.page, planView.projectKey, planView.pieceId]).toEqual(['project', DOCS, 'i2']);
  });

  it('says on the row of a project with nothing open what waits in it', async () => {
    await withWork(['ready', 'entered', 'entered'], false);
    const recent = host!.querySelector('[data-testid="project-recent"]')!;
    expect(recent.querySelector('[data-testid="recent-work"]')!.textContent).toBe('1 ready to run, 2 entered');
    expect(recent.getAttribute('aria-label')).toContain('1 ready to run, 2 entered');
  });

  it('stops at a few, and the last row opens the project with all of them', async () => {
    await withWork(Array.from({ length: 8 }, () => 'ready'));
    expect(work()).toHaveLength(5);
    expect(work()[4].textContent).toContain('4 more in the backlog');
    work()[4].click();
    await settle();
    expect([planView.page, planView.pieceId]).toEqual(['project', null]);
  });

  it('has Add work at the top once a host has a backlog', async () => {
    await render();
    expect(host!.querySelector('[data-testid="rail-add-work"]')).toBeNull();
    unmount(mounted!);
    host!.remove();
    await withWork([]);
    host!.querySelector<HTMLElement>('[data-testid="rail-add-work"]')!.click();
    expect(addWork.isOpen).toBe(true);
  });
});
