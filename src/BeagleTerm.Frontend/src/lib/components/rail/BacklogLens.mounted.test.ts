// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * The Backlog lens over the REAL stores (backlog, project registry, rpc): one section per project
 * with items, rows in display order with their state, and each control sending the right
 * `backlog:*` request with the host's session manager.
 */

// Force Svelte's client build (the server build's flushSync and reactivity notify nobody).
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
import BacklogLens from './BacklogLens.svelte';
import { askNavView } from '$lib/stores/view-nav';
import { backlogStore } from '$lib/stores/backlog.svelte';
import { projectRegistry } from '$lib/stores/project-registry.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { unplacedStore } from '$lib/stores/unplaced.svelte';

const APP = 'origin:github.com/acme/app';
const WEB = 'origin:github.com/acme/web';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let onFocusWork: ReturnType<typeof vi.fn>;
let confirmStub: ReturnType<typeof vi.fn>;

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

function sent(type: string): Array<Record<string, unknown>> {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
}

/** Answers the latest `type` request the way the relay does. */
async function answer(type: string, value: Record<string, unknown>) {
  const req = sent(type).at(-1);
  expect(req, `no ${type} was sent`).toBeDefined();
  emit(`${type}:result`, { correlationId: req!.correlationId, ...value });
  await settle();
}

function wire(id: string, over: Record<string, unknown> = {}) {
  return {
    id, project: APP, projectName: 'app', agent: 'claude', prompt: `prompt ${id}`, title: `Task ${id}`,
    priority: 'normal', rank: 1024, state: 'queued', attempts: 0, createdAt: '2026-12-08T10:00:00Z', ...over
  };
}

async function seed(items: unknown[], paused = { global: false, projects: [] as string[] }) {
  const listed = backlogStore.refresh('sm1');
  await settle();
  await answer('backlog:list', {
    items, paused, maxRunning: 3, running: 1, capacity: { provider: 'local', state: 'ok', text: '6 cores free' },
    daemonInstanceId: 'i1', persistent: true
  });
  await listed;
  await settle();
}

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  onFocusWork = vi.fn();
  mounted = mount(BacklogLens, { target: host, props: { onFocusWork } } as never) as Record<string, unknown>;
  await settle();
}

function rows(): HTMLElement[] {
  return [...host!.querySelectorAll<HTMLElement>('[data-testid="backlog-item"]')];
}

function row(id: string): HTMLElement {
  const r = host!.querySelector<HTMLElement>(`[data-testid="backlog-item"][data-id="${id}"]`);
  expect(r, `row ${id}`).not.toBeNull();
  return r!;
}

function click(el: Element | null | undefined) {
  expect(el).toBeTruthy();
  (el as HTMLElement).click();
}

beforeEach(async () => {
  mockSend.mockClear();
  backlogStore.reset();
  projectRegistry.reset();
  desktopStore.cleanup();
  desktopStore.initialize();
  sessionManagerStore.adoptSessionManager({
    id: 'sm1', connectionKind: 'local', connectionUri: null, cwd: '/w', env: {}, shellPath: 'pwsh', state: 'connected'
  } as never);
  projectRegistry.changed({ sessionManagerId: 'sm1', project: { key: APP, name: 'Acme App', kind: 'git', checkouts: [] } });
  projectRegistry.changed({ sessionManagerId: 'sm1', project: { key: WEB, name: 'Acme Web', kind: 'git', checkouts: [] } });
  confirmStub = vi.fn(() => true);
  vi.stubGlobal('confirm', confirmStub);
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  sessionManagerStore.cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('BacklogLens', () => {
  it('says so when no host keeps a backlog', async () => {
    await render();
    expect(host!.querySelector('[data-testid="backlog-empty"]')).not.toBeNull();
    expect((host!.querySelector('[data-testid="backlog-add-top"]') as HTMLButtonElement).disabled).toBe(true);
  });

  it('renders one section per project, named by the registry, rows in display order', async () => {
    await seed([
      wire('bl_q2', { rank: 2048 }),
      wire('bl_q1', { rank: 1024, waitingFor: 'capacity', waitingText: 'Waiting for 2 free cores' }),
      wire('bl_run', { state: 'running', activity: 'working', processId: 'p9' }),
      wire('bl_web', { project: WEB, projectName: 'web', state: 'failed', reason: 'spawn-failed: no agy', attempts: 2 })
    ]);
    await render();

    const sections = [...host!.querySelectorAll<HTMLElement>('[data-testid="backlog-project"]')];
    expect(sections.map((s) => s.getAttribute('aria-label'))).toEqual(['Acme App', 'Acme Web']);
    expect([...sections[0].querySelectorAll('[data-testid="backlog-item"]')].map((r) => r.getAttribute('data-id'))).toEqual(['bl_run', 'bl_q1', 'bl_q2']);
    expect(host!.querySelector('[data-testid="backlog-running"]')!.textContent).toBe('running 1 of 3');
    expect(host!.querySelector('[data-testid="backlog-capacity"]')!.textContent).toContain('6 cores free');

    // A queued item: a neutral chip, no ring; its wait is said.
    expect(row('bl_q1').querySelector('[data-testid="backlog-queued-chip"]')).not.toBeNull();
    expect(row('bl_q1').querySelector('.state-ring')).toBeNull();
    expect(row('bl_q1').textContent).toContain('Waiting for 2 free cores');

    // A failed one: its reason and attempts, the disconnected ring, Retry.
    const failed = row('bl_web');
    expect(failed.textContent).toContain('spawn-failed: no agy');
    expect(failed.textContent).toContain('2 attempts');
    expect(failed.querySelector('.state-ring')!.getAttribute('data-state')).toBe('disconnected');
    expect(failed.querySelector('[data-testid="backlog-retry"]')).not.toBeNull();
  });

  it('shows a running item\'s activity ring, and its link opens its terminal', async () => {
    await seed([wire('bl_run', { state: 'running', activity: 'needs-input', processId: 'p9' })]);
    const locate = vi.spyOn(desktopStore, 'locateDaemonProcessPane').mockReturnValue({ desktopId: 'dA', processId: 't1' });
    const goTo = vi.spyOn(desktopStore, 'goToTerminal').mockImplementation(() => {});
    await render();

    const r = row('bl_run');
    expect(r.querySelector('.state-ring')!.getAttribute('data-state')).toBe('needs-input');
    expect(r.textContent).toContain('needs you');
    click(r.querySelector('[data-testid="backlog-open-terminal"]'));
    expect(locate).toHaveBeenCalledWith('p9');
    expect(goTo).toHaveBeenCalledWith('dA', 't1');
    await vi.waitFor(() => expect(onFocusWork).toHaveBeenCalled());
  });

  it('says what a running item asks, and names its button for it', async () => {
    const why = { level: 'needs-you', rank: 0, headline: 'Waiting on you', detail: 'Trust this folder?', ageStyle: 'headline', ageFrom: Date.now() - 6 * 60_000 };
    await seed([wire('bl_run', { state: 'running', activity: 'needs-input', processId: 'p9', why })]);
    await render();
    const r = row('bl_run');
    expect(r.querySelector('[data-testid="backlog-ask"]')!.textContent).toBe('Trust this folder? · 6m');
    expect(r.textContent!.match(/needs you/gi)).toHaveLength(1);
    expect(r.querySelector('[data-testid="backlog-open-terminal"]')!.textContent).toContain('Open its terminal');
  });

  it('says where to look when no desktop shows the terminal and none could be given it', async () => {
    await seed([wire('bl_run', { state: 'finished', exitCode: 0, processId: 'p9' })]);
    vi.spyOn(desktopStore, 'locateDaemonProcessPane').mockReturnValue(undefined);
    vi.spyOn(unplacedStore, 'refresh').mockResolvedValue(undefined);
    await render();
    click(row('bl_run').querySelector('[data-testid="backlog-open-terminal"]'));
    await settle();
    expect(host!.querySelector('[data-testid="backlog-error"]')!.textContent).toContain('on no desktop');
    expect(onFocusWork).not.toHaveBeenCalled();
  });

  it('pauses a project, and the whole host', async () => {
    await seed([wire('bl_a')]);
    await render();

    click(host!.querySelector('[data-testid="backlog-pause-project"]'));
    await settle();
    expect(sent('backlog:pause').at(-1)).toMatchObject({ sessionManagerId: 'sm1', project: APP });
    await answer('backlog:pause', { paused: { global: false, projects: [APP] } });
    const projectToggle = host!.querySelector('[data-testid="backlog-pause-project"]')!;
    expect(projectToggle.getAttribute('aria-pressed')).toBe('true');
    expect(projectToggle.getAttribute('aria-label')).toBe('Resume Acme App');

    click(projectToggle);
    await settle();
    expect(sent('backlog:resume').at(-1)).toMatchObject({ sessionManagerId: 'sm1', project: APP });
    await answer('backlog:resume', { paused: { global: false, projects: [] } });

    click(host!.querySelector('[data-testid="backlog-pause-global"]'));
    await settle();
    const global = sent('backlog:pause').at(-1)!;
    expect(global.sessionManagerId).toBe('sm1');
    expect(global.project).toBeUndefined();
    await answer('backlog:pause', { paused: { global: true, projects: [] } });
    expect(host!.querySelector('[data-testid="backlog-pause-global"]')!.getAttribute('aria-pressed')).toBe('true');
    expect(host!.querySelector('[data-testid="backlog-capacity"]')!.textContent).toContain('paused');
  });

  it('moves a queued item up and down by beforeId / bottom', async () => {
    await seed([wire('bl_a', { rank: 1 }), wire('bl_b', { rank: 2 }), wire('bl_c', { rank: 3 })]);
    await render();

    expect((row('bl_a').querySelector('[data-testid="backlog-move-up"]') as HTMLButtonElement).disabled).toBe(true);
    expect((row('bl_c').querySelector('[data-testid="backlog-move-down"]') as HTMLButtonElement).disabled).toBe(true);

    click(row('bl_b').querySelector('[data-testid="backlog-move-up"]'));
    await settle();
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'bl_b', beforeId: 'bl_a' });
    await answer('backlog:reorder', { item: wire('bl_b', { rank: 0.5 }) });
    expect(rows().map((r) => r.getAttribute('data-id'))).toEqual(['bl_b', 'bl_a', 'bl_c']);

    click(row('bl_a').querySelector('[data-testid="backlog-move-down"]'));
    await settle();
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'bl_a', position: 'bottom' });
    await answer('backlog:reorder', { item: wire('bl_a', { rank: 4 }) });
  });

  it('removes an item after asking, and retries a failed one', async () => {
    await seed([wire('bl_a'), wire('bl_f', { state: 'failed', reason: 'no-folder' })]);
    await render();

    click(row('bl_a').querySelector('[data-testid="backlog-remove"]'));
    await settle();
    expect(confirmStub).toHaveBeenCalled();
    expect(sent('backlog:remove').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'bl_a' });
    await answer('backlog:remove', { id: 'bl_a', removed: true });
    expect(host!.querySelector('[data-id="bl_a"]')).toBeNull();

    click(row('bl_f').querySelector('[data-testid="backlog-retry"]'));
    await settle();
    expect(sent('backlog:retry').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'bl_f' });
    await answer('backlog:retry', { item: wire('bl_f') });
    expect(row('bl_f').getAttribute('data-state')).toBe('queued');
  });

  it('offers "Clear finished" only while there are ended items, and clears them', async () => {
    await seed([wire('bl_a')]);
    await render();
    expect(host!.querySelector('[data-testid="backlog-clear-ended"]')).toBeNull();

    await seed([wire('bl_a'), wire('bl_d', { state: 'finished', exitCode: 0, worktree: { path: '/w/app-bl-d', branch: 'bl/d', state: 'kept: uncommitted changes' } })]);
    expect(row('bl_d').textContent).toContain('worktree kept: uncommitted changes');
    click(host!.querySelector('[data-testid="backlog-clear-ended"]'));
    await settle();
    expect(sent('backlog:clear').at(-1)).toMatchObject({ sessionManagerId: 'sm1' });
    await answer('backlog:clear', { removed: 1 });
    expect(host!.querySelector('[data-id="bl_d"]')).toBeNull();
    expect(host!.querySelector('[data-id="bl_a"]')).not.toBeNull();
    expect(host!.querySelector('[data-testid="backlog-clear-ended"]')).toBeNull();
  });

  it('shows the daemon\'s refusal', async () => {
    await seed([wire('bl_a')]);
    await render();
    click(row('bl_a').querySelector('[data-testid="backlog-remove"]'));
    await settle();
    const req = sent('backlog:remove').at(-1)!;
    emit('backlog:remove:error', { correlationId: req.correlationId, error: 'The item is starting' });
    await settle();
    expect(host!.querySelector('[data-testid="backlog-error"]')!.textContent).toContain('The item is starting');
    expect(host!.querySelector('[data-id="bl_a"]')).not.toBeNull();
  });

  it('adds to a project from its section, and from the lens top with a chosen project', async () => {
    await seed([wire('bl_a')]);
    await render();

    click(host!.querySelector('[data-testid="backlog-add-project"]'));
    await settle();
    const prompt = host!.querySelector<HTMLTextAreaElement>('[data-testid="backlog-add-prompt"]')!;
    prompt.value = 'Fix the login bug';
    prompt.dispatchEvent(new Event('input', { bubbles: true }));
    const agent = host!.querySelector<HTMLSelectElement>('[data-testid="backlog-add-agent"]')!;
    await settle();
    [...agent.options].forEach((o) => { o.selected = o.value === 'agy'; });
    agent.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(agent.value).toBe('agy');
    const prio = host!.querySelector<HTMLSelectElement>('[data-testid="backlog-add-priority"]')!;
    prio.value = 'urgent';
    prio.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    click(host!.querySelector('[data-testid="backlog-add-submit"]'));
    await settle();
    expect(sent('backlog:add').at(-1)).toMatchObject({ sessionManagerId: 'sm1', project: APP, prompt: 'Fix the login bug', agent: 'agy', priority: 'urgent' });
    await answer('backlog:add', { item: wire('bl_new', { title: 'Fix the login bug', priority: 'urgent' }) });
    expect(host!.querySelector('[data-testid="backlog-add-form"]')).toBeNull();
    expect(row('bl_new').textContent).toContain('Fix the login bug');

    // The lens top asks for the project: the registry's projects on the host.
    click(host!.querySelector('[data-testid="backlog-add-top"]'));
    await settle();
    expect(host!.querySelector('[data-testid="project-picker-button"]')!.textContent).toContain('Choose a project');
    click(host!.querySelector('[data-testid="project-picker-button"]'));
    await settle();
    expect([...host!.querySelectorAll('[data-testid="project-picker-option"]')].map((o) => o.textContent!.trim())).toEqual(['Acme App', 'Acme Web']);
    click(host!.querySelector(`[data-testid="project-picker-option"][data-project="${WEB}"]`));
    await settle();
    const p2 = host!.querySelector<HTMLTextAreaElement>('[data-testid="backlog-add-prompt"]')!;
    p2.value = 'Ship the landing page';
    p2.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    click(host!.querySelector('[data-testid="backlog-add-submit"]'));
    await settle();
    expect(sent('backlog:add').at(-1)).toMatchObject({ project: WEB, prompt: 'Ship the landing page', agent: 'claude', priority: 'normal' });
    await answer('backlog:add', { item: wire('bl_web', { project: WEB, projectName: 'web' }) });
    expect([...host!.querySelectorAll('[data-testid="backlog-project"]')].map((s) => s.getAttribute('aria-label'))).toContain('Acme Web');
  });

  it('opens as the user last chose: host, project, agent and priority, from the daemon', async () => {
    await seed([wire('bl_a')]);
    backlogStore.stateChanged({ sessionManagerId: 'sm1', choices: {
      projects: [
        { project: APP, agent: 'claude', priority: 'low', at: '2026-12-08T09:00:00Z' },
        { project: WEB, agent: 'agy', priority: 'high', at: '2026-12-08T10:00:00Z' }
      ],
      host: { host: 'local', at: '2026-12-08T10:00:00Z' }
    } });
    await render();
    const value = (id: string) => host!.querySelector<HTMLSelectElement>(`[data-testid="${id}"]`)!.value;
    click(host!.querySelector('[data-testid="backlog-add-top"]'));
    await settle();
    expect(host!.querySelector('[data-testid="project-picker-button"]')!.textContent).toContain('Acme Web');
    expect([value('backlog-add-agent'), value('backlog-add-priority')]).toEqual(['agy', 'high']);
    // Another project brings its own last agent and priority, until the user sets one here.
    const choose = async (key: string) => {
      click(host!.querySelector('[data-testid="project-picker-button"]'));
      await settle();
      click(host!.querySelector(`[data-testid="project-picker-option"][data-project="${key}"]`));
      await settle();
    };
    await choose(APP);
    expect([value('backlog-add-agent'), value('backlog-add-priority')]).toEqual(['claude', 'low']);
    const priority = host!.querySelector<HTMLSelectElement>('[data-testid="backlog-add-priority"]')!;
    [...priority.options].forEach((o) => { o.selected = o.value === 'urgent'; });
    priority.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    await choose(WEB);
    expect([value('backlog-add-agent'), value('backlog-add-priority')]).toEqual(['claude', 'urgent']);
    // A project's own Add takes what was last chosen for that project.
    click(host!.querySelector('[data-testid="backlog-add-project"]'));
    await settle();
    expect([value('backlog-add-agent'), value('backlog-add-priority')]).toEqual(['claude', 'low']);
  });

  it('refuses an empty prompt without asking the daemon', async () => {
    await seed([wire('bl_a')]);
    await render();
    click(host!.querySelector('[data-testid="backlog-add-project"]'));
    await settle();
    click(host!.querySelector('[data-testid="backlog-add-submit"]'));
    await settle();
    expect(sent('backlog:add')).toHaveLength(0);
    expect(host!.querySelector('[data-testid="backlog-add-form"] [role="alert"]')!.textContent).toContain('Write what the agent should do');
  });

  it('badges an imported item with a link back, and says its lease', async () => {
    await seed([wire('bl_wt', {
      state: 'running', activity: 'working', processId: 'p9',
      source: { kind: 'worktrack', ref: 'T1', url: 'https://track.example/ui/t/T1', sourceId: 'src_1' },
      lease: { state: 'held', expiresAt: '2026-12-09T15:00:00Z', note: null }
    })]);
    await render();

    const badge = row('bl_wt').querySelector<HTMLAnchorElement>('[data-testid="backlog-source-badge"]')!;
    expect(badge.textContent).toBe('worktrack T1');
    expect(badge.getAttribute('href')).toBe('https://track.example/ui/t/T1');
    expect(badge.getAttribute('target')).toBe('_blank');
    expect(badge.getAttribute('rel')).toBe('noopener noreferrer');
    expect(row('bl_wt').textContent).toContain('lease held');
  });

  it('lists a host\'s sources and adds and removes one through the daemon', async () => {
    await seed([]);
    await answer('backlog:listSources', {
      sources: [{
        id: 'src_1', kind: 'worktrack', project: APP, projectName: 'app', settings: { workspace: 'alpha' }, agent: 'claude',
        status: { lastPullAt: '2026-12-09T09:00:00Z', ready: 3, queued: 1 }
      }],
      kinds: [{ kind: 'worktrack', settings: [{ name: 'workspace', required: true, help: 'its workspace' }, { name: 'tag', required: false, help: 'tags' }] }]
    });
    await render();

    click(host!.querySelector('[data-testid="backlog-sources-toggle"]'));
    await settle();
    const src = host!.querySelector<HTMLElement>('[data-testid="backlog-source"]')!;
    expect(src.textContent).toContain('worktrack alpha');
    expect(src.querySelector('[data-testid="backlog-source-status"]')!.textContent).toContain('3 ready · 1 queued');

    click(host!.querySelector('[data-testid="backlog-source-add"]'));
    await settle();
    click(host!.querySelector('[data-testid="backlog-source-submit"]'));
    await settle();
    expect(host!.querySelector('[data-testid="backlog-source-form"] .error')!.textContent).toBe('Choose a project.');
    click(host!.querySelector('[data-testid="project-picker-button"]'));
    await settle();
    click(host!.querySelector(`[data-testid="project-picker-option"][data-project="${APP}"]`));
    await settle();
    click(host!.querySelector('[data-testid="backlog-source-submit"]'));
    await settle();
    expect(host!.querySelector('[data-testid="backlog-source-form"] .error')!.textContent).toBe('Fill in workspace.');
    expect(sent('backlog:addSource')).toHaveLength(0);

    const ws = host!.querySelector<HTMLInputElement>('[data-testid="backlog-source-setting-workspace"]')!;
    ws.value = ' beta ';
    ws.dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    click(host!.querySelector('[data-testid="backlog-source-submit"]'));
    await settle();
    expect(sent('backlog:addSource').at(-1)).toMatchObject({ sessionManagerId: 'sm1', project: APP, kind: 'worktrack', settings: { workspace: 'beta' }, agent: 'claude' });
    await answer('backlog:addSource', { source: { id: 'src_2', kind: 'worktrack', project: APP, projectName: 'app', settings: { workspace: 'beta' } } });
    expect(host!.querySelector('[data-testid="backlog-source-form"]')).toBeNull();
    expect(host!.querySelectorAll('[data-testid="backlog-source"]')).toHaveLength(2);

    click(host!.querySelector('[data-testid="backlog-source"][data-id="src_1"] [data-testid="backlog-source-remove"]'));
    await settle();
    expect(confirmStub).toHaveBeenCalled();
    expect(sent('backlog:removeSource').at(-1)).toMatchObject({ sessionManagerId: 'sm1', id: 'src_1' });
    await answer('backlog:removeSource', { id: 'src_1', removed: true });
    expect([...host!.querySelectorAll('[data-testid="backlog-source"]')].map((e) => e.getAttribute('data-id'))).toEqual(['src_2']);
  });
});

describe('the Backlog from the keyboard', () => {
  const onRow = () => (document.activeElement as HTMLElement | null)?.dataset.id ?? null;
  const ask = async (command: string, fromSearch = false) => {
    const said = await askNavView('backlog', command, { fromSearch });
    await settle();
    return said;
  };
  const three = () => seed([
    wire('bl_run', { state: 'running', activity: 'working', processId: 'p9' }),
    wire('bl_q1', { rank: 1024 }), wire('bl_q2', { rank: 2048 }), wire('bl_bad', { project: WEB, projectName: 'web', state: 'failed' })
  ]);

  it('next and previous walk every project\'s items, and stop at the ends', async () => {
    await three();
    await render();
    await ask('next');
    expect(onRow()).toBe('bl_run');
    expect(await ask('prev')).toBe('This is the first item');
    for (const id of ['bl_q1', 'bl_q2', 'bl_bad']) {
      await ask('next');
      expect(onRow()).toBe(id);
    }
    expect(await ask('next')).toBe('This is the last item');
    expect(onRow()).toBe('bl_bad');
    expect(rows().filter((r) => r.tabIndex === 0)).toHaveLength(1);
  });

  it('acts only on a row the user can see selected', async () => {
    await three();
    await render();
    expect(await ask('remove')).toContain('Selected "Task bl_run"');
    expect(confirmStub).not.toHaveBeenCalled();
    expect(sent('backlog:remove')).toEqual([]);
    expect(onRow()).toBe('bl_run');
  });

  it('asks before it removes, and a no keeps the item', async () => {
    await three();
    await render();
    row('bl_q1').focus();
    confirmStub.mockReturnValue(false);
    await ask('remove');
    expect(confirmStub).toHaveBeenCalledTimes(1);
    expect(sent('backlog:remove')).toEqual([]);
  });

  it('moves, retries and pauses the selected item, and says why when it cannot', async () => {
    await three();
    await render();
    row('bl_run').focus();
    expect(await ask('down')).toContain('only a queued item moves');
    expect(await ask('retry')).toContain('nothing to retry');
    row('bl_q1').focus();
    expect(await ask('up')).toContain('cannot move further up');
    expect(await ask('terminal')).toContain('has no terminal');
    await ask('down');
    expect(sent('backlog:reorder').at(-1)).toMatchObject({ id: 'bl_q1' });
    row('bl_bad').focus();
    await ask('retry');
    expect(sent('backlog:retry').at(-1)).toMatchObject({ id: 'bl_bad' });
    expect(await ask('pauseProject')).toContain('still being changed');
    await answer('backlog:retry', { item: wire('bl_bad', { project: WEB, projectName: 'web', state: 'failed' }) });
    row('bl_bad').focus();
    await ask('pauseProject');
    expect(sent('backlog:pause').at(-1)).toMatchObject({ project: WEB });
  });

  it('a command picked in Go to acts on the row the list had selected; one from another place does not', async () => {
    await three();
    await render();
    const dialog = document.createElement('div');
    dialog.setAttribute('role', 'dialog');
    dialog.innerHTML = '<input />';
    const elsewhere = document.createElement('input');
    document.body.append(dialog, elsewhere);
    try {
      row('bl_q1').focus();
      dialog.querySelector('input')!.focus();
      await ask('down', true);
      expect(sent('backlog:reorder')).toHaveLength(1);

      row('bl_q2').focus();
      elsewhere.focus();
      expect(await ask('up', true)).toContain('Selected');
      expect(sent('backlog:reorder')).toHaveLength(1);
    } finally {
      dialog.remove();
      elsewhere.remove();
    }
  });

  it('keeps the keyboard on the list when the selected item goes', async () => {
    await three();
    await render();
    row('bl_q1').focus();
    await seed([wire('bl_q2', { rank: 2048 }), wire('bl_q3', { rank: 4096 })]);
    await settle();
    expect(onRow()).toBe('bl_q2');
  });

  it('arrows move between rows, and leave a row\'s own controls alone', async () => {
    await three();
    await render();
    row('bl_q1').focus();
    const press = (el: Element, key: string) => el.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    press(row('bl_q1'), 'ArrowDown');
    await settle();
    expect(onRow()).toBe('bl_q2');
    const control = row('bl_q2').querySelector<HTMLElement>('button, select')!;
    control.focus();
    press(control, 'ArrowUp');
    await settle();
    expect(document.activeElement).toBe(control);
  });

  it('an empty backlog still takes the keyboard, so Esc can leave it', async () => {
    await render();
    for (const command of ['open', 'next', 'prev', 'remove', 'pauseHost', 'add']) {
      expect(await ask(command)).toBe('Nothing in the backlog');
      expect(host!.contains(document.activeElement)).toBe(true);
    }
  });
});
