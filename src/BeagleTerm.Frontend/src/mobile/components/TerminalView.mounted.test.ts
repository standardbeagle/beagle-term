// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL view; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import { ZOOM_STORAGE_KEY } from '../term-zoom';
import TerminalView from './TerminalView.svelte';

function fakeTransport(sent: string[]) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    scopes: async () => ['observe', 'respond'],
    request: async <T,>(method: string): Promise<RpcOutcome<T>> => {
      sent.push(method);
      return { ok: true, value: (method === 'screen:watch' ? { watchId: 'w-1' } : {}) as T };
    },
    on: <T,>(type: string, h: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(h as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(h as (p: unknown) => void);
    },
    onLink: () => () => {},
    linkStatus: () => 'connected'
  };
  return { transport, emit: (type: string, p: unknown) => subs.get(type)?.forEach((h) => h(p)) };
}

let mounted: Record<string, unknown> | null = null;

beforeEach(() => localStorage.clear());
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  localStorage.clear();
});

async function render(sent: string[]) {
  const t = fakeTransport(sent);
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(TerminalView as never, {
    target: host,
    props: { transport: t.transport, target: { processId: 'p-1', sessionManagerId: null, agent: 'claude' }, name: 'claude', scopes: ['observe', 'respond'], onclose: () => {} }
  }) as Record<string, unknown>;
  await vi.waitFor(() => expect(sent).toContain('screen:watch'));
  t.emit('screen:event', { watchId: 'w-1', event: { type: 'snapshot', cols: 120, rows: 30, lines: ['hello'], seq: 1 } });
  await vi.waitFor(async () => {
    await tick();
    if (!host.querySelector('[data-testid="watch-screen"]')) throw new Error('no screen yet');
  });
  return host;
}

const screenOf = (host: HTMLElement) => host.querySelector('[data-testid="watch-screen"]') as HTMLElement;
const button = (host: HTMLElement, id: string) => host.querySelector(`[data-testid="${id}"]`) as HTMLButtonElement;

describe('the phone terminal’s text size', () => {
  it('A+/A−/Fit change the text size, remember it on this device, and never send the terminal anything', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    expect(screenOf(host).hasAttribute('data-fit')).toBe(true);
    expect(button(host, 'watch-zoom-out').disabled).toBe(true);

    button(host, 'watch-zoom-in').click();
    await tick();
    expect(screenOf(host).getAttribute('data-font-px')).toBe('8.0');
    button(host, 'watch-zoom-in').click();
    await tick();
    expect(screenOf(host).getAttribute('data-font-px')).toBe('9.0');
    expect(localStorage.getItem(ZOOM_STORAGE_KEY)).toBe('9');

    button(host, 'watch-zoom-out').click();
    await tick();
    expect(screenOf(host).getAttribute('data-font-px')).toBe('8.0');

    button(host, 'watch-zoom-fit').click();
    await tick();
    expect(screenOf(host).hasAttribute('data-fit')).toBe(true);
    expect(localStorage.getItem(ZOOM_STORAGE_KEY)).toBeNull();

    // The desktop keeps its size: the view drew its cols×rows and asked for nothing but the watch.
    expect(screenOf(host).getAttribute('data-cols')).toBe('120');
    expect(screenOf(host).getAttribute('data-rows')).toBe('30');
    expect(sent).toEqual(['screen:watch']);
  });

  it('opens at the size this device last chose', async () => {
    localStorage.setItem(ZOOM_STORAGE_KEY, '14');
    const host = await render([]);
    expect(screenOf(host).getAttribute('data-font-px')).toBe('14.0');
    expect(screenOf(host).hasAttribute('data-fit')).toBe(false);
  });
});
