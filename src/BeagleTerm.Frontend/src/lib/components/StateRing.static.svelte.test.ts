// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/stores/messages', () => ({ on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: vi.fn() }));

import { mount, unmount, tick } from 'svelte';
import StateRing from './StateRing.svelte';
import { motion } from '$lib/stores/motion.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  motion.reset();
});

async function ring(props: Record<string, unknown>): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(StateRing, { target: host, props } as never) as Record<string, unknown>;
  await tick();
  return host;
}

describe('StateRing in the static motion tier: a still icon, told by shape', () => {
  it('wears no icon in the full or calm tier', async () => {
    motion.apply({ tier: 'calm' });
    const h = await ring({ state: 'working' });
    expect(h.querySelector('.ring-glyph')).toBeNull();
  });

  it('wears the state icon in the static tier, one shape per state', async () => {
    motion.apply({ tier: 'static' });
    const shapes: Record<string, string> = { working: 'working', 'needs-input': 'needs', stalled: 'stalled', ready: 'done', disconnected: 'off' };
    for (const [state, orb] of Object.entries(shapes)) {
      const h = await ring({ state });
      expect(h.querySelector('.ring-glyph .orb')?.getAttribute('data-s'), state).toBe(orb);
      unmount(mounted!);
      mounted = null;
      host?.remove();
    }
  });

  it('leaves the icon to a host that has its own, and to a pane-sized ring', async () => {
    motion.apply({ tier: 'static' });
    expect((await ring({ state: 'working', glyph: false })).querySelector('.ring-glyph')).toBeNull();
    unmount(mounted!);
    mounted = null;
    host?.remove();
    expect((await ring({ state: 'working', still: true })).querySelector('.ring-glyph')).toBeNull();
  });

  it('draws no light and no animation in the static tier, and holds the light still in calm', async () => {
    const { readFileSync } = await import('node:fs');
    const css = readFileSync('src/lib/components/StateRing.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
    expect(css).toMatch(/:global\(:root\[data-motion='static'\]\) \.ring-light,\s*:global\(:root\[data-motion='static'\]\) \.state-ring\[data-state='working'\]::before\s*\{\s*display:\s*none;/);
    expect(css).toMatch(/:global\(:root\[data-motion='calm'\]\) \.ring-light::before,\s*:global\(:root\[data-motion='calm'\]\) \.state-ring::before\s*\{\s*animation-play-state:\s*paused;/);
    const global = readFileSync('src/styles/global.css', 'utf8');
    expect(global).toMatch(/:root\[data-motion='static'\] \*,[\s\S]*?animation: none !important;/);
  });
});
