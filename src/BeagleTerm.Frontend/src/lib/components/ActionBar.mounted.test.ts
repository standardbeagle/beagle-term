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
  bootstrapFailed: false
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
    replaceOlderServers: vi.fn(),
    dismissOlderServer: vi.fn(),
    dismissReplaceFailure: vi.fn(),
    cancelPendingReplace: vi.fn()
  },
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
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string) => k }));
vi.mock('$lib/utils/client-diagnostics', () => ({ recordDiagnostic: vi.fn() }));

import { mount, unmount, flushSync } from 'svelte';
import ActionBar from './ActionBar.svelte';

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
});

describe('ActionBar', () => {
  it('holds nothing when nothing waits on the user', () => {
    const bar = render().querySelector('[data-testid="action-bar"]')!;
    expect(bar).not.toBeNull();
    expect(bar.querySelector('*')).toBeNull();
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
