// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL bar and its rows; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  holder: null as Record<string, unknown> | null,
  alerts: [] as Array<Record<string, unknown>>,
  older: new Map<string, Record<string, unknown>>(),
  replacements: new Map<string, Record<string, unknown>>(),
  bootstrapFailed: false,
  local: undefined as { state: string; error?: string } | undefined,
  request: vi.fn(async (type: string): Promise<unknown> => ({ ok: true, value: type === 'connection:restartLocalServer' ? h.restart : { triggered: true } })),
  restart: { restarted: true } as { restarted: boolean; message?: string },
  handlers: new Map<string, (p: unknown) => void>()
}));

vi.mock('$lib/stores/local-holder.svelte', () => ({
  localHolder: { get holder() { return h.holder; }, stopping: false, error: null, stopAndStartFresh: vi.fn() },
  describeLocalHolder: () => 'An elevated session server holds this computer'
}));
vi.mock('$lib/stores/shutdown-alerts.svelte', () => ({
  shutdownAlerts: { get alerts() { return h.alerts; }, get: () => undefined, choose: vi.fn() }
}));
vi.mock('$lib/stores/connection.svelte', () => ({
  connectionStore: {
    get olderServers() { return h.older; },
    get replacements() { return h.replacements; },
    getOlderServer: (k: string) => h.older.get(k),
    getConnectionState: (k: string) => (k === 'local' ? h.local : undefined),
    replaceOlderServers: vi.fn(),
    dismissOlderServer: vi.fn(),
    dismissReplaceFailure: vi.fn(),
    cancelPendingReplace: vi.fn(),
    reconnect: (connectionKey: string) => (h.request as (...a: unknown[]) => unknown)('connection:reconnect', { connectionKey })
  },
  LOCAL_CONNECTION_KEY: 'local',
  describeOlderServer: (key: string) => `${key} is running an older session server`
}));
vi.mock('$lib/stores/replace-choice.svelte', () => ({ replaceChoice: { checking: false, ask: vi.fn() } }));
vi.mock('$lib/stores/restore-status.svelte', () => ({
  restoreStatus: {
    get isBootstrapFailed() { return h.bootstrapFailed; },
    verifyFailures: [], error: null, phase: 'idle', attempt: 0,
    retry: vi.fn(), retryVerify: vi.fn(), dismissVerifyFailure: vi.fn()
  }
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: h.request }));
vi.mock('$lib/stores/messages', () => ({
  on: (type: string, fn: (p: unknown) => void) => { h.handlers.set(type, fn); return () => h.handlers.delete(type); },
  onConnectionChange: () => () => {}, send: vi.fn(), discardQueued: vi.fn(), getConnectionStatus: () => 'connected'
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string) => k }));
vi.mock('$lib/utils/client-diagnostics', () => ({ recordDiagnostic: vi.fn() }));

import { mount, unmount, flushSync } from 'svelte';
import ActionBar from './ActionBar.svelte';
import { localServer } from '$lib/stores/local-server.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ActionBar, { target: host, props: {} });
  flushSync();
  return host;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  mounted = null;
  host = null;
  h.holder = null;
  h.alerts = [];
  h.older.clear();
  h.replacements.clear();
  h.bootstrapFailed = false;
  h.local = undefined;
  h.request.mockClear();
  vi.useRealTimers();
});

describe('ActionBar', () => {
  it('holds nothing when nothing waits on the user', () => {
    const bar = render().querySelector('[data-testid="action-bar"]')!;
    expect(bar).not.toBeNull();
    expect(bar.querySelector('*')).toBeNull();
  });

  it('says nothing about a background process that comes straight back, and explains one that does not', () => {
    vi.useFakeTimers();
    h.local = { state: 'reconnecting' };
    const bar = render();
    expect(bar.querySelector('[data-testid="local-server-bar"]')).toBeNull();
    vi.advanceTimersByTime(3_900);
    flushSync();
    expect(bar.querySelector('[data-testid="local-server-bar"]')).toBeNull();
    vi.advanceTimersByTime(200);
    flushSync();
    const row = bar.querySelector('[data-testid="local-server-bar"]')!;
    expect(row.getAttribute('role')).toBe('status');
    expect(row.querySelector('button')).toBeNull();
  });

  it('offers to start a background process that was left stopped, and says why it was', () => {
    h.local = { state: 'failed', error: "BeagleTerm's background process stopped 5 times in 3 minutes" };
    const row = render().querySelector('[data-testid="local-server-bar"]')!;
    expect(row.getAttribute('role')).toBe('alert');
    expect(row.textContent).toContain('stopped 5 times');
    (row.querySelector('[data-testid="local-server-start"]') as HTMLButtonElement).click();
    expect(h.request).toHaveBeenCalledWith('connection:reconnect', { connectionKey: 'local' });
  });

  it('says a background process is not answering, what a restart costs, and restarts only when pressed', async () => {
    const stop = localServer.initialize();
    const bar = render();
    await vi.waitFor(() => expect(h.request).toHaveBeenCalledWith('connection:getLocalServer', {}));
    await new Promise((r) => setTimeout(r, 0)); // its answer is in
    h.request.mockClear();
    h.handlers.get('connection:localServer')!({ notAnswering: true, keepsTerminals: true });
    flushSync();
    const row = () => bar.querySelector('[data-testid="local-server-bar"]');
    expect(row()!.getAttribute('role')).toBe('alert');
    expect(row()!.textContent).toContain("isn't answering");
    expect(row()!.textContent).toContain('keep running if you restart it');
    expect(row()!.textContent).toContain('PowerShell tabs lose their variables');
    expect(h.request).not.toHaveBeenCalled();

    h.restart = { restarted: false, message: 'BeagleTerm could not end it.' };
    (row()!.querySelector('[data-testid="local-server-restart"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(row()!.querySelector('[data-testid="local-server-error"]')?.textContent).toContain('could not end it'));
    expect(h.request).toHaveBeenCalledWith('connection:restartLocalServer', {});

    h.handlers.get('connection:localServer')!({ notAnswering: false });
    flushSync();
    expect(row()).toBeNull();
    stop();
  });

  it('says how long a background process has been starting, and offers another only after a while, only when pressed', async () => {
    const stop = localServer.initialize();
    const bar = render();
    await vi.waitFor(() => expect(h.request).toHaveBeenCalledWith('connection:getLocalServer', {}));
    await new Promise((r) => setTimeout(r, 0)); // its answer is in
    h.request.mockClear();
    const say = (startingMs: number | null) => {
      h.handlers.get('connection:localServer')!({ startingMs, keepsTerminals: true });
      flushSync();
    };
    const row = () => bar.querySelector('[data-testid="local-server-bar"]');
    const button = () => row()?.querySelector<HTMLButtonElement>('[data-testid="local-server-restart"]');
    say(1_000);
    expect(row()).toBeNull();
    // Past the attempts the window makes: it is still starting, so this is said and not "did not start".
    h.local = { state: 'failed', error: 'x' };
    say(20_000);
    expect(row()!.textContent).toContain('20 s so far');
    expect(row()!.textContent).toContain('keep running');
    expect(button()).toBeNull();
    say(65_000);
    expect(row()!.textContent).toContain('1 min 5 s');
    expect(row()!.textContent).toContain('ends only the process that is starting. Programs in your terminals keep running');
    expect(h.request).not.toHaveBeenCalled();

    h.restart = { restarted: false, message: 'BeagleTerm could not end it.' };
    button()!.click();
    await vi.waitFor(() => expect(row()!.querySelector('[data-testid="local-server-error"]')?.textContent).toContain('could not end it'));
    expect(h.request).toHaveBeenCalledWith('connection:restartLocalServer', {});
    say(null);
    stop();
  });

  it('says at once what keeps the background process from starting, and offers another try only when none is waiting', async () => {
    const stop = localServer.initialize();
    const bar = render();
    await vi.waitFor(() => expect(h.request).toHaveBeenCalledWith('connection:getLocalServer', {}));
    await new Promise((r) => setTimeout(r, 0)); // its answer is in
    h.request.mockClear();
    const say = (p: object) => { h.handlers.get('connection:localServer')!(p); flushSync(); };
    const row = () => bar.querySelector('[data-testid="local-server-bar"]');
    h.local = { state: 'failed', error: 'x' };
    say({ startingMs: 100, keepsTerminals: true, problem: 'Close that program.' });
    expect(row()!.getAttribute('role')).toBe('alert');
    expect(row()!.textContent).toContain('Close that program.');
    expect(row()!.textContent).toContain('goes on by itself');
    expect(row()!.textContent).toContain('keep running');
    expect(row()!.querySelector('button')).toBeNull();

    say({ startingMs: null, problem: 'Close that program.' });
    expect(row()!.textContent).not.toContain('goes on by itself');
    (row()!.querySelector('[data-testid="local-server-start"]') as HTMLButtonElement).click();
    expect(h.request).toHaveBeenCalledWith('connection:reconnect', { connectionKey: 'local' });

    h.local = undefined;
    say({ startingMs: null, problem: null });
    expect(row()).toBeNull();
    stop();
  });

  it('is one region with every row in it, most urgent first', () => {
    h.holder = { pid: 1 };
    h.older.set('devbox', { reason: 'unanswered', localVersion: 'b', remoteVersion: 'a' });
    h.alerts = [{
      hostKey: 'buildhost', sessionId: 'sm-1', id: 'sd-1', action: 'replace', reason: 'newer build', requestedBy: 'window',
      state: 'pending', whenIdle: false, deadlineAt: Date.now() + 24_000, working: 0, busy: null, error: null, terminals: []
    }];
    h.bootstrapFailed = true;
    const root = render();
    expect(root.querySelectorAll('[data-testid="action-bar"]')).toHaveLength(1);
    const bar = root.querySelector('[data-testid="action-bar"]')!;
    expect(bar.getAttribute('aria-label')).toBe('Needs your action');
    const rows = [...bar.children].map((el) => el.getAttribute('data-testid') ?? el.className);
    const at = (needle: string) => rows.findIndex((r) => r.includes(needle));
    expect(at('local-holder-bar')).toBe(0);
    expect(at('shutdown')).toBeGreaterThan(at('local-holder-bar'));
    expect(at('replace')).toBeGreaterThan(at('shutdown'));
    expect(at('restore-failed')).toBeGreaterThan(at('replace'));
  });
});
