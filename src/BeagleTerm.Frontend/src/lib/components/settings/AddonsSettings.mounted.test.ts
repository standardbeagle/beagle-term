// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const { calls, lists } = vi.hoisted(() => ({
  calls: [] as [string, any][],
  lists: {
    local: [
      { name: 'ai-usage', command: 'ai-usage --status', host: 'local', enabled: true, service: true, state: 'running' },
      { name: 'feed', command: 'feed', host: 'local', enabled: true, service: false, state: 'crash-loop',
        lastError: 'exited with code 1', lastOutput: 'TypeError: boom' },
    ],
    remote: [{ name: 'gone', command: 'gone', host: 'local', enabled: true, service: true, state: 'missing', lastError: 'gone is not on this host' }],
  } as Record<string, any[]>,
}));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, args: any) => {
    calls.push([method, args]);
    const host = args.sessionManagerId ? 'remote' : 'local';
    if (method === 'addon:disable') lists[host] = lists[host].map((a) => (a.name === args.name ? { ...a, enabled: false, state: 'disabled' } : a));
    return { ok: true, value: { addons: lists[host], problems: host === 'remote' ? ["line 3: unknown node 'adon'"] : [], path: '/cfg/addons.kdl' } };
  },
}));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { sessionManagers: new Map([
    ['l', { id: 'l', connectionKey: 'local', state: 'connected' }],
    ['r1', { id: 'r1', connectionKey: 'me@box:22', hostLabel: 'box', state: 'connected' }],
  ]) },
}));
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string | null, l?: string) => l ?? k ?? 'This PC' }));
import { mount, unmount, tick } from 'svelte';
import AddonsSettings from './AddonsSettings.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 6; i++) { await Promise.resolve(); await tick(); } };

describe('AddonsSettings', () => {
  it("lists each host's add-ons with state and last error, and turns one off on its own host", async () => {
    const target = document.body.appendChild(document.createElement('div'));
    mounted = mount(AddonsSettings, { target });
    await settle();
    const rows = () => [...target.querySelectorAll('[data-testid="addon-row"]')];
    expect(rows().map((r) => [r.getAttribute('data-name'), r.getAttribute('data-state')]))
      .toEqual([['ai-usage', 'running'], ['feed', 'crash-loop'], ['gone', 'missing']]);
    expect(rows()[1].querySelector('[data-testid="addon-error"]')!.textContent).toContain('exited with code 1');
    expect(rows()[1].querySelector('pre')!.textContent).toBe('TypeError: boom');
    expect(rows()[0].querySelector('pre')).toBeNull();
    expect(target.querySelector('[data-testid="addon-problem"]')!.textContent).toContain('unknown node');

    (rows()[0].querySelector('[role="switch"]') as HTMLButtonElement).click();
    await settle();
    expect(calls.find(([m]) => m === 'addon:disable')![1]).toEqual({ name: 'ai-usage' });
    expect(rows()[0].getAttribute('data-state')).toBe('disabled');
  });
});
