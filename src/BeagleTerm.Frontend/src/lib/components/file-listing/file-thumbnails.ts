/**
 * Thumbnail URLs for a listing's image and video entries.
 *
 * The bytes come from the backend's loopback media server (`MediaServer`): one process-wide token,
 * the file named by `path` and its host by `session`, Range-capable so a video thumbnail reads only
 * its first frames. `view:open` mints that URL for one file; every other file on the same session
 * is the same URL with a different `path` (`assetFileUrl` — how a Markdown document's images load).
 * So a listing pays one round trip per session, not one per tile.
 *
 * Which entries get one is the listing's own presentation category (`image` / a video `media`
 * extension) — a hint for what to TRY. Whether the bytes are really an image is the browser's
 * call: a failed load falls back to the entry's icon.
 */
import { tryRequest } from '$lib/stores/rpc';
import { assetFileUrl } from '$lib/components/viewers/viewer-routing';
import type { FileEntry } from './file-entry';

export type ThumbnailKind = 'image' | 'video';

const VIDEO_EXTENSIONS = new Set(['mp4', 'webm', 'mov', 'm4v', 'ogv', 'mkv']);
/** Formats Chromium does not decode: no point asking for them. */
const UNDECODABLE = new Set(['psd', 'heic', 'tif', 'tiff']);
/** Above this an image thumbnail is not loaded (it would be read whole). */
export const MAX_THUMBNAIL_IMAGE_BYTES = 20 * 1024 * 1024;

/** What kind of thumbnail an entry can show, if any. */
export function thumbnailKind(entry: ThumbnailFile): ThumbnailKind | null {
  if (entry.isDir || !entry.fullPath) return null;
  if (entry.category === 'image') {
    if (UNDECODABLE.has(entry.ext)) return null;
    if (entry.sizeBytes !== null && entry.sizeBytes > MAX_THUMBNAIL_IMAGE_BYTES) return null;
    return 'image';
  }
  if (entry.category === 'media' && VIDEO_EXTENSIONS.has(entry.ext)) return 'video';
  return null;
}

/** What a thumbnail needs to know of a file. */
export type ThumbnailFile = Pick<FileEntry, 'fullPath' | 'isDir' | 'category' | 'ext' | 'sizeBytes'>;

/** Where a host keeps what was attached (PasteRpcHandler). */
const ATTACHED = /[\\/]pasted-(?:files|images)[\\/]/;

/** The bytes a size as `formatBytes` writes it stands for, roughly. Null: it says none. */
function bytesOf(size: string): number | null {
  const said = /^(\d+)[\d.,\s]*([KMGT]?)i?B$/i.exec(size.trim());
  return said ? Number(said[1]) * 1024 ** ' KMGT'.indexOf(said[2].toUpperCase() || ' ') : null;
}

/** The picture a file attached to a chat message is, by its name; null for any other file, and for one that lies elsewhere. */
export function attachedPicture(path: string, name: string, size: string): ThumbnailFile | null {
  if (!ATTACHED.test(path)) return null;
  const sizeBytes = bytesOf(size);
  if (sizeBytes === null || sizeBytes > MAX_THUMBNAIL_IMAGE_BYTES) return null;
  const ext = /\.(png|jpe?g|gif|webp|bmp)$/i.exec(name)?.[1].toLowerCase();
  return ext ? { fullPath: path, isDir: false, category: 'image', ext, sizeBytes } : null;
}

const bases = new Map<string, Promise<string | null>>();

function keyFor(sessionManagerId: string | null | undefined): string {
  return sessionManagerId || 'local';
}

/**
 * The media server's URL for one file of this session, minted once per session and cached.
 * Null when the backend offers none (then there are no thumbnails, and nothing is retried until
 * `forgetThumbnailBase`).
 */
function baseFor(samplePath: string, sessionManagerId: string | null | undefined): Promise<string | null> {
  const key = keyFor(sessionManagerId);
  let base = bases.get(key);
  if (!base) {
    base = tryRequest<{ fileUrl?: string | null; exists?: boolean }>(
      'view:open',
      { path: samplePath, sessionId: sessionManagerId ?? undefined },
      { resultTypes: ['view:info'], errorTypes: [], timeoutMs: 10_000 }
    ).then((outcome) => {
      const url = outcome.ok && typeof outcome.value.fileUrl === 'string' ? outcome.value.fileUrl : null;
      // A failed probe is not cached: the next thumbnail asks again.
      if (!url) bases.delete(key);
      return url;
    });
    bases.set(key, base);
  }
  return base;
}

/** The thumbnail URL for `entry`, or null when it has none. */
export async function thumbnailUrl(entry: ThumbnailFile, sessionManagerId: string | null | undefined): Promise<string | null> {
  if (!thumbnailKind(entry)) return null;
  const base = await baseFor(entry.fullPath, sessionManagerId);
  return base ? assetFileUrl(entry.fullPath, sessionManagerId, base) : null;
}

/**
 * A thumbnail failed to load: the cached URL may be from a backend that has since restarted
 * (a new port and token). The next request mints a fresh one.
 */
export function forgetThumbnailBase(sessionManagerId: string | null | undefined): void {
  bases.delete(keyFor(sessionManagerId));
}

/** Test hook. */
export function resetThumbnailBasesForTests(): void {
  bases.clear();
}
