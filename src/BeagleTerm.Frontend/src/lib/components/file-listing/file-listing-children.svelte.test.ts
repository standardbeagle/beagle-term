// @vitest-environment happy-dom
/**
 * Expanding a folder asks the producing session for its children. The viewer's file tree asks for trimmed rows
 * (`rows: 'listing'`, about half the bytes of a full row); a Get-ChildItem listing in a block asks for full ones,
 * because its info panel shows every member.
 */
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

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
  path: '/srv/x/src',
  isExpandable: true,
  columns: [{ name: 'Name' }],
  properties: { Name: 'src', FullName: '/srv/x/src' }
} as unknown as ObjectData;

const kid = (path: string, id: string, isDir = false) => ({
  id, typeName: 'x', displayName: path.split('/').pop(), kind: isDir ? 'directoryInfo' : 'fileInfo', path, isExpandable: isDir, properties: {}
}) as unknown as ObjectData;
const answer = (...children: ObjectData[]) => ({ ok: true, value: { children } });

describe('FileListingState.showUploaded', () => {
  beforeEach(() => { tryRequest.mockReset(); });

  it('reads an opened folder again, and what is open inside it, and keeps the rows it had', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    const top = ls.baseEntries[0];
    tryRequest.mockResolvedValueOnce(answer(kid('/srv/x/src/lib', 'k1', true)));
    await ls.toggleExpand(top);
    tryRequest.mockResolvedValueOnce(answer(kid('/srv/x/src/lib/a.ts', 'k2')));
    await ls.toggleExpand(ls.childrenOf(top)![0]);

    tryRequest.mockImplementation(async (_type: string, p: { path: string }) => p.path === '/srv/x/src'
      ? answer(kid('/srv/x/src/lib', 'n1', true), kid('/srv/x/src/new.ts', 'n2'))
      : answer(kid('/srv/x/src/lib/a.ts', 'n3'), kid('/srv/x/src/lib/b.ts', 'n4')));
    await ls.showUploaded('/srv/x/src', ['lib', 'new.ts'], false);

    expect(ls.visibleRows.map((r) => r.entry.id)).toEqual(['d-1', 'k1', 'k2', 'n4', 'n2']);
    expect(ls.baseEntries).toHaveLength(1);
  });

  it('does not let an answer from before the upload hide the new file', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    const top = ls.baseEntries[0];
    tryRequest.mockResolvedValueOnce(answer());
    await ls.loadChildren(top);
    let late = (_: unknown) => {};
    tryRequest.mockReturnValueOnce(new Promise((r) => { late = r; }));
    const before = ls.showUploaded('/srv/x/src', ['one.ts'], false);
    tryRequest.mockResolvedValueOnce(answer(kid('/srv/x/src/one.ts', 'n1'), kid('/srv/x/src/two.ts', 'n2')));
    await ls.showUploaded('/srv/x/src', ['two.ts'], false);
    late(answer(kid('/srv/x/src/one.ts', 'n1')));
    await before;
    expect(ls.childrenOf(top)!.map((e) => e.id)).toEqual(['n1', 'n2']);
  });

  it('asks again when an answer from before the upload comes for a folder being opened', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    const top = ls.baseEntries[0];
    let late = (_: unknown) => {};
    tryRequest.mockReturnValueOnce(new Promise((r) => { late = r; }));
    const opening = ls.loadChildren(top);
    tryRequest.mockResolvedValue(answer(kid('/srv/x/src/one.ts', 'n1')));
    await ls.showUploaded('/srv/x/src', ['one.ts'], false);
    late(answer());
    await opening;
    expect(ls.childrenOf(top)!.map((e) => e.id)).toEqual(['n1']);
  });

  it('reads what is open again when the owner reads the directory itself', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    const top = ls.baseEntries[0];
    tryRequest.mockResolvedValueOnce(answer());
    await ls.loadChildren(top);
    tryRequest.mockResolvedValueOnce(answer(kid('/srv/x/src/one.ts', 'n1')));
    await ls.readOpenAgain(['src']);
    expect(ls.childrenOf(top)!.map((e) => e.id)).toEqual(['n1']);
  });

  it('shows a file in the view it was sent from, not in the one that took its place', async () => {
    let view = 'stage-0';
    const ls = new FileListingState(() => [folder], () => 'sm-1', () => ({}), () => undefined, () => view);
    tryRequest.mockResolvedValue(answer(kid('/srv/x/new.ts', 'n1')));
    const origin = ls.uploadOrigin();
    view = 'stage-1';
    await ls.showUploaded('/srv/x', ['new.ts'], true, origin);
    expect(ls.baseEntries).toHaveLength(1);
    expect(new FileListingState(() => [folder], () => 'sm-1', () => ({}), () => undefined, () => 'stage-0').baseEntries).toHaveLength(2);
  });

  it('an older answer does not put back the row of a file that was sent again', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    let late = (_: unknown) => {};
    tryRequest.mockReturnValueOnce(new Promise((r) => { late = r; }));
    const first = ls.showUploaded('/srv/x', ['new.ts'], true);
    tryRequest.mockResolvedValueOnce(answer({ ...kid('/srv/x/new.ts', 'n2'), properties: { Length: 5000 } } as ObjectData));
    await ls.showUploaded('/srv/x', ['new.ts'], true);
    late(answer({ ...kid('/srv/x/new.ts', 'n1'), properties: { Length: 100 } } as ObjectData));
    await first;
    expect(ls.baseEntries[1].obj.properties.Length).toBe(5000);
  });

  describe('while the shell is busy', () => {
    beforeEach(() => { vi.useFakeTimers(); });
    afterEach(() => { vi.useRealTimers(); });
    const busy = { ok: false, error: { code: 'backend', message: 'busy' } };

    it('shows the file once the shell answers', async () => {
      const ls = new FileListingState(() => [folder], () => 'sm-1');
      tryRequest.mockResolvedValueOnce(busy).mockResolvedValueOnce(busy).mockResolvedValue(answer(kid('/srv/x/new.ts', 'n1')));
      const shown = ls.showUploaded('/srv/x', ['new.ts'], true);
      await vi.runAllTimersAsync();
      await shown;
      expect(ls.baseEntries.map((e) => e.id)).toEqual(['d-1', 'n1']);
    });

    it('stays as it was when it never does', async () => {
      const ls = new FileListingState(() => [folder], () => 'sm-1');
      tryRequest.mockResolvedValue(busy);
      const shown = ls.showUploaded('/srv/x', ['new.ts'], true);
      await vi.runAllTimersAsync();
      await shown;
      expect(ls.baseEntries).toHaveLength(1);
      expect(tryRequest).toHaveBeenCalledTimes(6);
    });
  });
});

describe('FileListingState.loadChildren', () => {
  beforeEach(() => {
    tryRequest.mockReset();
    tryRequest.mockResolvedValue({ ok: true, value: { children: [] } });
  });

  it('asks for trimmed rows when the listing is a file tree', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1', () => ({}), () => 'listing');
    await ls.loadChildren(toFileEntry(folder, 0));
    expect(tryRequest).toHaveBeenCalledWith('sm:children',
      { path: '/srv/x/src', sessionManagerId: 'sm-1', rows: 'listing' }, expect.anything());
  });

  it('asks for full rows otherwise', async () => {
    const ls = new FileListingState(() => [folder], () => 'sm-1');
    await ls.loadChildren(toFileEntry(folder, 0));
    expect(tryRequest).toHaveBeenCalledWith('sm:children',
      { path: '/srv/x/src', sessionManagerId: 'sm-1' }, expect.anything());
  });
});
