// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach } from 'vitest';

// Client reactivity, or the SvelteMap marks notify nobody and the test proves nothing.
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
import { flushSync } from 'svelte';
import { processActivity } from './process-activity.svelte';

/**
 * At dozens to hundreds of terminals, what one push costs the page is the readers it wakes. A push used to replace the
 * whole per-process record, so every card, row and ring that read ANY terminal re-derived on every other terminal's
 * push — O(terminals) per event, O(terminals²) a second. One push now wakes the readers of its own terminal.
 */
describe('one terminal\'s push wakes that terminal\'s readers, and no one else\'s', () => {
  beforeEach(() => processActivity.reset());

  it('re-runs one reader of fifty for a push about one terminal', () => {
    const n = 50;
    for (let i = 0; i < n; i++) processActivity.apply({ processId: `p${i}`, state: 'working' });
    const runs = new Array<number>(n).fill(0);
    const stop = $effect.root(() => {
      for (let i = 0; i < n; i++) {
        $effect(() => {
          processActivity.get(`p${i}`);
          runs[i]++;
        });
      }
    });
    flushSync();
    runs.fill(0);

    processActivity.apply({ processId: 'p7', state: 'idle' });
    flushSync();
    expect(runs[7]).toBe(1);
    expect(runs.reduce((a, b) => a + b, 0)).toBe(1);

    // A terminal it had never heard of is news to its own reader only, too.
    processActivity.apply({ processId: 'p-new', state: 'working' });
    flushSync();
    expect(runs.reduce((a, b) => a + b, 0)).toBe(1);
    stop();
  });
});
