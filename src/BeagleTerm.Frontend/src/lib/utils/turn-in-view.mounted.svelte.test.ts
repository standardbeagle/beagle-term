// @vitest-environment happy-dom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick, type Component } from 'svelte';
import StateRing from '$lib/components/StateRing.svelte';
import StateOrb from '$lib/components/rail/StateOrb.svelte';

// The marks whose element outlives the state change (the masked ring, the orb): the one that asks for the user must
// not inherit the stillness of the working one it was a moment ago.
let report: (entries: { target: Element; isIntersecting: boolean }[]) => void;
const watched = new Set<Element>();
beforeAll(() => {
  vi.stubGlobal('IntersectionObserver', class {
    constructor(cb: typeof report) { report = cb; }
    observe(el: Element) { watched.add(el); }
    unobserve(el: Element) { watched.delete(el); }
  });
});

let mounted: Record<string, unknown> | null = null;
afterEach(() => { if (mounted) unmount(mounted); mounted = null; document.body.replaceChildren(); });

describe('a mark that asks while it is out of view', () => {
  it.each([
    ['ring', StateRing as Component, '.state-ring', { state: 'working' }, 'needs-input'],
    ['orb', StateOrb as Component, 'svg.orb', { state: 'working', flow: true, halo: true }, 'needs'],
  ])('%s: is watched while it turns, and moves again as soon as it asks', async (_name, component, selector, initial, asking) => {
    const props = $state<Record<string, unknown>>({ ...initial });
    mounted = mount(component, { target: document.body, props } as never) as Record<string, unknown>;
    await tick();
    const el = document.querySelector(selector)!;
    expect(watched.has(el)).toBe(true);
    report([{ target: el, isIntersecting: false }]);
    expect(el.hasAttribute('data-out-of-view')).toBe(true);

    props.state = asking;
    await tick();
    expect(document.querySelector(selector)).toBe(el);
    expect(watched.has(el)).toBe(false);
    report([{ target: el, isIntersecting: false }]);
    expect(el.hasAttribute('data-out-of-view')).toBe(false);
  });
});
