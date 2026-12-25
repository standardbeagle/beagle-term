// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, tick, unmount } from 'svelte';
import SurfaceFrame from './SurfaceFrame.svelte';
import { frameFocus } from './frame-focus';

let mounted: Record<string, unknown> | null = null;
afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

describe('a page put in the place of another', () => {
  const page = (n: number) => `<p>${n}</p><script>void ${n}</script>`;

  it.each([true, false])('has the keyboard only if the user was in the one before (%s)', async (inside) => {
    const terminal = document.body.appendChild(document.createElement('textarea'));
    const props = $state({ html: page(1), title: 'A page' });
    mounted = mount(SurfaceFrame, { target: document.body, props });
    await tick();
    const first = document.querySelector('iframe')!;
    terminal.focus();
    if (inside) frameFocus.enter(first);

    props.html = page(2);
    await tick();
    const next = document.querySelector('iframe')!;
    expect(next, 'the page was not loaded anew').not.toBe(first);
    expect(document.activeElement).toBe(inside ? next : terminal);
  });
});
