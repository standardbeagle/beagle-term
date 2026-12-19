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

  describe('links, which the host follows', () => {
    const linked = directoryObjects([
      { name: 'agents-talk.webm', path: '/p/gallery/agents-talk.webm', kind: 'file', size: 7_340_032,
        mtime: '2026-11-28T09:00:00.0000000Z', link: true, broken: false, linkTarget: '/p/videos/agents-talk.webm' },
      { name: 'clips', path: '/p/gallery/clips', kind: 'dir', size: 0, mtime: '2026-11-28T09:00:00.0000000Z',
        link: true, broken: false, linkTarget: '/p/videos' },
      { name: 'gone.webm', path: '/p/gallery/gone.webm', kind: 'symlink', size: 0,
        mtime: '2026-11-28T09:00:00.0000000Z', link: true, broken: true, linkTarget: '/p/videos/gone.webm' }
    ]);
    const byName = Object.fromEntries(linked.map((o) => [o.displayName, toFileEntry(o, NOW)]));

    it("shows a linked file with its target's size, type and date, plus a link mark", () => {
      const e = byName['agents-talk.webm'];
      expect(e.sizeBytes).toBe(7_340_032);
      expect(e.category).toBe('media');
      expect(e.mtime).toBe(Date.parse('2026-11-28T09:00:00Z'));
      expect(e.isLink).toBe(true);
      expect(e.linkFollowed).toBe(true);
      expect(e.suffix).toBe('@');
      expect(e.actions.map((a) => a.actionType)).toEqual(['view', 'edit']);
      expect(e.obj.properties?.LinkTarget).toBe('/p/videos/agents-talk.webm');
    });

    it('shows a linked folder as a folder that expands', () => {
      const e = byName['clips'];
      expect(e.isDir).toBe(true);
      expect(e.listPath).toBe('/p/gallery/clips');
      expect(e.category).toBe('dir');
    });

    it('shows a broken link as broken, with nothing to open', () => {
      const e = byName['gone.webm'];
      expect(e.isBrokenLink).toBe(true);
      expect(e.category).toBe('broken');
      expect(e.actions).toEqual([]);
    });
  });
});
