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
    expect(host!.textContent).toContain('Needs you');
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
    expect(spinning).toEqual(['.ring-light::before', ".state-ring[data-state='working']:not([data-still]):not([data-lit])::before"]);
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
    expect(host.textContent).toContain('Idle');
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
    expect(arcs).toEqual(['.ring-light::before', ".state-ring[data-state='working']:not([data-still]):not([data-lit])::before"]);
  });

  it('under reduced motion shows no frozen arc: working is a solid border too', async () => {
    const c = await css();
    const media = c.slice(c.indexOf('@media (prefers-reduced-motion: reduce)'));
    expect(media).toMatch(/\.state-ring\[data-state='working'\]::before,\s*\.ring-light\s*\{\s*display:\s*none;/);
    expect(media).toMatch(/\.state-ring\[data-state='working'\]:not\(\[data-still\]\):not\(\[data-alert\]\)\s*\{[^}]*mask:\s*none;[^}]*--ring-color:\s*var\(--accent-blue\);/);
  });
});

describe('StateRing light: unmasked behind an opaque body, turning for as long as the turn is open', () => {
  async function css(): Promise<string> {
    const { readFileSync } = await import('node:fs');
    return readFileSync('src/lib/components/StateRing.svelte', 'utf8').split('<style>')[1].replace(/\/\*[\s\S]*?\*\//g, '');
  }

  function remount() {
    if (mounted) unmount(mounted);
    mounted = null;
    host?.remove();
  }

  it('draws the light behind the content for a host with a body, and marks the ring as lit', async () => {
    const el = await ring({ state: 'working', body: true });
    const light = host!.querySelector<HTMLElement>('.ring-light');
    expect(light).not.toBeNull();
    expect(el.hasAttribute('data-lit')).toBe(true);
    // The light comes first, so it is under the ring in the host.
    expect(host!.firstElementChild).toBe(light);
  });

  it('draws no light without a body, when still, under an alert, or in any other state', async () => {
    for (const props of [{ state: 'working' }, { state: 'working', body: true, still: true },
      { state: 'working', body: true, alert: 'hold' }, { state: 'ready', body: true }, { state: 'needs-input', body: true }]) {
      const el = await ring(props);
      expect(host!.querySelector('.ring-light'), JSON.stringify(props)).toBeNull();
      expect(el.hasAttribute('data-lit')).toBe(false);
      remount();
    }
  });

  it('holds the light still where its host says flow is off', async () => {
    await ring({ state: 'working', body: true, flow: false });
    const light = host!.querySelector<HTMLElement>('.ring-light')!;
    expect(light.dataset.flow).toBe('off');
  });

  it('turns background work slowly and dimmed: a light, never a still ring', async () => {
    const el = await ring({ state: 'working', body: true, background: true });
    const light = host!.querySelector<HTMLElement>('.ring-light')!;
    expect(light).not.toBeNull();
    expect(light.dataset.phase).toBe('background');
    expect(el.hasAttribute('data-still')).toBe(false);
    const c = await css();
    expect(c).toMatch(/\.ring-light\[data-phase='background'\]::before,\s*\.state-ring\[data-phase='background'\]::before\s*\{[^}]*animation-duration:\s*4\.8s;[^}]*opacity:\s*0\.55;/);
  });

  it('has no background phase outside working', async () => {
    const el = await ring({ state: 'ready', background: true });
    expect(el.hasAttribute('data-phase')).toBe(false);
  });

  it('turns from where it stopped when flow comes back, on the same element', async () => {
    host = document.createElement('div');
    document.body.appendChild(host);
    const props = $state({ state: 'working', body: true, flow: false });
    mounted = mount(StateRing, { target: host, props } as never) as Record<string, unknown>;
    await tick();
    const light = host.querySelector<HTMLElement>('.ring-light')!;
    props.flow = true;
    await tick();
    expect(host.querySelector('.ring-light')).toBe(light);
    expect(light.dataset.flow).toBe('on');
  });

  it('turns where its host cannot say: no flow attribute, and no data-animate (the budget knows the ring by its keyframes)', async () => {
    await ring({ state: 'working', body: true });
    const light = host!.querySelector<HTMLElement>('.ring-light')!;
    expect(light.hasAttribute('data-flow')).toBe(false);
    expect(light.hasAttribute('data-animate')).toBe(false);
  });

  it('gives the masked ring the same flow rule', async () => {
    const el = await ring({ state: 'working', flow: false });
    expect(el.dataset.flow).toBe('off');
  });

  it('pauses rather than removes the turn, has no mask, and covers all but a 2 px rim with the host colour', async () => {
    const c = await css();
    expect(c).toMatch(/\.ring-light\[data-flow='off'\]::before,\s*\.state-ring\[data-flow='off'\]::before\s*\{\s*animation-play-state:\s*paused;/);
    const lightRules = [...c.matchAll(/(\.ring-light[^{}]*)\{([^{}]*)\}/g)].map((m) => m[2]).join('');
    expect(lightRules).not.toMatch(/mask/);
    expect(lightRules).toMatch(/z-index:\s*-1/);
    expect(lightRules).toMatch(/overflow:\s*hidden/);
    expect(lightRules).toMatch(/padding:\s*2px;[^}]*background-color:\s*var\(--ring-body/);
    expect(lightRules).toMatch(/background-clip:\s*content-box/);
    // 30 fps on Chromium, smooth elsewhere: the timing is the root's (global.css), never a fixed steps().
    expect(c).toMatch(/animation: ring-spin 1\.6s var\(--ring-turn-timing, linear\) infinite/);
    expect(c).not.toMatch(/steps\(/);
  });
});
