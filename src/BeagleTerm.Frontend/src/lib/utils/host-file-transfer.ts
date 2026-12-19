/**
 * Files to and from a terminal's host, the one mechanism the desktop window and the phone share
 * (docs/design/web-client/DESIGN.md, "Files"; the backend's `FileTransferHandler`).
 *
 * ATTACH: a file dropped or pasted into a terminal on the desktop, or chosen with the phone's attach button, is
 * written on the terminal's HOST — where the program in it runs and reads files — and the host answers with its path
 * and the text to type at the prompt (`insert`, already quoted for that host's shells). The caller types `insert`:
 * through the terminal itself on the desktop, through `screen:input` on a phone, where it is judged like every other
 * key the device sends. Nothing here quotes a path or decides where a file goes; the daemon does.
 *
 * DOWNLOAD: a file on the host, in slices, as a Blob the page can save — the phone's way to keep a file. The desktop
 * saves through `transfer:download` instead.
 *
 * Both move in chunks: no hop ever holds a large file as one message, and a paired phone's frames are bounded
 * (the web host's 256 KB per frame). Each request goes to the terminal's host by `route` (its `sessionManagerId`:
 * a session manager's id on the desktop, a remote host's route id on a phone).
 */
import type { RpcOptions, RpcOutcome } from '$lib/stores/rpc';

/** The daemon's cap on a file attached or downloaded (`FileRpcHandler.MaxFileBytes`), checked here to fail at once. */
export const MAX_TRANSFER_BYTES = 50 * 1024 * 1024;

/** Raw bytes per upload chunk: its base64 and the frame around it stay well under a phone's 256 KB frame bound. */
export const UPLOAD_CHUNK_BYTES = 160 * 1024;

/** A correlated request, `rpc.ts`'s `tryRequest` shape (the desktop's own, or a phone transport's). */
export type TryRequest = <T = unknown>(
  method: string,
  payload?: Record<string, unknown>,
  options?: RpcOptions
) => Promise<RpcOutcome<T>>;

/** Where a file was put, and what to type for it. */
export interface AttachedFile {
  /** The absolute path on the host. */
  path: string;
  /** The path as the host says to type it at a prompt (quoted when it must be). */
  insert: string;
  name: string;
  bytes: number;
}

/** A transfer that did not happen, with the host's code when it gave one (`too-large`, `forbidden`, …). */
export class TransferError extends Error {
  constructor(message: string, readonly code: string | null = null) {
    super(message);
    this.name = 'TransferError';
  }
}

function failure(outcome: Extract<RpcOutcome<unknown>, { ok: false }>): TransferError {
  const p = outcome.error.payload;
  const code = p && typeof p === 'object' && typeof (p as Record<string, unknown>).code === 'string'
    ? ((p as Record<string, unknown>).code as string)
    : outcome.error.code;
  return new TransferError(outcome.error.message, code);
}

/** Bytes as plain base64 (no `data:` prefix). */
export function bytesToBase64(bytes: Uint8Array): string {
  let binary = '';
  const step = 0x8000;
  for (let i = 0; i < bytes.length; i += step) binary += String.fromCharCode(...bytes.subarray(i, i + step));
  return btoa(binary);
}

export function base64ToBytes(data: string): Uint8Array {
  const binary = atob(data);
  const out = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) out[i] = binary.charCodeAt(i);
  return out;
}

export interface UploadOptions {
  /** Told after each chunk the host has taken. */
  onProgress?: (sent: number, total: number) => void;
  signal?: AbortSignal;
}

/**
 * Puts `file` on the host `route` names, in chunks, and returns where it went. A failure part-way gives the upload
 * up on the host (best effort: an abandoned one is removed there after ten idle minutes anyway).
 */
export async function attachToHost(
  file: Blob,
  name: string,
  route: Record<string, unknown>,
  tryRequest: TryRequest,
  options: UploadOptions = {}
): Promise<AttachedFile> {
  if (file.size > MAX_TRANSFER_BYTES) {
    throw new TransferError(`It is larger than ${MAX_TRANSFER_BYTES / (1024 * 1024)} MB.`, 'too-large');
  }
  const begun = await tryRequest<{ uploadId?: string }>('files:uploadBegin', { ...route, name: name || 'file', size: file.size });
  if (!begun.ok) throw failure(begun);
  const uploadId = begun.value.uploadId;
  if (!uploadId) throw new TransferError('The host did not open the upload.');

  try {
    for (let offset = 0; offset < file.size; offset += UPLOAD_CHUNK_BYTES) {
      if (options.signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
      const bytes = new Uint8Array(await file.slice(offset, offset + UPLOAD_CHUNK_BYTES).arrayBuffer());
      const sent = await tryRequest('files:uploadChunk', { ...route, uploadId, offset, data: bytesToBase64(bytes) });
      if (!sent.ok) throw failure(sent);
      options.onProgress?.(Math.min(file.size, offset + bytes.length), file.size);
    }
    const ended = await tryRequest<Partial<AttachedFile>>('files:uploadEnd', { ...route, uploadId });
    if (!ended.ok) throw failure(ended);
    const v = ended.value;
    if (!v.path) throw new TransferError('The host did not say where the file went.');
    return { path: v.path, insert: v.insert || v.path, name: v.name || name, bytes: v.bytes ?? file.size };
  } catch (err) {
    void tryRequest('files:uploadAbort', { ...route, uploadId }).catch(() => {});
    throw err instanceof TransferError ? err : new TransferError(err instanceof Error ? err.message : String(err));
  }
}

/**
 * The text a set of attached files puts at the prompt: each one's `insert`, space-separated, with a space after so
 * the next word the user types is a new argument. What Claude Code and a shell both read as file arguments.
 */
export function insertTextFor(files: readonly AttachedFile[]): string {
  return files.length ? files.map((f) => f.insert).join(' ') + ' ' : '';
}

interface DownloadSlice {
  path?: string;
  name?: string;
  mimeType?: string;
  offset?: number;
  size?: number;
  totalSize?: number;
  data?: string;
}

export interface DownloadedFile {
  /** The absolute path on the host it was read from. */
  path: string;
  name: string;
  blob: Blob;
}

/**
 * Reads a file from the host, in slices, as a Blob. `path` may be as a terminal printed it when `processId` names
 * the terminal: its host decides which file that is (`process.resolvePath`), as for a click on the desktop.
 */
export async function downloadFromHost(
  path: string,
  route: Record<string, unknown>,
  tryRequest: TryRequest,
  options: { processId?: string | null; onProgress?: (got: number, total: number) => void; signal?: AbortSignal } = {}
): Promise<DownloadedFile> {
  const parts: Uint8Array[] = [];
  let offset = 0;
  let total = -1;
  let resolved = path;
  let name = path.split(/[\\/]/).filter(Boolean).pop() || 'download';
  let mimeType = 'application/octet-stream';
  for (;;) {
    if (options.signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
    // The first slice names the path as printed (and the terminal); later ones the file the host resolved it to.
    const first = offset === 0;
    const outcome = await tryRequest<DownloadSlice>(
      'files:download',
      { ...route, path: resolved, offset, ...(first && options.processId ? { processId: options.processId } : {}) },
      { timeoutMs: 60_000 }
    );
    if (!outcome.ok) throw failure(outcome);
    const slice = outcome.value;
    if (first) {
      resolved = slice.path || path;
      name = slice.name || name;
      mimeType = slice.mimeType || mimeType;
    }
    total = slice.totalSize ?? 0;
    if (total > MAX_TRANSFER_BYTES) throw new TransferError(`It is larger than ${MAX_TRANSFER_BYTES / (1024 * 1024)} MB.`, 'too-large');
    const bytes = base64ToBytes(slice.data ?? '');
    parts.push(bytes);
    offset += bytes.length;
    options.onProgress?.(offset, total);
    // Done at the end, or when a slice came back empty (the file shrank under the read).
    if (offset >= total || bytes.length === 0) break;
  }
  return { path: resolved, name, blob: new Blob(parts as BlobPart[], { type: mimeType }) };
}

/** Hands a Blob to the browser to save under `name` (an `<a download>` on an object URL). */
export function saveBlob(blob: Blob, name: string, doc: Document = document): void {
  const url = URL.createObjectURL(blob);
  const a = doc.createElement('a');
  a.href = url;
  a.download = name;
  a.rel = 'noopener';
  doc.body.appendChild(a);
  a.click();
  a.remove();
  // Long enough for the browser to have started the save.
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

/**
 * The files a drop or paste carries as FILES (not folders — a folder cannot be read in the page; it goes onto a
 * file listing, which copies whole trees). `folders` counts what was left out, so the caller can say so.
 */
export function droppedFiles(data: DataTransfer | null | undefined): { files: File[]; folders: number } {
  const files: File[] = [];
  let folders = 0;
  if (!data?.files) return { files, folders };
  for (let i = 0; i < data.files.length; i++) {
    const entry = data.items?.[i]?.webkitGetAsEntry?.() ?? null;
    if (entry?.isDirectory) folders++;
    else files.push(data.files[i]);
  }
  return { files, folders };
}

// A drop a terminal block attached itself: the pane around it (Terminal.svelte) sees the same event bubble up and
// must not handle it again. Marked rather than stopped, so the pane can still clear its drop overlay.
const claimedDrops = new WeakSet<Event>();

/** Marks a drop as taken by the terminal it landed on. */
export function claimDrop(event: Event): void {
  claimedDrops.add(event);
}

/** Whether a terminal under the pointer already took this drop. */
export function isClaimedDrop(event: Event): boolean {
  return claimedDrops.has(event);
}
