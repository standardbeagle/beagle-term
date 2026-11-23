// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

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
import { railSources } from './rail-sources';
import type { AgentChatSlot } from './desktop-overlay.svelte';

/**
 * The overlay manager registers a desktop's chats from wherever an overlay is first asked for —
 * App.svelte does it inside a template `{@const}`. A state write there throws
 * `state_unsafe_mutation`, which failed every page load; registration must be safe from a
 * derived and still wake the rail's readers.
 */
describe('railSources chat registration', () => {
  afterEach(() => railSources.reset());

  const slots = [{ id: 'c1' }] as unknown as AgentChatSlot[];

  it('registering from inside a $derived does not throw, reads at once, and wakes readers', async () => {
    let seen: readonly AgentChatSlot[] = [];
    let runs = 0;
    let dispose: (() => void) | null = null;
    const cleanup = $effect.root(() => {
      const registered = $derived.by(() => {
        dispose = railSources.registerChats('d1', () => slots);
        return railSources.slotsOf('d1').length;
      });
      $effect(() => {
        runs++;
        seen = railSources.slotsOf('d1');
      });
      $effect(() => {
        void registered;
      });
    });
    try {
      flushSync();
      // Readable synchronously, inside the same derived.
      expect(railSources.slotsOf('d1')).toBe(slots);
      // The reader that ran before the registration landed wakes when the mark is published.
      await Promise.resolve();
      flushSync();
      expect(seen).toBe(slots);
      const before = runs;

      dispose!();
      expect(railSources.slotsOf('d1')).toEqual([]);
      await Promise.resolve();
      flushSync();
      expect(runs).toBeGreaterThan(before);
      expect(seen).toEqual([]);
    } finally {
      cleanup();
    }
  });

  it('allSlots lists registrations and reset drops a pending mark', async () => {
    railSources.registerChats('d2', () => slots);
    expect([...railSources.allSlots()]).toEqual([['d2', slots]]);
    railSources.reset();
    await Promise.resolve();
    expect([...railSources.allSlots()]).toEqual([]);
  });
});
