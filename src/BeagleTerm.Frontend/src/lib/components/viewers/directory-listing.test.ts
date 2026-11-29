import { describe, it, expect } from 'vitest';
import { directoryObjects } from './directory-listing';
import { toFileEntry, isFileKind } from '../file-listing/file-entry';

const NOW = Date.parse('2026-11-29T12:00:00Z');

describe('directoryObjects', () => {
  const rows = directoryObjects([
    { name: 'tour.webm', path: '/p/promo/tour.webm', kind: 'file', size: 4_200_000, mtime: '2026-11-29T11:00:00.0000000Z' },
    { name: 'assets', path: '/p/promo/assets', kind: 'dir', size: 0, mtime: '2026-11-29T10:00:00.0000000Z' },
    { name: 'latest', path: '/p/promo/latest', kind: 'symlink', size: 0, mtime: '2026-11-29T10:00:00.0000000Z' }
  ]);

  it('is a file listing, directories first', () => {
    expect(rows.every((r) => isFileKind(r.kind))).toBe(true);
    expect(rows.map((r) => r.displayName)).toEqual(['assets', 'latest', 'tour.webm']);
  });

  it('reads as ls rows: a directory expands on its path, a file has its size and a View action', () => {
    const dir = toFileEntry(rows[0], NOW);
    expect(dir.isDir).toBe(true);
    expect(dir.listPath).toBe('/p/promo/assets');
    const file = toFileEntry(rows[2], NOW);
    expect(file.isDir).toBe(false);
    expect(file.sizeBytes).toBe(4_200_000);
    expect(file.fullPath).toBe('/p/promo/tour.webm');
    expect(file.actions.map((a) => a.actionType)).toEqual(['view', 'edit']);
    expect(toFileEntry(rows[1], NOW).isLink).toBe(true);
  });
});
