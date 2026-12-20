// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Re-listing when the set of connected hosts changes, with connections as reactive as the real stores': the relist
// writes and flushes the store the section draws, inside the very change that asked for it.
//
// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const asked = vi.hoisted(() => [] as string[]);
const world = vi.hoisted(() => ({ managers: () => new Map<string, unknown>() }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, p: { host?: string }) => {
    if (type !== 'desktop:list') return { ok: false, error: { code: 'timeout', message: type } };
    asked.push(p.host ?? '');
    return { ok: true, value: { status: 'ok', desktops: [{ id: `d-${p.host}`, name: p.host, processes: [] }] } };
  }
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { desktops: [], detachedDesktops: [] } }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { get sessionManagers() { return world.managers(); } } }));
vi.mock('$lib/stores/connection.svelte', () => ({
  connectionStore: { connectionStates: new Map(), getConnectionState: () => undefined }
}));
vi.mock('$lib/utils/connection-summary', async () => ({
  hostLabelOf: (await import('$lib/utils/host-name')).hostLabelOf,
  hostReconnect: () => ({ view: () => undefined }),
  performHostAct: () => {}
}));

import { mount, unmount, flushSync } from 'svelte';
import NotOpenSection from './NotOpenSection.svelte';
import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';

let managers = $state.raw(new Map<string, unknown>());
world.managers = () => managers;
function connect(...names: string[]) {
  managers = new Map([...managers, ...names.map((name) => [name,
    { connectionKind: 'ssh', connectionUri: `workspace://me@${name}`, connectionKey: `me@${name}:22`, state: 'connected' }] as const)]);
  flushSync();
}

let host: HTMLElement;
let mounted: Record<string, unknown>;
let relists = 0;
const refreshConnected = hostDesktopsStore.refreshConnected;
// A relist that starts itself again ends here, as a count, rather than with the stack and the test worker.
hostDesktopsStore.refreshConnected = () => (++relists > 20 ? Promise.resolve() : refreshConnected());

beforeEach(() => {
  asked.length = 0;
  managers = new Map();
  hostDesktopsStore.reset();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(NotOpenSection, { target: host, props: { collapsed: false } });
  flushSync();
});

afterEach(() => {
  unmount(mounted);
  host.remove();
});

const settled = () => new Promise((r) => setTimeout(r, 20));

describe('a host that connects while the section is drawn', () => {
  it('is listed, and the relist does not start itself again', async () => {
    await settled();
    relists = 0;
    connect('a');
    await settled();
    expect(relists).toBe(1);
    connect('b');
    await settled();
    expect(relists).toBe(2);
    expect(asked).toEqual(['workspace://me@a', 'workspace://me@a', 'workspace://me@b']);
    expect(Object.keys(hostDesktopsStore.listings).sort()).toEqual(['me@a:22', 'me@b:22']);
    expect(host.textContent).toContain('workspace://me@b');
  });

  it('two hosts in one change are each listed once', async () => {
    await settled();
    relists = 0;
    connect('a', 'b');
    await settled();
    expect(relists).toBe(1);
    expect(asked).toEqual(['workspace://me@a', 'workspace://me@b']);
  });
});
