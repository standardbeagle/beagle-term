// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL bar; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  older: new Map<string, { reason: string }>(),
  replacements: new Map<string, Record<string, unknown>>(),
  replaceAll: vi.fn(),
  ask: vi.fn(),
  cancel: vi.fn(),
  dismissOlder: vi.fn(),
  dismissFailure: vi.fn(),
  alerts: new Map<string, Record<string, unknown>>()
}));

vi.mock('$lib/stores/connection.svelte', () => ({
  connectionStore: {
    get olderServers() { return h.older; },
    get replacements() { return h.replacements; },
    getOlderServer: (k: string) => h.older.get(k),
    replaceOlderServers: (...a: unknown[]) => h.replaceAll(...a),
    dismissOlderServer: (...a: unknown[]) => h.dismissOlder(...a),
    dismissReplaceFailure: (...a: unknown[]) => h.dismissFailure(...a),
    cancelPendingReplace: (...a: unknown[]) => h.cancel(...a)
  },
  describeOlderServer: (key: string) => `${key} is running an older session server`
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string) => k }));
vi.mock('$lib/stores/shutdown-alerts.svelte', () => ({ shutdownAlerts: { get: (k: string) => h.alerts.get(k) } }));
vi.mock('$lib/stores/replace-choice.svelte', () => ({
  replaceChoice: { checking: false, ask: (...a: unknown[]) => h.ask(...a) }
}));

import { mount, unmount } from 'svelte';
import ReplaceServersBar from './ReplaceServersBar.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ReplaceServersBar, { target: host, props: {} });
  return host;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  mounted = null;
  host = null;
  h.older.clear();
  h.replacements.clear();
  h.replaceAll.mockClear();
  h.ask.mockClear();
  h.cancel.mockClear();
  h.alerts.clear();
});

describe('ReplaceServersBar', () => {
  it('renders nothing when no host is on an older server', () => {
    const el = render();
    expect(el.querySelector('[data-testid="replace-servers-bar"]')).toBeNull();
  });

  it('offers Replace all for every older host, with an explaining label, and asks first (the shared choice)', () => {
    h.older.set('buildhost2', { reason: 'unanswered' });
    h.older.set('buildhost3', { reason: 'unanswered' });
    const el = render();
    const button = el.querySelector<HTMLButtonElement>('[data-testid="replace-servers-primary"]')!;
    expect(button.textContent).toBe('Replace all (2)');
    expect(button.title).toContain('Brings the session server on buildhost2 and buildhost3');
    expect(button.getAttribute('aria-label')).toContain('Replace all (2)');
    expect(button.title).toContain('shows what keeps running and what would stop');
    button.click();
    // Never a replace straight from the bar: the choice shows what each host would stop.
    expect(h.ask).toHaveBeenCalledWith(['buildhost2', 'buildhost3']);
    expect(h.replaceAll).not.toHaveBeenCalled();
  });

  it('lists a host waiting for idle with Keep older server, which cancels the replace', () => {
    h.replacements.set('hub', { key: 'hub', phase: 'waiting', seenDown: false, startedAt: 0 });
    const el = render();
    expect(el.textContent).toContain('hub will be replaced once its terminals are idle');
    const primary = el.querySelector<HTMLButtonElement>('[data-testid="replace-servers-primary"]')!;
    expect(primary.textContent).toBe('Keep older server');
    el.querySelector<HTMLButtonElement>('[data-testid="replace-servers-waiting"] button')!.click();
    expect(h.cancel).toHaveBeenCalledWith('hub');
  });

  it('shows progress, disabled, while replaces run', () => {
    h.replacements.set('a', { key: 'a', phase: 'done', seenDown: true, startedAt: 0 });
    h.replacements.set('b', { key: 'b', phase: 'running', seenDown: true, startedAt: 0 });
    const el = render();
    const button = el.querySelector<HTMLButtonElement>('[data-testid="replace-servers-primary"]')!;
    expect(button.textContent).toBe('Replacing 1/2…');
    expect(button.disabled).toBe(true);
  });

  it('keeps a failed host listed with its own Retry', () => {
    h.replacements.set('b', { key: 'b', phase: 'failed', error: 'no room', seenDown: true, startedAt: 0 });
    const el = render();
    const row = el.querySelector('[data-testid="replace-servers-failed"]')!;
    expect(row.textContent).toContain('no room');
    row.querySelector('button')!.click();
    expect(h.ask).toHaveBeenCalledWith(['b']);
  });

  // One owner per host: while its daemon holds a replace plan, the shutdown alert is the host's banner.
  it('says nothing about a host whose daemon holds a replace plan — not its offer, not its waiting line', () => {
    h.older.set('buildhost3', { reason: 'unanswered' });
    h.replacements.set('buildhost3', { key: 'buildhost3', phase: 'waiting', seenDown: false, startedAt: 0 });
    h.alerts.set('buildhost3', { action: 'replace', state: 'pending', untilIdle: true });
    const el = render();
    expect(el.querySelector('[data-testid="replace-servers-bar"]')).toBeNull();
  });

  it('speaks for the host again once its plan has ended', () => {
    h.replacements.set('buildhost3', { key: 'buildhost3', phase: 'waiting', seenDown: false, startedAt: 0 });
    const el = render();
    expect(el.textContent).toContain('buildhost3 will be replaced once its terminals are idle');
  });

  it('still shows a failed replace beside a plan, with its own Retry', () => {
    h.replacements.set('b', { key: 'b', phase: 'failed', error: 'no room', seenDown: true, startedAt: 0 });
    h.alerts.set('b', { action: 'replace', state: 'proceeding' });
    const el = render();
    expect(el.querySelector('[data-testid="replace-servers-failed"]')).not.toBeNull();
  });
});
