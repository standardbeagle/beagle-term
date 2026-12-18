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

describe('StateRing motion: a running light is work, a throb is an alarm', () => {
  it('carries no alert of its own, and says when its host wants a still ring', async () => {
    const el = await ring({ state: 'working' });
    expect(el.hasAttribute('data-alert')).toBe(false);
    expect(el.hasAttribute('data-still')).toBe(false);
    unmount(mounted!);
    mounted = null;
    host?.remove();
    expect((await ring({ state: 'working', still: true })).hasAttribute('data-still')).toBe(true);
  });

  it('throbs over any state when its host raises an alert', async () => {
    expect((await ring({ state: 'working', alert: 'hold' })).dataset.alert).toBe('hold');
  });

  it('only the alarm animates the ring itself: no state but needs-input throbs', async () => {
    const { readFileSync } = await import('node:fs');
    const css = readFileSync('src/lib/components/StateRing.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
    const throbbing = [...css.matchAll(/([^{}]+)\{[^{}]*animation: ring-attention/g)].map((m) => m[1].trim());
    expect(throbbing).toEqual([".state-ring[data-state='needs-input']", '.state-ring[data-alert]']);
    const spinning = [...css.matchAll(/([^{}]+)\{[^{}]*animation: ring-spin/g)].map((m) => m[1].trim());
    expect(spinning).toEqual([".state-ring[data-state='working']:not([data-still])::before"]);
  });

  it('costs nothing between frames at idle: the pulse ends, and the spin is a transform', async () => {
    const { readFileSync } = await import('node:fs');
    const css = readFileSync('src/lib/components/StateRing.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
    // A question left for an hour pulses a few times, then holds its loud end — never every frame for the hour.
    expect(css).not.toMatch(/ring-attention[^;]*infinite/);
    // The arc turns by transform (composited), never by an animated custom property inside a gradient (main-thread raster).
    expect(css).not.toContain('@property');
    expect(css).toMatch(/@keyframes ring-spin\s*\{\s*to\s*\{\s*transform:[^}]*rotate\(360deg\)/);
  });
});

describe('StateRing: when the light stops, a solid border in the state colour', () => {
  async function css(): Promise<string> {
    const { readFileSync } = await import('node:fs');
    return readFileSync('src/lib/components/StateRing.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
  }

  /** The declarations of the rule whose selector is exactly `selector` (outside any @media). */
  function rule(source: string, selector: string): string {
    const top = source.replace(/@media[^{]*\{(?:[^{}]*\{[^{}]*\})*[^{}]*\}/g, '');
    const m = [...top.matchAll(/([^{}]+)\{([^{}]*)\}/g)].find((r) => r[1].trim() === selector);
    if (!m) throw new Error(`no rule ${selector}`);
    return m[2];
  }

  it('leaves working for ready on the same element: no arc, the ready state on the ring', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    const props = $state({ state: 'working' as string });
    mounted = mount(StateRing, { target: host, props } as never) as Record<string, unknown>;
    await tick();
    const el = host.querySelector<HTMLElement>('.state-ring')!;
    expect(el.dataset.state).toBe('working');
    props.state = 'ready';
    await tick();
    expect(host.querySelector<HTMLElement>('.state-ring')).toBe(el);
    expect(el.dataset.state).toBe('ready');
    expect(el.hasAttribute('data-still')).toBe(false);
    expect(host.textContent).toContain('Ready');
  });

  it('draws the resting states of an icon or card at full strength, and keeps a pane quiet', async () => {
    const c = await css();
    expect(rule(c, ".state-ring[data-state='ready']:not([data-still]):not([data-alert])")).toMatch(/--ring-color:\s*var\(--accent-green\);/);
    expect(rule(c, ".state-ring[data-state='stalled']:not([data-still]):not([data-alert])")).toMatch(/--ring-color:\s*var\(--accent-yellow, var\(--accent-orange\)\);/);
    expect(rule(c, ".state-ring[data-state='ready'][data-still]:not([data-alert])")).toMatch(/30%/);
  });

  it('changes state at once: nothing fades, and only working has an arc', async () => {
    const c = await css();
    expect(c).not.toMatch(/transition:/);
    const arcs = [...c.matchAll(/([^{}]+)\{[^{}]*conic-gradient/g)].map((m) => m[1].trim());
    expect(arcs).toEqual([".state-ring[data-state='working']:not([data-still])::before"]);
  });

  it('under reduced motion shows no frozen arc: working is a solid border too', async () => {
    const c = await css();
    const media = c.slice(c.indexOf('@media (prefers-reduced-motion: reduce)'));
    expect(media).toMatch(/\.state-ring\[data-state='working'\]::before\s*\{\s*display:\s*none;/);
    expect(media).toMatch(/\.state-ring\[data-state='working'\]:not\(\[data-still\]\):not\(\[data-alert\]\)\s*\{[^}]*mask:\s*none;[^}]*--ring-color:\s*var\(--accent-blue\);/);
  });
});
