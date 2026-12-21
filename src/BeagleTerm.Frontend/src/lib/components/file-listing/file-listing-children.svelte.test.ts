// @vitest-environment happy-dom
/**
 * Expanding a folder asks the producing session for its children. The viewer's file tree asks for trimmed rows
 * (`rows: 'listing'`, about half the bytes of a full row); a Get-ChildItem listing in a block asks for full ones,
 * because its info panel shows every member.
 */
import { describe, it, expect, vi, beforeEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const tryRequest = vi.fn();
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...args: unknown[]) => tryRequest(...args) }));

import type { ObjectData } from '$lib/types';
import { FileListingState } from './file-listing-state.svelte';
import { toFileEntry } from './file-entry';

const folder = {
  id: 'd-1',
  typeName: 'System.IO.DirectoryInfo',
  displayName: 'src',
  kind: 'directoryInfo',
  path: '/tmp/x/src',
  isExpandable: true,
  columns: [{ name: 'Name' }],
  properties: { Name: 'src', FullName: '/tmp/x/src' }
} as unknown as ObjectData;

describe('FileListingState.loadChildren', () => {
  beforeEach(() => {
    tryRequest.mockReset();
    tryRequest.mockResolvedValue({ ok: true, value: { children: [] } });
  });

  it('asks for trimmed rows when the listing is a file tree', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1', () => ({}), () => 'listing');
    await ls.loadChildren(toFileEntry(folder, 0));
    expect(tryRequest).toHaveBeenCalledWith('sm:children',
      { path: '/tmp/x/src', sessionManagerId: 'sm-1', rows: 'listing' }, expect.anything());
  });

  it('asks for full rows otherwise', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    await ls.loadChildren(toFileEntry(folder, 0));
    expect(tryRequest).toHaveBeenCalledWith('sm:children',
      { path: '/tmp/x/src', sessionManagerId: 'sm-1' }, expect.anything());
  });
});
