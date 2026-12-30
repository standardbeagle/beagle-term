// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL panel against a typed snapshot; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, asked, answers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  asked: [] as Array<{ type: string; payload: Record<string, unknown> }>,
  answers: {} as Record<string, () => Promise<unknown>>
}));
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    asked.push({ type, payload });
    return (answers[type] ?? (async () => ({ ok: true, value: {} })))();
  }
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import FleetPanel from './FleetPanel.svelte';
import { fixtureSnapshot } from './fleet-fixtures';
import { containerStopsStore } from '$lib/stores/container-stops.svelte';
import type { ContainerStopsHost, HostContainerStops } from '$lib/types/container-stops';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const settle = async () => {
  for (let i = 0; i < 5; i++) {
    await new Promise((r) => setTimeout(r, 0));
    await tick();
  }
};
const q = <T extends HTMLElement>(sel: string): T => {
  const el = host!.querySelector<T>(sel);
  if (!el) throw new Error(`no ${sel}`);
  return el;
};
const acts = () => asked.filter((a) => a.type.startsWith('container:') && a.type !== 'container:list');

const reading = (over: Partial<HostContainerStops> = {}): HostContainerStops => ({
  supported: true, installed: true, mode: 'report', pinned: false, limit: 5, idleMinutes: 30,
  groups: [
    { group: 'project:shop', containers: ['shop-db'], state: 'due', why: 'nothing uses it', idleMinutes: 40 },
    { group: 'container:mail', containers: ['mail'], state: 'stays', why: 'it is to stay up: the inbox', idleMinutes: 0 }
  ],
  stops: [
    { id: 's1', group: 'container:cache', state: 'stopped', at: Date.now() - 60_000, containers: ['cache'], idleMinutes: 31, why: '' },
    { id: 's2', group: 'container:old', state: 'started', at: Date.now() - 90_000, containers: ['old'], idleMinutes: 31, why: '' }
  ],
  ...over
});

/** The Fleet panel with these hosts, and what each act is answered. */
async function open(hosts: ContainerStopsHost[]) {
  answers['fleet:allocation'] = async () => ({ ok: true, value: fixtureSnapshot() });
  answers['fleet:status'] = async () => ({ ok: true, value: { leases: [] } });
  answers['container:list'] = async () => ({ ok: true, value: { hosts } });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(FleetPanel as never, { target: host, props: { onClose: vi.fn() } }) as Record<string, unknown>;
  await settle();
}

beforeEach(() => {
  asked.length = 0;
  for (const k of Object.keys(answers)) delete answers[k];
  containerStopsStore.resetForTests();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
});

describe('Idle containers in the Fleet panel', () => {
  it('switches one host, and shows what the daemon then says', async () => {
    const hosts: ContainerStopsHost[] = [
      { hostKey: 'local', label: 'this computer', result: reading() },
      { hostKey: 'wsl:box', label: 'box', result: reading({ mode: 'off' }) }
    ];
    await open(hosts);
    const mode = q<HTMLSelectElement>('[data-host="wsl:box"] [data-testid="container-stops-mode"]');
    expect(mode.value).toBe('off');
    hosts[1] = { ...hosts[1], result: reading({ mode: 'auto' }) };
    mode.value = 'auto';
    mode.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(acts()).toEqual([{ type: 'container:setting', payload: { hostKey: 'wsl:box', mode: 'auto' } }]);
    expect(q<HTMLSelectElement>('[data-host="wsl:box"] [data-testid="container-stops-mode"]').value).toBe('auto');
    expect(q<HTMLSelectElement>('[data-host="local"] [data-testid="container-stops-mode"]').value).toBe('report');
  });

  it('sends a limit that is one, and puts back what is none', async () => {
    await open([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    const limit = q<HTMLInputElement>('[data-testid="container-stops-limit"]');
    limit.value = '0';
    limit.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(acts()).toEqual([]);
    expect(limit.value).toBe('5');
    limit.value = '2';
    limit.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(acts()).toEqual([{ type: 'container:setting', payload: { hostKey: 'local', limit: 2 } }]);
  });

  it('says why each stays, and starts again what was stopped', async () => {
    await open([{ hostKey: 'local', label: 'this computer', result: reading() }]);
    expect([...host!.querySelectorAll('[data-testid="container-stops-group"]')].map((g) => g.textContent?.replace(/\s+/g, ' ').trim()))
      .toEqual(['shop would be stopped: nothing uses it', 'mail stays: it is to stay up: the inbox']);
    const stopped = host!.querySelectorAll('[data-testid="container-stops-stopped"]');
    expect(stopped.length).toBe(1);
    stopped[0].querySelector('button')!.click();
    await settle();
    expect(acts()).toEqual([{ type: 'container:start', payload: { hostKey: 'local', name: 'container:cache' } }]);
  });

  it('shows a refusal, and a setting that the environment holds', async () => {
    answers['container:stopIdle'] = async () => ({ ok: false, error: { message: 'The host is not connected' } });
    await open([{ hostKey: 'local', label: 'this computer', result: reading({ pinned: true }) }]);
    expect(q<HTMLSelectElement>('[data-testid="container-stops-mode"]').disabled).toBe(true);
    q('[data-testid="container-stops-now"]').click();
    flushSync();
    expect(q<HTMLButtonElement>('[data-testid="container-stops-now"]').disabled).toBe(true);
    await settle();
    expect(q('[data-testid="fleet-notice"]').textContent).toContain('The host is not connected');
  });

  it('leaves out a host without containers, and names one that can not say', async () => {
    await open([
      { hostKey: 'local', label: 'this computer', result: reading({ supported: false, installed: false, groups: [], stops: [] }) },
      { hostKey: 'wsl:old', label: 'old', error: "This host's session server is too old to look after containers", unsupported: true }
    ]);
    const shown = [...host!.querySelectorAll<HTMLElement>('[data-testid="container-stops-host"]')];
    expect(shown.map((h) => h.dataset.host)).toEqual(['wsl:old']);
    expect(shown[0].textContent).toContain('too old');
  });
});
