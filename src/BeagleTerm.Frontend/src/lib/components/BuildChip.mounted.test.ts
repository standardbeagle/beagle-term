// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  update: { phase: 'idle', currentVersion: '1.4.1' } as Record<string, unknown>,
  reply: null as unknown,
  requests: [] as Array<{ method: string; payload: unknown }>,
  download: vi.fn(),
  apply: vi.fn(),
  check: vi.fn()
}));
vi.mock('$lib/stores/update.svelte', () => ({
  updateStore: {
    get state() { return h.update; },
    check: h.check,
    download: h.download,
    apply: h.apply
  }
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: vi.fn(async (method: string, payload: unknown) => {
    h.requests.push({ method, payload });
    return method === 'build:status' ? { ok: true, value: h.reply } : { ok: true, value: {} };
  })
}));
vi.mock('$lib/stores/messages', () => ({
  onConnectionChange: () => () => {},
  getConnectionStatus: () => 'connected'
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import BuildChip from './BuildChip.svelte';
import { buildStatusStore } from '$lib/stores/build-status.svelte';

const reply = {
  app: { version: '1.4.1', commit: '217f0a234d0605d085356f5441935bf10192a721', shortCommit: '217f0a2', commitDate: '2026-12-13T09:00:00Z' },
  daemon: { version: '1.4.1', commit: '217f0a234d0605d085356f5441935bf10192a721', shortCommit: '217f0a2', commitDate: null },
  deploy: {
    source: 'github:standardbeagle/beagle-term', updatedAt: new Date().toISOString(), stale: false,
    deployedCommit: '217f0a2', deployedAt: null, describesRunning: true, summary: null,
    changes: [{ number: 290, title: 'perf(e2e): build only what runs', url: 'https://github.com/x/y/pull/290' }],
    pending: [{ number: 305, title: 'fix: WSL-hang spec', url: 'https://github.com/x/y/pull/305', state: 'waiting-ci', reason: 'Waiting for Windows CI (24 queued)' }]
  },
  deployError: null
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(BuildChip, { target: host }) as Record<string, unknown>;
  flushSync();
  await new Promise((r) => setTimeout(r, 0));
  flushSync();
  await tick();
  return host.querySelector('[data-testid="build-chip"]') as HTMLButtonElement;
}
const panel = () => document.querySelector('[data-testid="build-panel"]') as HTMLElement | null;

beforeEach(() => {
  h.update = { phase: 'idle', currentVersion: '1.4.1', lastCheckedAt: '2026-12-13T10:00:00Z' };
  h.reply = reply;
  h.requests = [];
  h.download.mockClear(); h.apply.mockClear(); h.check.mockClear();
  buildStatusStore.reset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  buildStatusStore.reset();
});

describe('BuildChip', () => {
  it('asks the daemon when it mounts and shows the short commit and what waits, in the accent', async () => {
    const chip = await render();
    expect(h.requests.some((r) => r.method === 'build:status')).toBe(true);
    expect(chip.textContent?.trim()).toBe('217f0a2 · 1 waiting');
    expect(chip.classList.contains('accent')).toBe(true);
  });

  it('is plain when nothing waits, and posts nothing', async () => {
    h.reply = { ...reply, deploy: null };
    const chip = await render();
    expect(chip.textContent?.trim()).toBe('217f0a2');
    expect(chip.classList.contains('accent')).toBe(false);
    expect(document.querySelector('[role="alert"]')).toBeNull();
  });

  it('opens a panel with the running build, the update state, what waits and why, and what this build added', async () => {
    const chip = await render();
    chip.click(); flushSync(); await tick();
    const p = panel()!;
    expect(p).not.toBeNull();
    expect(p.querySelector('[data-testid="build-running"]')?.textContent).toContain('217f0a2');
    expect(p.querySelector('[data-testid="build-update"]')?.textContent).toContain('Up to date');
    expect(p.querySelector('[data-testid="build-pending"]')?.textContent).toContain('#305 fix: WSL-hang spec');
    expect(p.querySelector('[data-testid="build-pending-reason"]')?.textContent).toBe('Waiting for Windows CI (24 queued)');
    expect(p.querySelector('[data-testid="build-new"]')?.textContent).toContain('#290');

    (p.querySelector('[data-testid="build-pending"] .link') as HTMLButtonElement).click();
    expect(h.requests).toContainEqual({ method: 'browser:openExternal', payload: { url: 'https://github.com/x/y/pull/305' } });

    p.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    flushSync(); await tick();
    expect(panel()).toBeNull();
  });

  it('shows a development build as one, with no update to act on', async () => {
    h.reply = { ...reply, app: { ...reply.app, commitDate: new Date().toISOString(), channel: 'development' } };
    h.update = { phase: 'disabled', currentVersion: '1.4.1' };
    const chip = await render();
    chip.click(); flushSync(); await tick();
    expect(panel()!.querySelector('[data-testid="build-channel"]')?.textContent).toMatch(/^Development build, today /);
    expect(panel()!.querySelector('[data-testid="build-update"]')?.textContent).toContain('Follows development by itself');
    expect(panel()!.querySelector('[data-testid="build-update"] .act')).toBeNull();
  });

  it('does not list another build\'s changes as this one\'s', async () => {
    h.reply = { ...reply, deploy: { ...reply.deploy, describesRunning: false, deployedCommit: 'ea1e9f3ca8b6' } };
    const chip = await render();
    chip.click(); flushSync(); await tick();
    expect(panel()!.querySelector('[data-testid="build-new"]')).toBeNull();
    expect(panel()!.querySelector('[data-testid="build-mismatch"]')?.textContent).toContain('ea1e9f3');
  });

  it('restarts to update at once when nothing ends by it', async () => {
    h.update = { phase: 'ready', currentVersion: '1.4.1', availableVersion: '1.5.0' };
    const chip = await render();
    chip.click(); flushSync(); await tick();
    (panel()!.querySelector('[data-testid="build-update"] .act') as HTMLButtonElement).click(); flushSync();
    expect(h.apply).toHaveBeenCalledOnce();
  });

  it('offers the update act of the moment; a restart that ends local sessions takes two clicks', async () => {
    h.update = { phase: 'ready', currentVersion: '1.4.1', availableVersion: '1.5.0', endsSessions: true };
    const chip = await render();
    expect(chip.textContent?.trim()).toBe('217f0a2 · restart to update');
    chip.click(); flushSync(); await tick();
    const act = panel()!.querySelector('[data-testid="build-update"] .act') as HTMLButtonElement;
    act.click(); flushSync();
    expect(h.apply).not.toHaveBeenCalled();
    act.click(); flushSync();
    expect(h.apply).toHaveBeenCalledOnce();
  });

  it('says when the deploy status could not be read, in its own words', async () => {
    h.reply = { ...reply, deploy: null, deployError: 'daemon-unavailable' };
    const chip = await render();
    chip.click(); flushSync(); await tick();
    expect(panel()!.querySelector('[data-testid="build-deploy-error"]')?.textContent).toContain('session server did not answer');
  });
});
