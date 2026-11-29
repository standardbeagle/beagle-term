// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { mount, unmount, tick } from 'svelte';
import EndedSurfacesSection from './EndedSurfacesSection.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';

const ended = (id: string, seq: number) => ({
  id, ownerProcessId: 'p1', kind: 'markdown', placement: 'pinned', data: {}, actions: [], state: 'closed', seq,
  title: `Note ${id}`, emitter: { name: 'build' }
});

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  surfaces.reset();
  mockTryRequest.mockReset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function render(collapsed = false): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(EndedSurfacesSection, { target: host, props: { collapsed } });
  await tick();
  return host;
}

async function open(el: HTMLElement) {
  (el.querySelector('.ended-header') as HTMLButtonElement).click();
  await tick();
}

describe('EndedSurfacesSection', () => {
  it('is absent while nothing has ended', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: { ...ended('live', 1), state: 'fresh' } });
    const el = await render();
    expect(el.querySelector('[data-testid="ended-surfaces"]')).toBeNull();
  });

  it('counts what ended and lists it, newest first, when opened', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: ended('a', 1) });
    surfaces.changed({ sessionId: 'sm1', surface: ended('b', 2) });
    const el = await render();
    expect(el.querySelector('.ended-count')?.textContent).toBe('2');
    await open(el);
    expect([...el.querySelectorAll('.ended-title')].map((n) => n.textContent)).toEqual(['Note b', 'Note a']);
  });

  it('dismisses one through the daemon', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: ended('a', 1) });
    mockTryRequest.mockResolvedValue({ ok: true, value: {} });
    const el = await render();
    await open(el);
    (el.querySelector('[aria-label="Dismiss Note a"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(surfaces.ended).toEqual([]));
    expect(mockTryRequest).toHaveBeenCalledWith('surface:dismiss', { sessionManagerId: 'sm1', ownerProcessId: 'p1', id: 'a' });
  });

  it('clears all, keeping and explaining what the daemon refused', async () => {
    surfaces.changed({ sessionId: 'sm1', surface: ended('a', 1) });
    surfaces.changed({ sessionId: 'sm1', surface: ended('b', 2) });
    mockTryRequest.mockImplementation(async (_m: string, a: { id: string }) =>
      a.id === 'a' ? { ok: false, error: { message: 'Refused: not yours', payload: {} } } : { ok: true, value: {} });
    const el = await render();
    await open(el);
    (el.querySelector('[data-act="clear-ended"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(el.querySelector('.ended-error')?.textContent).toBe('Refused: not yours'));
    expect(surfaces.ended.map((s) => s.id)).toEqual(['a']);
  });
});
