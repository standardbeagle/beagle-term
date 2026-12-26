// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

type Reply = { ok: boolean; value?: unknown; error?: { message: string; payload?: unknown } };
const host = vi.hoisted(() => ({ calls: [] as [string, Record<string, unknown>][], answer: (_type: string): unknown => ({ ok: true, value: {} }) }));
vi.mock('$lib/stores/rpc', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/rpc')>()),
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    host.calls.push([type, payload]);
    return Promise.resolve(host.answer(type));
  },
}));
vi.mock('$lib/stores/messages', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/messages')>()),
  on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: vi.fn(),
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import ServicesLine from './ServicesLine.svelte';
import { services } from '$lib/stores/services.svelte';

let mounted: Record<string, unknown> | null = null;
const settle = async () => { for (let i = 0; i < 10; i++) { await Promise.resolve(); await tick(); } flushSync(); };
const list = (rows: object[]): Reply => ({ ok: true, value: { services: rows } });
const healthy = (n: number) => Array.from({ length: n }, (_, i) => ({
  name: `svc-${String(i).padStart(2, '0')}`, command: 'run', state: 'running', enabled: true, supervisedBy: 'beagleterm', processId: `p${i}`, startedAt: new Date().toISOString(),
}));

async function render(tight = false) {
  mounted = mount(ServicesLine, { target: document.body, props: { tight, dock: () => undefined } });
  await settle();
}
const line = () => document.querySelector<HTMLButtonElement>('[data-testid="services-line"]');
const row = (name: string) => document.querySelector<HTMLElement>(`[data-testid="service-row"][data-name="${name}"]`)!;

beforeEach(() => { host.calls.length = 0; services.reset(); });
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });

describe('ServicesLine', () => {
  it('is one quiet line for fourteen healthy services', async () => {
    host.answer = () => list(healthy(14));
    await render();
    expect(document.querySelectorAll('button')).toHaveLength(1);
    expect(line()!.textContent).toBe('Background · 14 running');
    expect(document.querySelector('svg, .state-ring')).toBeNull();
  });

  it('is not there without services, nor for a daemon that knows none', async () => {
    host.answer = () => ({ ok: false, error: { message: 'older', payload: { code: 'unsupported' } } });
    await render();
    expect(line()).toBeNull();
  });

  it('keeps what a host said last when it cannot answer', async () => {
    host.answer = () => list(healthy(2));
    await render();
    host.answer = () => ({ ok: false, error: { message: 'timed out' } });
    await services.refresh();
    await settle();
    expect(line()!.textContent).toBe('Background · 2 running');
  });

  it('opens the list, trouble first, and restarts and stops from it', async () => {
    host.answer = () => list([...healthy(1), { name: 'zz', command: 'x', state: 'crash-loop', enabled: true, supervisedBy: 'beagleterm', lastError: 'exit 3' },
      { name: 'lanes', command: 'x', state: 'running', enabled: true, supervisedBy: 'outside' }]);
    await render();
    line()!.click();
    await settle();
    expect([...document.querySelectorAll<HTMLElement>('[data-testid="service-row"]')].map((r) => r.dataset.name)).toEqual(['zz', 'lanes', 'svc-00']);
    expect(row('zz').textContent).toContain('Stopped: keeps crashing');
    expect(row('zz').textContent).toContain('exit 3');
    expect(row('svc-00').textContent).toContain('Started just now');
    expect(row('lanes').querySelector('button')).toBeNull();

    row('zz').querySelector<HTMLButtonElement>('[data-testid="service-restart"]')!.click();
    await settle();
    row('svc-00').querySelector<HTMLButtonElement>('[data-testid="service-stop"]')!.click();
    await settle();
    expect(host.calls.filter(([t]) => t !== 'service:list')).toEqual([['service:restart', { name: 'zz' }], ['service:stop', { name: 'svc-00' }]]);
  });

  it('says why a press was refused, beside the service', async () => {
    host.answer = (type) => (type === 'service:list' ? list(healthy(1)) : { ok: false, error: { message: 'It is being changed by someone else' } });
    await render();
    line()!.click();
    await settle();
    row('svc-00').querySelector<HTMLButtonElement>('[data-testid="service-stop"]')!.click();
    await settle();
    expect(row('svc-00').querySelector('[role="alert"]')!.textContent).toBe('It is being changed by someone else');
  });
});
