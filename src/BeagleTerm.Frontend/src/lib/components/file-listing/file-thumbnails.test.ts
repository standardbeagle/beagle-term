import { describe, it, expect, vi, beforeEach } from 'vitest';
import type { ObjectData } from '$lib/types';

const tryRequest = vi.fn();
vi.mock('$lib/stores/rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));

import { toFileEntry } from './file-entry';
import {
  thumbnailKind, thumbnailUrl, forgetThumbnailBase, resetThumbnailBasesForTests, MAX_THUMBNAIL_IMAGE_BYTES
} from './file-thumbnails';

function file(name: string, length = 1000, dir = '/srv/pics') {
  return toFileEntry({
    id: name, typeName: 'System.IO.FileInfo', displayName: name, kind: 'fileInfo',
    properties: { Name: name, FullName: `${dir}/${name}`, Length: length, Mode: '-a---' }
  } as unknown as ObjectData, Date.now());
}

const BASE = 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fpics%2Fa.png&session=sm-1';

describe('file thumbnails', () => {
  beforeEach(() => {
    resetThumbnailBasesForTests();
    tryRequest.mockReset();
    tryRequest.mockResolvedValue({ ok: true, value: { fileUrl: BASE, exists: true } });
  });

  it('tries images and videos, never documents, folders, undecodable or huge images', () => {
    expect(thumbnailKind(file('a.png'))).toBe('image');
    expect(thumbnailKind(file('b.webp'))).toBe('image');
    expect(thumbnailKind(file('c.mp4'))).toBe('video');
    expect(thumbnailKind(file('d.mp3'))).toBeNull();
    expect(thumbnailKind(file('e.txt'))).toBeNull();
    expect(thumbnailKind(file('f.psd'))).toBeNull();
    expect(thumbnailKind(file('g.png', MAX_THUMBNAIL_IMAGE_BYTES + 1))).toBeNull();
  });

  it('mints one file-server URL per session and derives every other file from it', async () => {
    const a = await thumbnailUrl(file('a.png'), 'sm-1');
    const b = await thumbnailUrl(file('b.jpg'), 'sm-1');
    expect(tryRequest).toHaveBeenCalledTimes(1);
    expect(tryRequest.mock.calls[0][0]).toBe('view:open');
    expect(tryRequest.mock.calls[0][1]).toMatchObject({ sessionId: 'sm-1' });
    expect(a).toContain('/m/tok/session-file');
    expect(new URL(b!).searchParams.get('path')).toBe('/srv/pics/b.jpg');
    expect(new URL(b!).searchParams.get('session')).toBe('sm-1');
  });

  it('asks again for another session, and after a load failure forgets the cached URL', async () => {
    await thumbnailUrl(file('a.png'), 'sm-1');
    await thumbnailUrl(file('a.png'), 'sm-2');
    expect(tryRequest).toHaveBeenCalledTimes(2);
    forgetThumbnailBase('sm-1');
    await thumbnailUrl(file('a.png'), 'sm-1');
    expect(tryRequest).toHaveBeenCalledTimes(3);
  });

  it('has no thumbnail when the backend offers no file server, and retries next time', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { fileUrl: null } });
    expect(await thumbnailUrl(file('a.png'), 'sm-1')).toBeNull();
    expect(await thumbnailUrl(file('a.png'), 'sm-1')).toContain('/m/tok/');
    expect(tryRequest).toHaveBeenCalledTimes(2);
  });

  it('asks nothing for an entry that cannot have one', async () => {
    expect(await thumbnailUrl(file('notes.txt'), 'sm-1')).toBeNull();
    expect(tryRequest).not.toHaveBeenCalled();
  });
});
