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

vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

vi.mock('$lib/stores/rpc', () => ({
  tryRequest: () => Promise.resolve({ ok: true, value: { started: true } }),
  request: () => Promise.resolve({})
}));

import { flushSync, mount, unmount, untrack } from 'svelte';
import DesktopRow from './DesktopRow.svelte';
import { EMPTY_AGGREGATE } from '$lib/utils/rail-nodes';

/**
 * A docked terminal brought back is, for one update, both the shell's and the tile that is about to go: three run,
 * then two again. The second count came from an effect of the first one's update, before another effect's `flushSync`,
 * and Svelte (5.63, 5.64) gives up what an `{#each}` block chose in such an update: the row went on saying
 * "3 running". A count keeps its place in the line, so only its text changes, and that is kept.
 */
describe('a desktop row says the latest count', () => {
  const stops: (() => void)[] = [];
  afterEach(() => { for (const stop of stops.splice(0).reverse()) stop(); });

  const cases = [
    { name: 'running', of: (n: number) => ({ running: n }), now: '2 running', before: '3 running' },
    { name: 'waiting for you', of: (n: number) => ({ needs: n - 1 }), now: '1 needs you', before: '2 need you' }
  ];
  for (const { name, of, now, before } of cases) {
    it(`when the number ${name} changes again while the window is still being updated`, () => {
      const host = document.createElement('div');
      document.body.appendChild(host);
      let n = $state(2);
      const row = mount(DesktopRow, {
        target: host,
        props: {
          desktop: { id: 'd1', name: 'Desktop 1', processes: [{ id: 'p1' }, { id: 'p2' }] },
          isActive: false, canClose: true, collapsed: false, executing: false,
          onActivate: () => {}, onClose: () => {}, onRename: () => {},
          get aggregate() { return { ...EMPTY_AGGREGATE, total: 4, ...of(n) }; }
        }
      } as never);
      stops.push(() => { void unmount(row); host.remove(); });
      stops.push($effect.root(() => {
        $effect(() => { if (n === 3) untrack(() => { n = 2; }); });
        $effect(() => { if (n) flushSync(); });
      }));
      flushSync();
      expect(host.textContent).toContain(now);

      n = 3;
      flushSync();
      expect(n).toBe(2);
      expect(host.textContent).toContain(now);
      expect(host.textContent).not.toContain(before);
    });
  }
});
