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
import StateOrb from './StateOrb.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
});

async function orb(props: Record<string, unknown>): Promise<SVGSVGElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(StateOrb, { target: host, props } as never) as Record<string, unknown>;
  await tick();
  return host.querySelector<SVGSVGElement>('svg.orb')!;
}

describe('StateOrb: a stopped spinner is a solid ring', () => {
  it('turns an arc over a faint track while output flows', async () => {
    const el = await orb({ state: 'working', flow: true });
    expect(el.classList.contains('flow')).toBe(true);
    expect(el.querySelector('.spin circle')?.getAttribute('stroke-dasharray')).toBe('20.2 8.7');
    expect(el.querySelector('.solid')).toBeNull();
  });

  it('draws a full, undashed ring in the working colour once the flow stops, with nothing left to turn', async () => {
    const el = await orb({ state: 'working' });
    expect(el.dataset.s).toBe('working');
    expect(el.classList.contains('flow')).toBe(false);
    expect(el.querySelector('.spin')).toBeNull();
    const solid = el.querySelector('circle.solid')!;
    expect(solid).not.toBeNull();
    expect(solid.hasAttribute('stroke-dasharray')).toBe(false);
    expect(solid.getAttribute('stroke')).toBe('currentColor');
    expect(solid.hasAttribute('opacity')).toBe(false);
    expect(el.querySelectorAll('circle')).toHaveLength(1);
  });

  it('switches from the arc to the solid ring in place when flow ends', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    const props = $state({ state: 'working', flow: true });
    mounted = mount(StateOrb, { target: host, props } as never) as Record<string, unknown>;
    await tick();
    expect(host.querySelector('.spin')).not.toBeNull();
    props.flow = false;
    await tick();
    expect(host.querySelector('.spin')).toBeNull();
    expect(host.querySelector('circle.solid')).not.toBeNull();
    expect(host.querySelector('svg.orb')!.classList.contains('flow')).toBe(false);
  });

  // Chromium composites no animation of an SVG element, the outer <svg> included: an HTML box around it is what turns.
  it('turns an HTML box around the svg, never an element of the svg', async () => {
    const { readFileSync } = await import('node:fs');
    const css = readFileSync('src/lib/components/rail/StateOrb.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
    const spinning = [...css.matchAll(/([^{}]+)\{[^{}]*animation:\s*orb-spin/g)].map((m) => m[1].trim());
    expect(spinning).toEqual(['.turn.live', '.turn.slow']);
    const live = await orb({ state: 'working', flow: true });
    expect(live.parentElement!.tagName).toBe('SPAN');
    expect(live.parentElement!.classList.contains('live')).toBe(true);
    const slow = await orb({ state: 'background' });
    expect(slow.parentElement!.classList.contains('slow')).toBe(true);
    expect((await orb({ state: 'working' })).parentElement!.classList.contains('live')).toBe(false);
  });

  it('never marks another state as flowing', async () => {
    expect((await orb({ state: 'running', flow: true })).classList.contains('flow')).toBe(false);
  });

  // Decision 4 of the core-state UI: under reduced motion the arc stops and stays an arc, and gains a centre dot, so
  // working and idle still differ by shape (it used to close into the solid ring, which read as idle).
  it('under reduced motion keeps the arc still and shows its centre dot', async () => {
    const { readFileSync } = await import('node:fs');
    const css = readFileSync('src/lib/components/rail/StateOrb.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
    const media = css.slice(css.indexOf('@media (prefers-reduced-motion: reduce)'));
    // The background orb (the arc dimmed and slow) stops the same way, with the same dot.
    expect(media).toMatch(/\.orb\.flow \.still-dot,\s*\.orb\[data-s='background'\] \.still-dot\s*\{\s*display:\s*inline;/);
    expect(media).not.toMatch(/stroke-dasharray:\s*none/);
    const el = await orb({ state: 'working', flow: true });
    expect(el.querySelector('.still-dot')).not.toBeNull();
  });
});
