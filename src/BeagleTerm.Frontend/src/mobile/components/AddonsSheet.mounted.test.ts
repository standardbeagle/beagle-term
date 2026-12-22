// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/utils/host-name', () => ({ hostLabelOf: (k: string | null, l?: string) => l ?? (k === 'local' ? 'This PC' : k) }));
import { mount, unmount, tick } from 'svelte';
import AddonsSheet from './AddonsSheet.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });
const settle = async () => { for (let i = 0; i < 12; i++) { await Promise.resolve(); await tick(); } };
const can = { switch: true, restart: true, remove: true, edit: false, keep: false };

function open(scopes: string[], remote = [{ via: 'host:b', key: 'b', label: 'box' }]) {
  const calls: [string, any][] = [];
  const request = async (method: string, args: any) => {
    calls.push([method, args]);
    if (method === 'addon:switch') return { ok: true, value: {} };
    return { ok: true, value: { host: 'BASEBOX', items: args.sessionManagerId
      ? [{ id: 'program:feed', kind: 'program', name: 'feed', shows: [], on: true, state: 'missing', trouble: true, reason: 'feed is not on this host', can }]
      : [{ id: 'program:ai-usage', kind: 'program', name: 'ai-usage', shows: ['Status bar'], on: true, state: 'running', trouble: false, can }] } };
  };
  const target = document.body.appendChild(document.createElement('div'));
  mounted = mount(AddonsSheet, { target, props: {
    transport: { request } as any, scopes, remote, onclose: () => {},
  } });
  return { calls, items: () => [...target.querySelectorAll<HTMLElement>('[data-testid="mobile-addon"]')], target };
}

describe('Add-ons on the phone', () => {
  it('lists every host with what needs the user first, and switches and restarts where it is', async () => {
    const { calls, items } = open(['observe', 'agents']);
    await settle();
    expect(items().map((i) => i.dataset.id)).toEqual(['program:feed', 'program:ai-usage']);
    expect(items()[0].textContent).toContain('feed is not on this host');
    items()[0].querySelector<HTMLButtonElement>('.restart')!.click();
    await settle();
    expect(calls.find(([m]) => m === 'addon:switch')![1]).toEqual({ id: 'program:feed', restart: true, sessionManagerId: 'host:b' });
    items()[1].querySelector<HTMLButtonElement>('[role="switch"]')!.click();
    await settle();
    expect(calls.filter(([m]) => m === 'addon:switch')[1][1]).toEqual({ id: 'program:ai-usage', on: false });
  });

  it('names the computer it lists, never "this PC", which from a phone is another one', async () => {
    const { target } = open(['observe'], []);
    await settle();
    expect(target.textContent).toContain('On basebox');
    expect(target.textContent).not.toContain('This PC');
  });

  it('reads, and says how to allow the rest, on a phone that may not start programs', async () => {
    const { items, target } = open(['observe', 'respond']);
    await settle();
    expect(items()[1].querySelector<HTMLButtonElement>('[role="switch"]')!.disabled).toBe(true);
    expect(target.querySelector('.restart')).toBeNull();
    expect(target.textContent).toContain('Start agents');
  });
});
