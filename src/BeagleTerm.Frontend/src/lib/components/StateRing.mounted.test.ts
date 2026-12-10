// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import StateRing from './StateRing.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
});

async function ring(props: Record<string, unknown>): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(StateRing, { target: host, props } as never) as Record<string, unknown>;
  await tick();
  return host.querySelector<HTMLElement>('.state-ring')!;
}

describe('StateRing seen', () => {
  it('lights a question the user is not looking at', async () => {
    const el = await ring({ state: 'needs-input' });
    expect(el.dataset.state).toBe('needs-input');
    expect(el.hasAttribute('data-seen')).toBe(false);
  });

  it('goes quiet once the user is in the panel, still saying needs-input', async () => {
    const el = await ring({ state: 'needs-input', seen: true });
    expect(el.dataset.state).toBe('needs-input');
    expect(el.hasAttribute('data-seen')).toBe(true);
    expect(host!.textContent).toContain('Waiting for you');
  });

  it('marks nothing seen for any other state', async () => {
    const el = await ring({ state: 'working', seen: true });
    expect(el.hasAttribute('data-seen')).toBe(false);
  });
});
