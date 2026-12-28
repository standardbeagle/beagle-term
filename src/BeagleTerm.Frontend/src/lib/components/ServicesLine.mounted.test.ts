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
const host = vi.hoisted(() => ({ calls: [] as [string, Record<string, unknown>][], answer: (_type: string, _via?: string): unknown => ({ ok: true, value: {} }) }));
vi.mock('$lib/stores/rpc', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/rpc')>()),
  tryRequest: (type: string, payload: Record<string, unknown>) => {
    host.calls.push([type, payload]);
    return Promise.resolve(host.answer(type, payload.sessionManagerId as string | undefined));
  },
}));
vi.mock('$lib/stores/messages', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/messages')>()),
  on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: vi.fn(),
}));

const links = vi.hoisted(() => ({ all: [] as { connectionKey: string; hostLabel?: string }[] }));
vi.mock('$lib/stores/host-links.svelte', () => ({
  hostLinks: { get all() { return links.all; }, routeTo: (h: string) => (h === 'local' ? null : `host:${h}`), onLinked: () => () => {}, onGone: () => () => {} },
}));
const shown = vi.hoisted(() => ({ ids: [] as string[] }));
vi.mock('$lib/stores/show-terminal', () => ({
  showTerminal: (id: string) => { shown.ids.push(id); return id !== 'gone'; },
  pressShowTerminal: async (_id: string, show: () => boolean) => (show() ? null : 'It has just ended.'),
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

beforeEach(() => { host.calls.length = 0; links.all = []; shown.ids = []; services.reset(); });
afterEach(async () => { if (mounted) await unmount(mounted); mounted = null; document.body.innerHTML = ''; });

describe('ServicesLine', () => {
  it('is one quiet line for fourteen healthy services', async () => {
    host.answer = () => list(healthy(14));
    await render();
    expect(host.calls).toHaveLength(1); // an answer asks for no other
    expect(document.querySelectorAll('button')).toHaveLength(1);
    expect(line()!.textContent).toBe('Background · 14 running');
    expect(document.querySelector('svg, .state-ring')).toBeNull();
  });

  it('is not there without services, nor for a daemon that knows none', async () => {
    host.answer = () => list([]);
    await render();
    expect(line()).toBeNull();
    host.answer = () => list(healthy(2));
    await services.refresh();
    await settle();
    expect(line()).not.toBeNull();
    host.answer = () => ({ ok: false, error: { message: 'older', payload: { code: 'unsupported' } } });
    await services.refresh();
    await settle();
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
    expect(row('lanes').querySelector('button')).toBeNull(); // no terminal, and not ours to stop

    row('zz').querySelector<HTMLButtonElement>('[data-testid="service-restart"]')!.click();
    await settle();
    row('svc-00').querySelector<HTMLButtonElement>('[data-testid="service-stop"]')!.click();
    await settle();
    expect(host.calls.filter(([t]) => t !== 'service:list')).toEqual([['service:restart', { name: 'zz' }], ['service:stop', { name: 'svc-00' }]]);
  });

  it('lists a program nobody declared, and ends it as any terminal: asked first', async () => {
    const loose = { ...healthy(1)[0], name: 'usage', processId: 'p-usage', supervisedBy: 'nobody' };
    host.answer = () => list([healthy(1)[0], loose]);
    const asked = vi.fn().mockReturnValueOnce(false).mockReturnValueOnce(true);
    vi.stubGlobal('confirm', asked);
    await render();
    expect(line()!.textContent).toBe('Background · 2 running');
    line()!.click();
    await settle();
    expect(row('usage').querySelector('[data-testid="service-restart"]')).toBeNull();
    const stop = () => row('usage').querySelector<HTMLButtonElement>('[data-testid="service-stop"]')!.click();
    stop();
    await settle();
    expect(host.calls.every(([t]) => t === 'service:list')).toBe(true);
    stop();
    await settle();
    expect(asked).toHaveBeenCalledTimes(2);
    expect(host.calls.filter(([t]) => t !== 'service:list')).toEqual([['process:kill', { processId: 'p-usage' }]]);
    vi.unstubAllGlobals();
  });

  it('does not wait for a slow host with the services of another', async () => {
    links.all = [{ connectionKey: 'slow', hostLabel: 'slow' }];
    let state = 'running';
    host.answer = (type, via) => {
      if (via) return new Promise(() => {});
      if (type === 'service:stop') state = 'stopped';
      return list([{ ...healthy(1)[0], state, enabled: state === 'running' }]);
    };
    await render();
    line()!.click();
    await settle();
    row('svc-00').querySelector<HTMLButtonElement>('[data-testid="service-stop"]')!.click();
    await settle();
    expect(row('svc-00').dataset.state).toBe('stopped');
    expect(row('svc-00').querySelector<HTMLButtonElement>('[data-testid="service-start"]')!.disabled).toBe(false);
  });

  it('shows a terminal, and says when it cannot', async () => {
    host.answer = () => list([healthy(1)[0], { ...healthy(1)[0], name: 'over', processId: 'gone' }]);
    await render();
    line()!.click();
    await settle();
    row('over').querySelector<HTMLButtonElement>('[data-testid="service-show"]')!.click();
    await settle();
    expect(row('over').querySelector('[role="alert"]')!.textContent).toBe('It has just ended.');
    row('svc-00').querySelector<HTMLButtonElement>('[data-testid="service-show"]')!.click();
    await settle();
    expect(shown.ids).toEqual(['gone', 'p0']);
    expect(document.querySelector('[data-testid="services-panel"]')).toBeNull();
  });

  it('keeps an open list open when its last service goes, and says so', async () => {
    host.answer = () => list(healthy(1));
    await render();
    line()!.click();
    await settle();
    host.answer = () => list([]);
    await services.refresh();
    await settle();
    expect(line()).toBeNull();
    expect(document.querySelector('[data-testid="services-panel"]')!.textContent).toContain('No services are left.');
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
