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
import { pageIn } from '../../../test-setup/program-page';
import SurfaceFrame, { DROPPED_SHOWN_MS } from './SurfaceFrame.svelte';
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

describe('a key the page dropped', () => {
  it('is typed into the field the user was in, once the page let go of the focus', async () => {
    const field = document.body.appendChild(document.createElement('textarea'));
    mounted = mount(SurfaceFrame, { target: document.body, props: { html: '<p>1</p>', title: 'A page' } });
    await tick();
    const frame = document.querySelector('iframe')!;
    const page = pageIn(frame);
    field.focus();
    HTMLElement.prototype.focus.call(frame);
    expect(document.activeElement).toBe(field);
    page.say({ type: 'dropped', age: 0, key: 'a' });
    expect(field.value).toBe('');
    page.say({ type: 'letGo', n: page.told.findLast((m) => m.type === 'letGo')!.n });
    expect(field.value).toBe('a');
    await tick();
    expect(document.querySelector('[data-testid="frame-dropped"]')).toBeNull();
  });
});

describe('a key that reached nobody', () => {
  it('is told until a while after the last one', async () => {
    vi.useFakeTimers();
    try {
      mounted = mount(SurfaceFrame, { target: document.body, props: { html: '<p>1</p>', title: 'A page' } });
      await tick();
      const page = pageIn(document.querySelector('iframe')!);
      const told = async () => {
        await tick();
        return document.querySelector('[data-testid="frame-dropped"]') !== null;
      };
      expect(await told()).toBe(false);
      page.say({ type: 'dropped', age: 0, key: 'ArrowUp' });
      expect(await told()).toBe(true);
      vi.advanceTimersByTime(DROPPED_SHOWN_MS - 1);
      page.say({ type: 'dropped', age: 0, key: 'ArrowUp' });
      vi.advanceTimersByTime(DROPPED_SHOWN_MS - 1);
      expect(await told(), 'the later key had its time cut short').toBe(true);
      vi.advanceTimersByTime(1);
      expect(await told()).toBe(false);

      page.say({ type: 'dropped', age: 0, key: 'ArrowUp' });
      await unmount(mounted);
      mounted = null;
      expect(vi.getTimerCount(), 'a timer is left behind').toBe(0);
    } finally {
      vi.useRealTimers();
    }
  });
});
