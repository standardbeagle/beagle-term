/**
 * Files to and from an agent's or a terminal's host, the one mechanism the desktop window and the phone share
 * (docs/design/file-transfer.md; the backend's `FileTransferHandler`).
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

/** What is sent: a file, or something that is read like one (`dropped-tree.ts`). */
export interface ByteSource {
  readonly size: number;
  readonly type?: string;
  slice(start: number, end: number): { arrayBuffer(): Promise<ArrayBuffer> };
}

/** Raw bytes per upload chunk: its base64 and the frame around it stay well under a phone's 256 KB frame bound. */
export const UPLOAD_CHUNK_BYTES = 160 * 1024;

/** Names the host: `sessionManagerId`, or nothing for the window's own. A function when the session can get another id during the upload. */
type Route = Record<string, unknown>;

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

/** The code of an upload whose host stayed out of reach. It can go on later (`UploadOptions.resume`). */
export const CONNECTION_LOST = 'connection-lost';

/** The waits between tries while the host does not answer: about two minutes in all, counted anew once a chunk is taken. */
export const RETRY_WAITS_MS: readonly number[] = [1_000, 2_000, 4_000, 8_000, 15_000, 30_000, 30_000, 30_000];

/** Times an upload the host no longer knows is started again. */
const MAX_RESTARTS = 3;

/** A request that got no answer: it may have arrived. Also a session server that is being replaced. */
const NO_ANSWER: ReadonlySet<string> = new Set(['timeout', 'disconnected', 'link-down', 'unreachable', 'upgrading']);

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
  /** Told when the host stops answering (true) and when it answers again (false). */
  onWaiting?: (waiting: boolean) => void;
  signal?: AbortSignal;
  /**
   * The upload this file has on the host. Kept by the caller, a later call with the same object goes on where the last one
   * lost the connection. Without it the upload is given up when it fails.
   */
  resume?: { uploadId: string | null };
  /** The question it is attached to (`question-files.ts`), or `backlog:add` for new work: only that one takes it. */
  forQuestion?: string;
  /** It is a copy on its way into a folder (`placeOnHost`): nobody works with it, and the host clears it away sooner. */
  toPlace?: boolean;
}

/** `ms` later, or at once when `signal` is aborted. */
function pause(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    if (signal?.aborted) return resolve();
    const done = () => {
      clearTimeout(timer);
      signal?.removeEventListener('abort', done);
      resolve();
    };
    const timer = setTimeout(done, ms);
    signal?.addEventListener('abort', done);
  });
}

async function readSlice(file: ByteSource, offset: number): Promise<Uint8Array> {
  const end = Math.min(file.size, offset + UPLOAD_CHUNK_BYTES);
  let bytes: Uint8Array;
  try {
    bytes = new Uint8Array(await file.slice(offset, end).arrayBuffer());
  } catch {
    throw new TransferError('The file changed or can no longer be read. Attach it again.', 'changed');
  }
  if (bytes.length !== end - offset) throw new TransferError('The file changed while it was sent. Attach it again.', 'changed');
  return bytes;
}

/**
 * Puts `file` on the host `route` names, in chunks, and returns where it went. While the host does not answer it waits, asks how
 * far the upload is and goes on from there. An upload the host has forgotten (its session server was replaced) starts again.
 */
export async function attachToHost(
  file: ByteSource,
  name: string,
  route: Route | (() => Route),
  tryRequest: TryRequest,
  options: UploadOptions = {}
): Promise<AttachedFile> {
  const upload = options.resume ?? { uploadId: null };
  const routeNow = () => (typeof route === 'function' ? route() : route);
  let offset = 0;
  // Whether `offset` is only what this side thinks: the host is asked before anything more is sent.
  let unsure = upload.uploadId !== null;
  let misses = 0;
  let restarts = 0;
  let waiting = false;
  const setWaiting = (now: boolean) => {
    if (waiting !== now) options.onWaiting?.((waiting = now));
  };

  const stopIfCancelled = () => {
    if (options.signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
  };
  /** One request. Null when nothing came of it and the upload's place must be asked for. */
  const ask = async <T>(method: string, payload: Record<string, unknown>): Promise<T | null> => {
    stopIfCancelled();
    const outcome = await tryRequest<T>(method, { ...routeNow(), ...payload });
    // Kept before the cancel is looked at, so that an upload the host opened meanwhile is given up too.
    if (method === 'files:uploadBegin' && outcome.ok) upload.uploadId = (outcome.value as { uploadId?: string } | null)?.uploadId ?? null;
    stopIfCancelled();
    if (outcome.ok) {
      setWaiting(false);
      // Only what brings the upload on ends the count: a host that says how far it is and then takes nothing is no help.
      if (method !== 'files:uploadStatus') misses = 0;
      return outcome.value;
    }
    const error = failure(outcome);
    unsure = true;
    if (error.code === 'unknown-upload' || (method === 'files:uploadStatus' && error.code === 'too-old')) {
      if (++restarts > MAX_RESTARTS) throw error;
      upload.uploadId = null;
      return null;
    }
    // Out of step: a chunk whose answer was lost is still being written, or did arrive.
    if (!NO_ANSWER.has(error.code ?? '') && error.code !== 'out-of-step') throw error;
    if (misses >= RETRY_WAITS_MS.length) {
      throw new TransferError('The connection was lost. Retry goes on where it stopped.', CONNECTION_LOST);
    }
    setWaiting(true);
    await pause(RETRY_WAITS_MS[misses++], options.signal);
    return null;
  };

  try {
    for (;;) {
      if (!upload.uploadId) {
        const begun = await ask<{ forAnswer?: boolean }>('files:uploadBegin', {
          name: name || 'file', size: file.size,
          ...(options.toPlace ? { toPlace: true } : {}),
          ...(options.forQuestion ? { for: options.forQuestion, ...(file.type ? { type: file.type } : {}) } : {})
        });
        if (!begun) continue;
        if (!upload.uploadId) throw new TransferError('The host did not open the upload.');
        // An older session server takes the file, and then the answer (or the work) without it.
        if (options.forQuestion && begun.forAnswer !== true) {
          throw new TransferError('BeagleTerm on that computer is older and takes no files here. Update it to attach some.', 'too-old');
        }
        offset = 0;
        unsure = false;
        continue;
      }
      const uploadId = upload.uploadId;
      if (unsure) {
        const status = await ask<{ received?: number }>('files:uploadStatus', { uploadId });
        if (!status) continue;
        if (typeof status.received !== 'number' || status.received > file.size) throw new TransferError('The host did not say how far the upload is.');
        offset = status.received;
        unsure = false;
        options.onProgress?.(offset, file.size);
        continue;
      }
      if (offset < file.size) {
        const bytes = await readSlice(file, offset);
        const sent = await ask('files:uploadChunk', { uploadId, offset, data: bytesToBase64(bytes) });
        if (!sent) continue;
        offset += bytes.length;
        options.onProgress?.(offset, file.size);
        continue;
      }
      const ended = await ask<Partial<AttachedFile>>('files:uploadEnd', { uploadId });
      if (!ended) continue;
      if (!ended.path) throw new TransferError('The host did not say where the file went.');
      return { path: ended.path, insert: ended.insert || ended.path, name: ended.name || name, bytes: ended.bytes ?? file.size };
    }
  } catch (err) {
    const error = err instanceof TransferError ? err : new TransferError(err instanceof Error ? err.message : String(err));
    if (upload.uploadId && !(options.resume && error.code === CONNECTION_LOST)) {
      giveUpUpload(upload.uploadId, routeNow(), tryRequest);
      upload.uploadId = null;
    }
    throw error;
  }
}

export interface PlaceOptions extends Pick<UploadOptions, 'onProgress' | 'signal'> {
  /** As for {@link attachToHost}: with the same object a later call goes on, also in the middle of the unpacking. */
  resume: PlaceResume;
  /** Called right before the host is asked to unpack: from then on files may be in place. */
  onUnpack?: () => void;
}

export interface PlaceResume {
  uploadId: string | null;
  /** The host was asked to unpack it. While this is set it is not sent again: a file that is in place may have been edited. */
  unpacking: boolean;
}

/** The host will never unpack it, or did all it could: Retry has nothing to go on with, and reads the files anew. */
const UPLOAD_USELESS: ReadonlySet<string> = new Set(['cancelled', 'unknown', 'unknown-upload', 'bad-archive', 'bad-name', 'same-name', 'too-many']);

export interface PlacedOnHost {
  /** The folder, as the host names it. */
  path: string;
  files: number;
  bytes: number;
}

/** One request takes as long as the disk does; the host is silent meanwhile. */
const PLACE_TIMEOUT_MS = 120_000;

/** Whether files can go into `targetDir`, asked before anything is read or sent: the folder as the host names it. */
export async function askForPlace(targetDir: string, size: number, route: Route, tryRequest: TryRequest): Promise<string> {
  const outcome = await tryRequest<Partial<PlacedOnHost>>('files:placeTree', { ...route, targetDir, size });
  if (!outcome.ok) throw failure(outcome);
  if (!outcome.value?.path) throw new TransferError('The host did not say where the files go.');
  return outcome.value.path;
}

/**
 * Unpacks `tar` into `folder` on the host. The host holds it whole before the first file is written. A lost answer is asked for again:
 * the host goes on after the last file it placed.
 */
export async function placeOnHost(tar: ByteSource, folder: string, route: () => Route, tryRequest: TryRequest, options: PlaceOptions): Promise<PlacedOnHost> {
  const { resume, signal } = options;
  let keep = false;
  // Whether a request to unpack may have arrived without an answer.
  let asked = resume.unpacking;
  try {
    if (!resume.unpacking) await attachToHost(tar, 'dropped.tar', route, tryRequest, { ...options, toPlace: true });
    if (signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
    resume.unpacking = true;
    options.onUnpack?.();
    for (let misses = 0; ; misses++) {
      const outcome = await tryRequest<Partial<PlacedOnHost>>('files:placeTree', { ...route(), targetDir: folder, uploadId: resume.uploadId },
        { timeoutMs: PLACE_TIMEOUT_MS, signal });
      if (signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
      if (outcome.ok) return { path: outcome.value?.path ?? folder, files: outcome.value?.files ?? 0, bytes: outcome.value?.bytes ?? 0 };
      const error = failure(outcome);
      if (asked && error.code === 'unknown-upload') {
        throw new TransferError(`BeagleTerm on that computer was restarted while it put the files into ${folder}. Look there before you send them again.`, 'unknown');
      }
      if (!NO_ANSWER.has(error.code ?? '')) throw error;
      asked = true;
      if (misses >= RETRY_WAITS_MS.length) throw new TransferError('The connection was lost. Retry goes on where it stopped.', CONNECTION_LOST);
      await pause(RETRY_WAITS_MS[misses], signal);
      if (signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
    }
  } catch (err) {
    const code = err instanceof TransferError ? err.code ?? '' : '';
    keep = code === CONNECTION_LOST || (resume.unpacking && !UPLOAD_USELESS.has(code));
    if (err instanceof TransferError && err.code === 'changed') {
      throw new TransferError('One of the files changed or can no longer be read. Nothing was written; drop them again.', 'changed');
    }
    throw err;
  } finally {
    if (!keep && resume.uploadId) {
      giveUpUpload(resume.uploadId, route(), tryRequest);
      resume.uploadId = null;
    }
    if (!keep) resume.unpacking = false;
  }
}

/** Takes an upload, or the file it became, off the host. Best effort: the host clears away what is left. */
export function giveUpUpload(uploadId: string, route: Record<string, unknown>, tryRequest: TryRequest): void {
  void tryRequest('files:uploadAbort', { ...route, uploadId }).catch(() => {});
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
 * Reads a file from the host into memory, to show it here; never to save it (the phone's `device-download.ts`, the
 * desktop's `save-local.ts`: those take any size and hold one slice). So the caller says how much it will hold. `path` may be as a terminal printed it when `processId` names
 * the terminal: its host decides which file that is (`process.resolvePath`), as for a click on the desktop.
 */
export async function downloadFromHost(
  path: string,
  route: Record<string, unknown>,
  tryRequest: TryRequest,
  options: { maxBytes: number; processId?: string | null; onProgress?: (got: number, total: number) => void; signal?: AbortSignal }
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
    const length = slice.totalSize ?? 0;
    if (length > options.maxBytes) throw new TransferError(`It is larger than ${Math.floor(options.maxBytes / (1024 * 1024))} MB, too large to show here.`, 'too-large-to-show');
    if (!first && length !== total) throw new TransferError('The file changed while it was read. Try again.', 'changed');
    total = length;
    const bytes = base64ToBytes(slice.data ?? '');
    parts.push(bytes);
    offset += bytes.length;
    options.onProgress?.(offset, total);
    // Done at the end, or when a slice came back empty (the file shrank under the read).
    if (offset >= total || bytes.length === 0) break;
  }
  return { path: resolved, name, blob: new Blob(parts as BlobPart[], { type: mimeType }) };
}

/**
 * The files a drop or paste carries as FILES (not folders: those go onto a file listing or a console, which copy
 * whole trees, `dropped-tree.ts`). `folders` counts what was left out, so the caller can say so.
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

// A drop a terminal block attached itself: the pane around it (terminal/file-drop.svelte.ts) sees the same event bubble up and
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
