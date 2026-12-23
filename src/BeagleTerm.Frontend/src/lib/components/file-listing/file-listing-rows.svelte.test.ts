// @vitest-environment happy-dom
/**
 * A streaming listing's rows keep their identity from flush to flush. The views render rows with a keyed
 * `{#each}`, which compares items by identity: rows rebuilt on every flush re-ran every rendered row's
 * effects each time the listing grew, which was most of a 10,000-row `ls`'s main-thread time on the page.
 */
import { describe, it, expect, vi } from 'vitest';

// Client reactivity (the node condition resolves svelte's server build, where deriveds never re-run).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync } from 'svelte';
import type { ObjectData } from '$lib/types';
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';
import { FileListingState, type VisibleRow } from './file-listing-state.svelte';

function row(i: number, dir = false): ObjectData {
  const name = `${dir ? 'dir' : 'file'}-${String(i).padStart(4, '0')}`;
  return {
    id: `r-${i}`,
    typeName: 'PsBash.LsEntry',
    displayName: name,
    kind: dir ? 'directoryEntry' : 'fileEntry',
    path: `/work/x/${name}`,
    columns: [{ name: 'Name' }],
    properties: { Name: name, FullPath: `/work/x/${name}`, SizeBytes: i, LastModified: '2026-11-30T10:00:00' }
  } as unknown as ObjectData;
}

describe('FileListingState.visibleRows', () => {
  it('keeps every unchanged row object across a growing listing', () => {
    let current = $state.raw<ObjectData[]>([]);
    const ls = new FileListingState(() => current, () => undefined);
    let rows: VisibleRow[] = [];
    const stop = $effect.root(() => { $effect(() => { rows = ls.visibleRows; }); });

    const all = Array.from({ length: 300 }, (_, i) => row(i));
    current = all.slice(0, 100);
    flushSync();
    const first = rows;
    expect(first).toHaveLength(100);

    current = all.slice(0, 300);
    flushSync();
    expect(rows).toHaveLength(300);
    // All but the old last row are the same objects: its guide went from └── to ├──, and that is all.
    for (let i = 0; i < 99; i++) expect(rows[i]).toBe(first[i]);
    expect(rows[99]).not.toBe(first[99]);
    expect(rows[99].guide).toBe('├── ');
    expect(rows[299].guide).toBe('└── ');

    // A re-sort reorders the same objects (their guides are unchanged away from the ends).
    const before = new Set(rows);
    ls.sort = { key: 'name', desc: true };
    flushSync();
    expect(rows[0].entry.name).toBe('file-0299');
    expect(rows.slice(1, -1).every((r) => before.has(r))).toBe(true);
    stop();
  });

  it('says rows already listed in a newly chosen locale and clock', () => {
    useFormats(resolveFormats({ locale: 'en-US', timeZone: 'America/Chicago', hourCycle: 'h12' }));
    const file = row(1234567);
    file.properties!.LastModified = '2026-12-21T19:55:00Z';
    const ls = new FileListingState(() => [file], () => undefined);
    let rows: VisibleRow[] = [];
    const stop = $effect.root(() => { $effect(() => { rows = ls.visibleRows; }); });
    flushSync();
    expect(rows[0].entry.dateFull).toMatch(/Dec 21, 2026.*1:55\sPM/);

    useFormats(resolveFormats({ locale: 'en-IN', timeZone: 'Asia/Kolkata', hourCycle: 'h23' }));
    flushSync();
    expect(rows[0].entry.dateFull).toMatch(/22 Dec,? 2026.*01:25/);
    stop();
  });
});
