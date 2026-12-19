// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Configured hosts in "Not open here": one that is connected, by whatever name, is never called not
// connected; the rest are one line each under one heading, below the user's own desktops.
//
// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const w = vi.hoisted(() => ({
  managers: new Map<string, unknown>(),
  states: new Map<string, { state: string }>(),
  desktops: [] as unknown[],
  acts: [] as unknown[][]
}));
// The backend's answers: the alias and the address are one login, with a key each.
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, p: { uris?: string[] }) => {
    if (type === 'desktop:list') return { ok: true, value: { status: 'ok', desktops: w.desktops } };
    if (type !== 'connection:resolve') return { ok: false, error: { code: 'timeout', message: type } };
    return { ok: true, value: { hosts: (p.uris ?? []).map((uri) => {
      const host = uri.replace('workspace://', '').replace(/^me@/, '').replace(/:22$/, '');
      const address = host === 'buildhost3' ? '10.0.0.3' : host;
      return { uri, connectionKey: `me@${host}:22`, endpoints: [`me@${address}:22`] };
    }) } };
  }
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: {
  desktops: [], detachedDesktops: [{ id: 'mine', name: 'mine', detachedAt: '2026-12-14T00:00:00Z', processCount: 1 }]
} }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers: w.managers } }));
vi.mock('$lib/stores/connection.svelte', () => ({
  connectionStore: { connectionStates: w.states, getConnectionState: (k: string) => w.states.get(k) }
}));
vi.mock('$lib/utils/connection-summary', async () => ({
  hostLabelOf: (await import('$lib/utils/host-name')).hostLabelOf,
  hostReconnect: () => ({ view: () => undefined }),
  performHostAct: (...a: unknown[]) => w.acts.push(a)
}));

import { mount, unmount, flushSync } from 'svelte';
import NotOpenSection from './NotOpenSection.svelte';
import { pinnedHosts } from '$lib/stores/pinned-hosts.svelte';
import { hostDesktopsStore, knownConnections } from '$lib/stores/host-desktops.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function connect(name: string) {
  w.managers.set(name, { connectionKind: 'ssh', connectionUri: `workspace://me@${name}`, connectionKey: `me@${name}:22`, state: 'connected' });
}

beforeEach(() => {
  w.managers.clear();
  w.states.clear();
  w.desktops = [];
  w.acts = [];
  hostDesktopsStore.reset();
  pinnedHosts.reset();
  pinnedHosts.connections(() => knownConnections(w.managers.values() as never, w.states));
  pinnedHosts.register('inv', () => [
    { uri: 'workspace://buildhost3', label: 'buildhost3' }, { uri: 'workspace://basebox', label: 'basebox' }
  ]);
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function render(): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(NotOpenSection, { target: host, props: { collapsed: false } });
  for (let i = 0; i < 6; i++) { await new Promise((r) => setTimeout(r, 0)); flushSync(); }
  return host;
}

const away = (el: HTMLElement) => {
  const header = el.querySelector<HTMLButtonElement>('.away-header');
  if (header?.getAttribute('aria-expanded') === 'false') { header.click(); flushSync(); }
  return [...el.querySelectorAll('[data-testid="host-away"] .away-name')].map((n) => n.textContent);
};

describe('NotOpenSection: configured hosts', () => {
  it('lists what is not connected under one closed heading, after Closed here, with Connect', async () => {
    const el = await render();
    expect(el.querySelectorAll('[data-testid="not-open-host"]')).toHaveLength(0);
    expect(el.querySelectorAll('[data-testid="host-away"]')).toHaveLength(0);
    expect(el.querySelector('.away-header')?.textContent).toContain('Hosts not connected');
    expect(away(el)).toEqual(['buildhost3', 'basebox']);
    const sections = [...el.querySelectorAll('.detached-header, .away-header')].map((n) => n.className.split(' ')[0]);
    expect(sections).toEqual(['detached-header', 'away-header']);
    el.querySelector<HTMLButtonElement>('[aria-label="Connect buildhost3"]')!.click();
    expect(w.acts).toEqual([['connect', 'me@buildhost3:22', { label: 'buildhost3' }]]);
  });

  it.each(['10.0.0.3', 'buildhost3'])('takes no space for one connected as %s with nothing to offer', async (reachedAs) => {
    connect(reachedAs);
    const el = await render();
    expect(el.querySelectorAll('[data-testid="not-open-host"]')).toHaveLength(0);
    expect(away(el)).toEqual(['basebox']);
  });

  it('shows the desktops of one connected at its address once, under the name the user knows', async () => {
    connect('10.0.0.3');
    w.desktops = [{ id: 'd1', name: 'nightly', processes: [], detachedAt: '2026-12-14T00:00:00Z' }];
    const el = await render();
    expect([...el.querySelectorAll('.host-header-name')].map((n) => n.textContent)).toEqual(['On buildhost3']);
    expect(el.querySelector('.host-title')?.textContent).toBe('nightly');
    expect(el.textContent).not.toContain('not connected ·');
    expect(away(el)).toEqual(['basebox']);
  });
});
