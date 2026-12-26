/**
 * Saves a file of any size from a terminal's computer to this device (DESIGN.md "Files"). A page would have to hold the
 * whole file in memory before it could save it, so the browser's own download manager takes the bytes and writes them as
 * they come: the page asks the web host for the file and gets a link, opens it, and then asks how far it is. The link is a
 * plain GET, because that is the only request a browser repeats by itself to go on after a lost connection; it works on
 * this signed-in device only. The host sends the length first and breaks the connection on any failure, so the browser
 * never keeps a part as if it were the file.
 */
import { TransferError } from '$lib/utils/host-file-transfer';

const API = '/api/files/download/';
const POLL_MS = 1000;
/** A browser that has not asked for the file by now will not: it blocks downloads here, or has none to give. */
export const START_WITHIN_MS = 20_000;
/** How long the web host may be out of reach before the page stops saying how far the file is. */
export const LOST_AFTER_MS = 120_000;
/** How long the page waits for the browser to go on with a download whose connection was lost. */
export const INTERRUPTED_FOR_MS = 60_000;

export interface DeviceDownloadEnv {
  fetch(path: string, init: RequestInit): Promise<Response>;
  /** Hands the link to the browser: from here the bytes are its download, not the page's. Returns the clean-up. */
  open(link: string): () => void;
  wait(ms: number): Promise<void>;
  now(): number;
}

interface Status {
  state: 'opening' | 'ready' | 'sending' | 'interrupted' | 'sent' | 'failed' | 'cancelled' | 'expired';
  sent: number;
  size: number;
  error?: string | null;
  message?: string | null;
  asOf?: string | null;
}

/** Opens the link in a hidden frame: a refusal then shows nowhere and the app stays; the page asks for the reason. */
export function openInFrame(link: string, doc: Document = document): () => void {
  const frame = doc.createElement('iframe');
  frame.hidden = true;
  frame.src = link;
  doc.body.append(frame);
  return () => frame.remove();
}

const browserEnv: DeviceDownloadEnv = {
  fetch: (path, init) => fetch(path, init),
  open: openInFrame,
  wait: (ms) => new Promise((done) => setTimeout(done, ms)),
  now: () => Date.now()
};

/** One status request, before it is given up and asked again. */
const STATUS_TIMEOUT_MS = 20_000;
/** How long the frame of a download that was sent stays. */
const FRAME_KEPT_MS = 60_000;

const CODES: Record<string, string> = { scope: 'forbidden', 'not-found': 'too-old', busy: 'limit' };

/** Why the web host did not open a file, from its answer. */
export function refusedFile(answer: Record<string, unknown>): TransferError {
  const word = String(answer.error ?? '');
  // A refusal with words of its own is the host's about this file; without, it is the web host's about the request.
  if (typeof answer.message === 'string') return new TransferError(answer.message, word === 'too-old' ? 'host-too-old' : word);
  return new TransferError(word === 'no-session' ? 'This phone is signed out. Open BeagleTerm again, then try once more.' : '', CODES[word] ?? word);
}

export type SaveFile = (
  file: { path: string; processId?: string | null; sessionManagerId?: string | null },
  options?: { onProgress?: (sent: number, total: number, name: string) => void; signal?: AbortSignal }
) => Promise<{ name: string; size: number; /** When it was the whole file, if it has grown since. */ asOf?: string }>;

export async function downloadToDevice(
  file: Parameters<SaveFile>[0],
  options: NonNullable<Parameters<SaveFile>[1]> = {},
  env: DeviceDownloadEnv = browserEnv
): ReturnType<SaveFile> {
  const post = (verb: string, body: unknown, signal?: AbortSignal) =>
    env.fetch(API + verb, {
      signal,
      method: 'POST',
      credentials: 'same-origin',
      cache: 'no-store',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    });
  const cancelled = () => new TransferError('Cancelled', 'cancelled');

  let wake: () => void = () => {};
  // Resolves to nothing: an abort event would pass for the host's answer below.
  const aborted = new Promise<void>((done) => (wake = () => done()));
  if (options.signal?.aborted) throw cancelled();
  options.signal?.addEventListener('abort', wake, { once: true });

  let begun: Response;
  try {
    const beginning = post('begin', {
      path: file.path,
      ...(file.processId ? { processId: file.processId } : {}),
      ...(file.sessionManagerId ? { sessionManagerId: file.sessionManagerId } : {})
    });
    const first = await Promise.race([beginning, aborted]);
    if (!first) {
      // Not aborted, only no longer waited for: the host may open the file yet, and is then told to drop it.
      void beginning
        .then(async (late) => late.ok && post('cancel', { id: String(((await late.json()) as Record<string, unknown>).id) }))
        .catch(() => undefined);
      throw cancelled();
    }
    begun = first;
  } catch (err) {
    options.signal?.removeEventListener('abort', wake);
    if (err instanceof TransferError) throw err;
    throw new TransferError('Your computer could not be reached.', 'disconnected');
  }
  const answer = (await begun.json().catch(() => ({}))) as Record<string, unknown>;
  if (!begun.ok) throw refusedFile(answer);
  const id = String(answer.id);
  const name = String(answer.name);
  // Of the version being sent: the browser is given the whole file anew when it changed while the connection was lost.
  let size = Number(answer.size);
  let started = false;
  const drop = () => post('cancel', { id }).catch(() => undefined);
  if (options.signal?.aborted) {
    void drop();
    throw cancelled();
  }

  const cleanUp = env.open(`${API}file/${String(answer.link)}`);
  const opened = env.now();
  let heard = opened;
  let brokenSince: number | null = null;
  /** The browser may still be at it when the page stops watching. */
  let goesOn = false;
  try {
    options.onProgress?.(0, size, name);
    for (;;) {
      await Promise.race([env.wait(POLL_MS), aborted]);
      if (options.signal?.aborted) {
        await drop();
        throw cancelled();
      }
      let status: Status | null = null;
      // A request on a dead connection may never end by itself, and Cancel must not wait for it.
      const asking = new AbortController();
      const tooLong = setTimeout(() => asking.abort(), STATUS_TIMEOUT_MS);
      void aborted.then(() => asking.abort());
      try {
        const reply = await post('status', { id }, asking.signal);
        if (reply.status === 404) throw new TransferError('BeagleTerm on your computer restarted. Save the file again.', 'restarted');
        // Signed out for a moment (the sign-in is renewed while the file is sent) or the way there is down: ask again.
        if (reply.ok) status = (await reply.json()) as Status;
      } catch (err) {
        if (err instanceof TransferError) throw err;
      } finally {
        clearTimeout(tooLong);
      }
      if (options.signal?.aborted) continue;
      if (!status) {
        if (env.now() - heard > LOST_AFTER_MS) {
          goesOn = true;
          throw new TransferError("Your computer can't be reached, so how far the file is is not known. Look in your browser's downloads.", 'disconnected');
        }
        continue;
      }
      heard = env.now();
      if (status.state !== 'interrupted') brokenSince = null;
      if (status.size > 0) size = status.size;
      if (['sending', 'interrupted'].includes(status.state)) started = true;
      switch (status.state) {
        case 'sent':
          goesOn = true;
          options.onProgress?.(size, size, name);
          return { name, size, ...(status.asOf ? { asOf: status.asOf } : {}) };
        case 'sending':
          options.onProgress?.(status.sent, size, name);
          break;
        case 'interrupted':
          options.onProgress?.(status.sent, size, name);
          brokenSince ??= heard;
          if (heard - brokenSince < INTERRUPTED_FOR_MS) break;
          goesOn = true;
          throw new TransferError(
            `${status.message || 'The download was interrupted.'} You can resume it in your browser's downloads within a day of its start.`,
            status.error || 'interrupted'
          );
        case 'cancelled':
          throw new TransferError('The download was stopped. This phone may have been signed out, or may no longer transfer files.', 'stopped');
        case 'failed':
          throw new TransferError(status.message || 'The download failed.', status.error || 'failed');
        default:
          if (started) throw new TransferError(status.message || 'The download can no longer be continued. Save the file again.', 'expired');
          // The browser has not asked for the file yet.
          if (status.state !== 'expired' && heard - opened < START_WITHIN_MS) break;
          await drop();
          throw new TransferError('This browser did not start the download. Allow downloads for this site, or open BeagleTerm in your browser instead of the installed app.', 'not-started');
      }
    }
  } finally {
    options.signal?.removeEventListener('abort', wake);
    // The host has sent the last byte; the browser may still be writing it, and some end a download with its frame.
    if (goesOn) void env.wait(FRAME_KEPT_MS).then(cleanUp);
    else cleanUp();
  }
}
