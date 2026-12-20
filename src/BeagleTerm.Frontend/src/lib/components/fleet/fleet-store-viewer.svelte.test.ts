// @vitest-environment happy-dom
import { describe, it, expect, vi } from 'vitest';

// The fleet's viewers start the store inside an effect of theirs (FleetLens). Force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const asked = vi.hoisted(() => [] as unknown[]);
let rev = 0;
vi.mock('$lib/stores/messages', () => ({ on: () => () => {}, send: vi.fn(), onConnectionChange: () => () => {}, discardQueued: vi.fn() }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (type: string, payload: unknown) => {
    if (type === 'fleet:allocation') asked.push(payload);
    return { ok: true, value: { rev: ++rev, instanceId: 'i', machines: [], allocations: [], agents: [] } };
  }
}));

import { flushSync } from 'svelte';
import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';

describe('a viewer that starts the store in an effect', () => {
  it('asks once, and a new snapshot does not start it again', async () => {
    let starts = 0;
    const end = $effect.root(() => {
      $effect(() => { starts++; return starts > 20 ? undefined : fleetAllocationStore.start(); });
    });
    flushSync();
    for (let i = 0; i < 5; i++) await new Promise((r) => setTimeout(r, 1));
    await fleetAllocationStore.refresh();
    flushSync();
    expect(fleetAllocationStore.snapshot!.rev).toBe(2);
    expect(starts).toBe(1);
    expect(asked).toHaveLength(2);
    end();
  });
});
