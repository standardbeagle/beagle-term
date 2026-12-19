// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL tabs; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
import { mount, unmount, tick, createRawSnippet } from 'svelte';
import SwipeTabs from './SwipeTabs.svelte';

describe('tabs you swipe between', () => {
  let app: Record<string, unknown> | null = null;
  afterEach(() => {
    if (app) unmount(app);
    document.body.innerHTML = '';
  });

  it('a tap shows its tab once: the scroll there never shows the tabs it passes, and a finger takes over', async () => {
    app = mount(SwipeTabs, {
      target: document.body,
      props: {
        tabs: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }, { id: 'c', label: 'C' }],
        panel: createRawSnippet(() => ({ render: () => '<p>x</p>' })), testid: 't'
      }
    } as never) as Record<string, unknown>;
    await tick(); // bind:this
    const track = document.querySelector<HTMLElement>('[data-testid="t-track"]')!;
    Object.defineProperty(track, 'clientWidth', { value: 100 });
    track.scrollTo = (() => {}) as never;
    const at = async (x: number) => {
      track.scrollLeft = x;
      track.dispatchEvent(new Event('scroll'));
      await tick();
      return document.querySelector('[aria-selected="true"]')!.getAttribute('data-tab');
    };
    document.querySelector<HTMLElement>('[data-tab="c"]')!.click();
    await tick();
    expect([await at(5), await at(100), await at(200)]).toEqual(['c', 'c', 'c']);
    // Arrived: a swipe is followed again.
    expect(await at(100)).toBe('b');
    // A finger on the way stops the tap's claim.
    document.querySelector<HTMLElement>('[data-tab="c"]')!.click();
    track.dispatchEvent(new Event('touchstart', { bubbles: true }));
    expect(await at(0)).toBe('a');
  });
});
