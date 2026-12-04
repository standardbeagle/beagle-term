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
import Widget from './BuildResultWidget.svelte';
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

// Shape of BuildResultPayload (NotificationTypes.cs).
describe('BuildResultWidget', () => {
  it('a successful build: icon, label, tool and duration', async () => {
    const el = render({ success: true, tool: 'dotnet', duration: '4.1s' });
    await until(() => text(el).includes('Build Succeeded'), 'the label');
    expect(text(el)).toBe('✓ Build Succeeded dotnet 4.1s');
    expect(el.querySelector('.build-result')?.classList.contains('success')).toBe(true);
  });

  it('a failed build', async () => {
    const el = render({ success: false, tool: 'tsc' });
    await until(() => text(el).includes('Build Failed'), 'the label');
    expect(el.querySelector('.build-result')?.classList.contains('failure')).toBe(true);
    expect(el.querySelector('.duration')).toBeNull();
  });

  it('an empty payload reads as a failure with no badges', async () => {
    const el = render({});
    await until(() => text(el).includes('Build Failed'), 'the label');
    expect(el.querySelector('.tool-badge')).toBeNull();
  });
});
