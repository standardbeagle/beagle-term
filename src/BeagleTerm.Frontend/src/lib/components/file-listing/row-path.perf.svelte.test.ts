// @vitest-environment happy-dom
/**
 * Measurement of the frontend half of a large `ls` (reported, not asserted beyond correctness): the work the page
 * does per flush of buffered rows, replayed at the store's force-flush size, at 2,000 and 10,000 rows.
 * Per flush it is: `appendCappedOutputs` (the execution's outputs), the ExecutionBlock grouping (one objects array),
 * and the listing's `baseEntries` + `rootEntries` (every row through `toFileEntry`, then sorted).
 *
 * Run: `tman vitest` prints `ROWBENCH-FE` lines (or `pnpm vitest run row-path.perf`).
 */
import { describe, it, expect, vi } from 'vitest';

// Client reactivity (the node condition resolves svelte's server build, where effects never run).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync } from 'svelte';
import type { ObjectData, TerminalOutput } from '$lib/types';
import { appendCappedOutputs } from '$lib/stores/execution-output-cap';
import { FileListingState } from './file-listing-state.svelte';

function row(i: number): ObjectData {
  const name = `file-${String(i).padStart(5, '0')}.txt`;
  return {
    id: `pb-${i}`,
    typeName: 'PsBash.LsEntry',
    displayName: name,
    kind: 'fileEntry',
    path: `/work/bench/${name}`,
    columns: [{ name: 'Name' }],
    properties: {
      Name: name, FullPath: `/work/bench/${name}`, SizeBytes: i, Permissions: '-rw-r--r--',
      Owner: 'beagle', Group: 'beagle', LastModified: '2026-11-30T10:00:00'
    }
  } as unknown as ObjectData;
}

function objectsOf(outputs: readonly TerminalOutput[]): ObjectData[] {
  const out: ObjectData[] = [];
  for (const o of outputs) if (o.type === 'object') out.push(o.data);
  return out;
}

function replay(rows: number, flushSize: number) {
  let outputs: readonly TerminalOutput[] = [];
  let current = $state.raw<ObjectData[]>([]);
  const state = new FileListingState(() => current, () => undefined);
  // Read inside an effect, as a mounted listing does.
  let seen = 0;
  const stop = $effect.root(() => { $effect(() => { seen = state.rootEntries.length; }); });
  let append = 0, group = 0, listing = 0, flushes = 0;
  for (let at = 0; at < rows; at += flushSize) {
    const items: TerminalOutput[] = [];
    for (let i = at; i < Math.min(rows, at + flushSize); i++) items.push({ type: 'object', data: row(i) });
    let t = performance.now();
    outputs = appendCappedOutputs(outputs, items);
    append += performance.now() - t;
    t = performance.now();
    const objects = objectsOf(outputs);
    current = objects;
    group += performance.now() - t;
    t = performance.now();
    flushSync();
    expect(seen).toBe(objects.length);
    listing += performance.now() - t;
    flushes++;
  }
  stop();
  return { append, group, listing, flushes };
}

describe('row path (frontend) perf probe', () => {
  for (const rows of [2000, 10000]) {
    it(`replays ${rows} rows`, () => {
      const r = replay(rows, 500);
      const total = r.append + r.group + r.listing;
      console.log(`ROWBENCH-FE rows=${rows} flushes=${r.flushes} appendMs=${r.append.toFixed(0)} ` +
        `groupMs=${r.group.toFixed(0)} listingMs=${r.listing.toFixed(0)} totalMs=${total.toFixed(0)}`);
    });
  }
});
