// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string | null, l?: string) => l ?? k }));
import { mount, unmount, tick } from 'svelte';
import MobileServices from './MobileServices.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 12; i++) { await Promise.resolve(); await tick(); } };
const service = (name: string, over: object = {}) => ({ name, command: 'x', state: 'running', enabled: true, supervisedBy: 'beagleterm', ...over });

async function open(scopes: string[], here: object[], { slow = false, refuse = '' } = {}) {
  const calls: [string, any][] = [];
  const request = async (method: string, args: any) => {
    calls.push([method, args]);
    if (slow && args.sessionManagerId) return new Promise(() => {});
    if (refuse && method !== 'service:list') return { ok: false, error: { message: refuse } };
    return { ok: true, value: method === 'service:list' ? { services: args.sessionManagerId ? [service('far', { state: 'crash-loop' })] : here } : {} };
  };
  const page = document.body.appendChild(document.createElement('main'));
  mounted = mount(MobileServices, { target: page, props: { transport: { request } as any, scopes, remote: [{ via: 'host:b', key: 'b', label: 'box' }] } });
  await settle();
  return calls;
}
const line = () => document.querySelector<HTMLButtonElement>('[data-testid="mobile-services-line"]')!;
const rows = () => [...document.querySelectorAll<HTMLElement>('[data-testid="mobile-service"]')];

describe('services on the phone', () => {
  it('are one line over every host, and act where each runs', async () => {
    const calls = await open(['observe', 'agents'], [service('a'), service('b')]);
    expect(line().textContent).toBe('Background · 2 running');
    line().click();
    await settle();
    expect(rows().map((r) => r.dataset.name)).toEqual(['far', 'a', 'b']);
    rows()[0].querySelector<HTMLButtonElement>('[data-action="restart"]')!.click();
    await settle();
    rows()[1].querySelector<HTMLButtonElement>('[data-action="stop"]')!.click();
    await settle();
    expect(calls.filter(([m]) => m !== 'service:list')).toEqual([
      ['service:restart', { name: 'far', sessionManagerId: 'host:b' }], ['service:stop', { name: 'a' }]]);
  });

  it('do not wait for a slow host, and say why a press was refused', async () => {
    await open(['observe', 'agents'], [service('a')], { slow: true, refuse: 'It is being changed' });
    expect(line().textContent).toBe('Background · 1 running');
    line().click();
    await settle();
    rows()[0].querySelector<HTMLButtonElement>('[data-action="stop"]')!.click();
    await settle();
    expect(rows()[0].querySelector('[role="alert"]')!.textContent).toBe('It is being changed');
    expect(rows()[0].querySelector<HTMLButtonElement>('[data-action="stop"]')!.disabled).toBe(false);
  });

  it('open outside the page, whose pull to refresh must not hear them', async () => {
    await open(['observe'], [service('a')]);
    expect(line().closest('main')).not.toBeNull();
    line().click();
    await settle();
    expect(document.querySelector('[data-testid="mobile-services"]')!.closest('main')).toBeNull();
  });

  it('are only shown on a phone that may not start programs, which is told how', async () => {
    await open(['observe'], [service('a')]);
    line().click();
    await settle();
    expect(document.querySelector('[data-action]')).toBeNull();
    expect(document.body.textContent).toContain('Start agents');
  });
});
