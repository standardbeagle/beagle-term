// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import Widget from './ServiceStatusWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data } }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: textContent is empty right after mount, and a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

describe('ServiceStatusWidget', () => {
  it('a running service reads as healthy, with port, health and uptime', async () => {
    const el = render({ name: 'nginx', status: 'Running', port: 80, health: 'healthy', uptime: '2d 3h' });
    await until(() => text(el).includes('nginx'), 'the name');
    expect(text(el)).toBe('nginx :80 healthy 2d 3h');
    expect(el.querySelector('.service-status')?.classList.contains('healthy')).toBe(true);
  });

  it('a stopped service reads as unhealthy', async () => {
    const el = render({ name: 'redis', status: 'exited' });
    await until(() => text(el).includes('redis'), 'the name');
    expect(el.querySelector('.service-status')?.classList.contains('unhealthy')).toBe(true);
    expect(el.querySelector('.port')).toBeNull();
  });

  it('an empty payload is an unknown, unhealthy service', async () => {
    const el = render({});
    await until(() => text(el).includes('Unknown'), 'the default name');
    expect(el.querySelector('.status-dot.unhealthy')).not.toBeNull();
  });
});
