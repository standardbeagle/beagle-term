// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import DesktopCard from './DesktopCard.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function ringFor(props: Record<string, unknown>): Promise<string | null | undefined> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DesktopCard, {
    target: host,
    props: {
      desktop: { id: 'd1', name: 'Desktop 1', processes: [{ id: 'p1' }] },
      isActive: false,
      canClose: true,
      collapsed: false,
      executing: false,
      onActivate: () => {},
      onClose: () => {},
      onRename: () => {},
      ...props
    }
  } as never) as Record<string, unknown>;
  await tick();
  return host.querySelector('.state-ring')?.getAttribute('data-state');
}

describe('a workspace card wears the same ring as a docked card', () => {
  it('rests at ready', async () => {
    expect(await ringFor({})).toBe('ready');
  });

  it('shows work in flight', async () => {
    expect(await ringFor({ executing: true })).toBe('working');
  });

  it('shows a dropped host', async () => {
    expect(await ringFor({ connectionIndicator: 'failed', executing: true })).toBe('disconnected');
  });

  it('puts a question above everything, a dropped host included', async () => {
    expect(await ringFor({ needsInput: true, connectionIndicator: 'disconnected' })).toBe('needs-input');
  });

  it('works on a collapsed sidebar too', async () => {
    expect(await ringFor({ collapsed: true, needsInput: true })).toBe('needs-input');
  });
});
