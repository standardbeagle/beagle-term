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
import Widget from './ProgressWidget.svelte';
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

const fill = (el: HTMLElement) => (el.querySelector('.progress-fill') as HTMLElement).style.width;

describe('ProgressWidget', () => {
  it('renders label, percent, ETA and detail', async () => {
    const el = render({ current: 3, total: 12, label: 'Downloading', eta: '5s' });
    await until(() => text(el).includes('Downloading'), 'the label');
    expect(text(el)).toBe('Downloading 25% ETA: 5s 3 / 12');
    expect(fill(el)).toBe('25%');
  });

  it('an empty payload is 0 of 100', async () => {
    const el = render({});
    await until(() => text(el).includes('0%'), 'the percent');
    expect(text(el)).toBe('0% 0 / 100');
  });

  it('a zero total and an overshoot both stay within the bar', async () => {
    let el = render({ current: 5, total: 0 });
    await until(() => text(el).includes('%'), 'the percent');
    expect(fill(el)).toBe('0%');
    await unmount(mounted!); mounted = null; host!.remove();

    el = render({ current: 15, total: 10 });
    await until(() => text(el).includes('%'), 'the percent');
    expect(fill(el)).toBe('100%');
  });
});
