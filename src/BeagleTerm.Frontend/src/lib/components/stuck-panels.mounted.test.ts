// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL panels; force Svelte's client build (see file-editor.test.ts).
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
  discardQueued: () => {}
}));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    sessionManagers: new Map([['sm-1', { state: 'connected', connectionKind: 'ssh', hostLabel: 'box' }]]),
    getSessionManager: () => ({ hostLabel: 'box' })
  }
}));
vi.mock('$lib/stores/connection.svelte', () => ({ remoteConnectionKey: () => 'u@box:22' }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { activeDesktopId: 'd1' } }));
vi.mock('$lib/stores/plugins.svelte', () => ({ pluginRegistry: { enablePlugin: vi.fn(), disablePlugin: vi.fn() } }));

import { mount, unmount, tick } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import AttachSessionDialog from './AttachSessionDialog.svelte';
import PluginsPanel from './PluginsPanel.svelte';
import WorkOutputPanel from './WorkOutputPanel.svelte';
import { backgroundJobs } from '$lib/stores/background-jobs.svelte';
import ConnectionDoctor from './ConnectionDoctor.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sentOf(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

beforeEach(() => vi.useFakeTimers());

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockReset();
  vi.useRealTimers();
});

// Every one of these waited on a reply with no deadline: a backend that did not answer left the
// panel on its "Loading..." for as long as it stayed open.
describe('a panel waiting on a reply that never comes ends in an error with a retry', () => {
  it('attach dialog: listing a host\'s sessions', async () => {
    const el = render(AttachSessionDialog, { onClose: vi.fn() });
    await settle();
    (el.querySelector('.item-btn') as HTMLButtonElement).click();
    await settle();
    expect(el.textContent).toContain('Fetching sessions');
    expect(sentOf('connection:listSessions')[0]).toMatchObject({ connectionKey: 'u@box:22' });
    expect(typeof sentOf('connection:listSessions')[0].correlationId).toBe('string');

    vi.advanceTimersByTime(30_000);
    await settle();
    expect(el.textContent).not.toContain('Fetching sessions');
    expect(el.textContent).toContain('did not answer');

    (el.querySelector('[data-testid="attach-list-retry"]') as HTMLButtonElement).click();
    await settle();
    expect(sentOf('connection:listSessions')).toHaveLength(2);
    deliver('connection:sessions', { connectionKey: 'u@box:22', sessions: [] });
    await settle();
    expect(el.textContent).toContain('No sessions available');
  });

  it('plugins panel: the plugin list', async () => {
    const el = render(PluginsPanel, { onClose: vi.fn() });
    await settle();
    expect(el.textContent).toContain('Loading plugins');

    vi.advanceTimersByTime(20_000);
    await settle();
    expect(el.querySelector('[data-testid="plugins-load-error"]')).toBeTruthy();

    (el.querySelector('[data-testid="plugins-load-error"] button') as HTMLButtonElement).click();
    await settle();
    expect(sentOf('plugins:refresh')).toHaveLength(1);
  });

  it('background work: a job\'s output', async () => {
    const release = backgroundJobs.start();
    deliver('job:list', { sessionManagerId: 'sm-1', jobs: [{ id: 1, instanceId: 'bg-1', name: 'Job1', state: 'Running', hasMoreData: false }] });
    render(WorkOutputPanel, {
      entry: {
        source: 'job', job: { instanceId: 'bg-1' },
        item: {
          id: 'job:bg-1', source: 'job', ref: 'bg-1', commandLine: 'sleep 99', name: null, project: null, host: null,
          kind: 'job', view: 'icon', commandKey: 'sleep', running: true, needsUser: false, failed: false, seen: false,
          state: 'working', ended: null, startedAt: Date.now(), endedAt: null, agent: null
        }
      },
      dock: () => undefined, onStop: vi.fn(), onRemove: vi.fn(), onClose: vi.fn()
    });
    await settle();
    // Portalled to the body: it stands over the work area.
    const panel = document.querySelector('[data-testid="work-output"]') as HTMLElement;
    expect(panel).toBeTruthy();
    expect(panel.textContent).toContain('Reading the output');

    vi.advanceTimersByTime(20_000);
    await settle();
    expect(panel.querySelector('[data-testid="background-output-error"]')).toBeTruthy();

    (panel.querySelector('[data-testid="work-output-refresh"]') as HTMLButtonElement).click(); // ↻ refresh
    await settle();
    const { correlationId } = sentOf('getJobOutput')[1];
    deliver('job:output', { instanceId: 'bg-1', correlationId, output: [], errors: [], warnings: [], hasMoreData: false, droppedCount: 0 });
    await settle();
    expect(panel.querySelector('[data-testid="background-output-error"]')).toBeNull();
    expect(panel.textContent).toContain('No output yet');
    release();
  });

  it('connection doctor: a run that stops reporting, while checks keep it alive', async () => {
    const el = render(ConnectionDoctor, { host: 'box', onClose: vi.fn() });
    await settle();
    expect(el.textContent).toContain('Running diagnostics');

    // A check restarts the budget: just short of it, then a check, then short again — still running.
    vi.advanceTimersByTime(25_000);
    deliver('workspace:doctor:check', { host: 'box', stage: 'ssh', status: 'ok', message: 'reachable' });
    await settle();
    vi.advanceTimersByTime(25_000);
    await settle();
    expect(el.textContent).toContain('Running diagnostics');

    vi.advanceTimersByTime(10_000);
    await settle();
    expect(el.textContent).not.toContain('Running diagnostics');
    expect(el.textContent).toContain('stopped reporting');
    expect(el.textContent).toContain('Run Again');
  });

  it('connection doctor: a fix that never reports back gives its buttons back', async () => {
    const el = render(ConnectionDoctor, { host: 'box', onClose: vi.fn() });
    await settle();
    deliver('workspace:doctor:check', { host: 'box', stage: 'daemon', status: 'error', message: 'down', fix: 'Restart it', fixAction: 'restart-daemon' });
    deliver('workspace:doctor:done', { host: 'box' });
    await settle();
    (el.querySelector('.fix-btn') as HTMLButtonElement).click();
    await settle();
    expect(el.textContent).toContain('Fixing...');

    vi.advanceTimersByTime(30_000);
    await settle();
    expect(el.textContent).not.toContain('Fixing...');
    expect((el.querySelector('.fix-btn') as HTMLButtonElement).disabled).toBe(false);
    expect(el.textContent).toContain('did not report back');
  });
});

it('connection doctor: a test of another host, asked for while the panel is open, starts afresh on that host', async () => {
  const shown = new SvelteMap([['host', 'box']]);
  const el = render(ConnectionDoctor, { get host() { return shown.get('host')!; }, onClose: vi.fn() });
  await settle();
  deliver('workspace:doctor:check', { host: 'box', stage: 'daemon', status: 'error', message: 'box is down', fix: 'Restart it', fixAction: 'restart-daemon' });
  await settle();

  shown.set('host', 'other');
  await settle();
  expect(sentOf('workspace:doctor').map((p) => p.host)).toEqual(['box', 'other']);
  expect(el.textContent).not.toContain('box is down');
  expect(el.querySelector('.fix-btn')).toBeNull();

  deliver('workspace:doctor:check', { host: 'box', stage: 'ssh', status: 'ok', message: 'late from box' });
  deliver('workspace:doctor:check', { host: 'other', stage: 'reach', status: 'ok', message: 'other answers' });
  await settle();
  expect(el.textContent).toContain('other answers');
  expect(el.textContent).not.toContain('late from box');
});
