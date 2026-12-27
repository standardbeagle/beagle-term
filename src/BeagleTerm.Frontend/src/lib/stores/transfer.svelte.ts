import { count } from '$lib/utils/formats.svelte';
import { flushSync } from 'svelte';
import { on, send, onConnectionChange } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { formatBytes } from '$lib/utils/format-bytes';

/**
 * `cancelled` is the user's own act and is applied at once: a transfer's Cancel used to send
 * `transfer:cancel` and change nothing, so a transfer whose host had stopped answering showed a
 * bar, a speed and a Cancel that did nothing — forever. A completion that still arrives afterwards
 * (the host finished before it heard the cancel) wins, because it is the truth about the files.
 */
export type TransferStatus = 'active' | 'complete' | 'error' | 'cancelled';

/** Shown for a transfer that was in flight when the link to the backend dropped. */
export const TRANSFER_LINK_LOST =
  'The connection to the backend dropped while this transfer was running; whether it finished is unknown.';
export type TransferDirection = 'upload' | 'download';

export interface TransferEntry {
  transferId: string;
  filename: string;
  direction: TransferDirection;
  status: TransferStatus;
  bytesTransferred: number;
  totalBytes: number;
  startedAt: number;
  completedAt?: number;
  error?: string;
  speedSamples: { time: number; bytes: number }[];
  /** The complete request this transfer was started from, as echoed by the backend. */
  retry?: TransferRetryDescriptor;
  /** A whole folder (`transfer:downloadTree`): the tray offers "Open folder" once it is complete. */
  folder?: boolean;
  /** Files moved so far / in the end, when the backend counts them (folder transfers). */
  files?: number;
  /** Where a completed download landed on this computer. */
  localPath?: string;
  /** When the saved copy was the whole file, if the file has grown since (ISO time). */
  asOf?: string;
  /** Entries of a downloaded folder that were not written (symlinks on SSH, unrepresentable names, devices). */
  skipped?: { path: string; reason: string }[];
  skippedCount?: number;
}

export interface TransferRetryDescriptor {
  type: string;
  payload: Record<string, unknown>;
}

interface TransferStartedPayload {
  transferId: string;
  filename?: string;
  direction?: TransferDirection;
  totalBytes: number;
  // The backend's own spellings. TransferMessageHandler sends `fileName` and `operation`;
  // the store read `filename` and `direction` and got undefined for both, so every transfer
  // rendered nameless. Both are accepted now rather than picking a side and breaking the other.
  fileName?: string;
  operation?: TransferDirection;
  retry?: TransferRetryDescriptor;
  folder?: boolean;
}

interface TransferProgressPayload {
  transferId: string;
  bytesTransferred: number;
  totalBytes: number;
  files?: number;
}

interface TransferCompletePayload {
  transferId: string;
  // Single-file download/upload historically sent only `totalSize`; the tree upload sends both.
  // Either spelling is accepted so a completed transfer never reads as zero bytes.
  bytesTransferred?: number;
  totalSize?: number;
  duration: number;
  filesTransferred?: number;
  localPath?: string;
  asOf?: string | null;
  folder?: boolean;
  skipped?: { path: string; reason: string }[];
  skippedCount?: number;
}

interface TransferErrorPayload {
  // Null/absent only from a backend older than the one that mints an id before validating.
  transferId?: string | null;
  error: string;
  correlationId?: string;
  filename?: string;
  fileName?: string;
  direction?: TransferDirection;
  operation?: TransferDirection;
  retry?: TransferRetryDescriptor;
}

/** How a transfer started with {@link TransferStore.run} ended. */
export type TransferOutcome =
  | { ok: true; transferId: string; entry: TransferEntry; localPath?: string; filesTransferred?: number }
  | { ok: false; transferId?: string; error: string; note?: string };

/** A transfer this page sends itself. `work` runs again, from where it stopped if it can, on Retry. */
export interface PageTransfer {
  filename: string;
  work(run: { signal: AbortSignal; progress(bytes: number, total: number): void }): Promise<{ files: number; bytes: number; localPath?: string }>;
  /** It will not run again: gives up what it keeps elsewhere for a Retry. */
  discard?(): void;
}

/** Thrown by a cancelled {@link PageTransfer} that has something to tell the user. */
export class CancelledWithNote extends Error {}

/** Marks an entry whose Retry is this page's own work, not a request to send again. */
const PAGE_RETRY: TransferRetryDescriptor = { type: 'page', payload: {} };

const MAX_SPEED_SAMPLES = 5;

/**
 * Ceiling on ended (complete, failed, cancelled) transfers kept. Nothing in the app removes one:
 * the tray hides an ended transfer rather than deleting it, because the same entry is what an
 * inline transfer widget and a listing row in the scrollback read. So every transfer a long-lived
 * page ever ran stayed here. The oldest ended ones go first; an active transfer is never evicted.
 */
export const MAX_FINISHED_TRANSFERS = 50;

/** Evicts the oldest ended transfers from `next` beyond {@link MAX_FINISHED_TRANSFERS}. */
function retireFinished(next: Map<string, TransferEntry>): void {
  const ended = [...next.values()].filter((t) => t.status !== 'active');
  const overflow = ended.length - MAX_FINISHED_TRANSFERS;
  if (overflow <= 0) return;
  ended.sort((a, b) => (a.completedAt ?? a.startedAt) - (b.completedAt ?? b.startedAt));
  for (const t of ended.slice(0, overflow)) next.delete(t.transferId);
}

class TransferStore {
  transfers = $state<Map<string, TransferEntry>>(new Map());

  private _initialized = false;
  private _unsubs: (() => void)[] = [];

  initialize() {
    if (this._initialized) return;
    this._initialized = true;

    this._unsubs.push(
      on<TransferStartedPayload>('transfer:started', (payload) => {
        const entry: TransferEntry = {
          transferId: payload.transferId,
          filename: payload.filename ?? payload.fileName ?? '',
          direction: payload.direction ?? payload.operation ?? 'upload',
          status: 'active',
          bytesTransferred: 0,
          totalBytes: payload.totalBytes ?? 0,
          startedAt: Date.now(),
          speedSamples: [],
          retry: payload.retry,
          ...(payload.folder ? { folder: true } : {}),
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, entry);
        this.transfers = next;
        flushSync();
      }),

      on<TransferProgressPayload>('transfer:progress', (payload) => {
        const existing = this.transfers.get(payload.transferId);
        if (!existing || existing.status !== 'active') return;

        const now = Date.now();
        const samples = [
          ...existing.speedSamples,
          { time: now, bytes: payload.bytesTransferred },
        ].slice(-MAX_SPEED_SAMPLES);

        const updated: TransferEntry = {
          ...existing,
          bytesTransferred: payload.bytesTransferred,
          totalBytes: payload.totalBytes,
          speedSamples: samples,
          ...(typeof payload.files === 'number' ? { files: payload.files } : {}),
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, updated);
        this.transfers = next;
        flushSync();
      }),

      on<TransferCompletePayload>('transfer:complete', (payload) => {
        const existing = this.transfers.get(payload.transferId);
        if (!existing) return;

        const updated: TransferEntry = {
          ...existing,
          status: 'complete',
          bytesTransferred:
            payload.bytesTransferred ?? payload.totalSize ?? existing.bytesTransferred,
          completedAt: Date.now(),
          ...(typeof payload.filesTransferred === 'number' ? { files: payload.filesTransferred } : {}),
          ...(payload.localPath ? { localPath: payload.localPath } : {}),
          ...(payload.asOf ? { asOf: payload.asOf } : {}),
          ...(payload.folder ? { folder: true } : {}),
          ...(payload.skipped ? { skipped: payload.skipped, skippedCount: payload.skippedCount ?? payload.skipped.length } : {}),
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, updated);
        this._show(next);
        flushSync();
      }),

      on<TransferErrorPayload>('transfer:error', (payload) => {
        // A transfer can fail before it ever starts — a missing file, an oversized upload, a
        // refused drop. There is no entry to update then, and returning here is what left
        // "Uploading…" on screen with no reason and nothing to retry. The failure IS the
        // transfer's first and last event, so record it as one.
        const transferId = payload.transferId || payload.correlationId;
        if (!transferId) return;

        const existing = this.transfers.get(transferId);
        const updated: TransferEntry = existing
          ? { ...existing, status: 'error', error: payload.error, retry: existing.retry ?? payload.retry }
          : {
              transferId,
              filename: payload.filename ?? payload.fileName ?? '',
              direction: payload.direction ?? payload.operation ?? 'upload',
              status: 'error',
              bytesTransferred: 0,
              totalBytes: 0,
              startedAt: Date.now(),
              completedAt: Date.now(),
              error: payload.error,
              speedSamples: [],
              retry: payload.retry,
            };
        const next = new Map(this.transfers);
        next.set(transferId, updated);
        this._show(next);
        flushSync();
      }),

      // The progress and completion of a transfer arrive only over the link. When it drops, an
      // active entry would otherwise stay "active" for good — nothing will ever report on it to
      // this page again. It is ended as an error (with its retry), which is what it is from here.
      onConnectionChange((change) => {
        if (change.status !== 'disconnected') return;
        let next: Map<string, TransferEntry> | null = null;
        for (const [id, entry] of this.transfers) {
          // What the page sends itself waits for the link and goes on.
          if (entry.status !== 'active' || this._pageJobs.has(id)) continue;
          next ??= new Map(this.transfers);
          next.set(id, { ...entry, status: 'error', error: TRANSFER_LINK_LOST, completedAt: Date.now() });
        }
        if (next) {
          this._show(next);
          flushSync();
        }
      })
    );
  }

  /** `run()` callers waiting on a transfer, so a local Cancel settles them too. */
  private _waiters = new Map<string, (outcome: TransferOutcome) => void>();

  get(transferId: string): TransferEntry | undefined {
    return this.transfers.get(transferId);
  }

  /** Transfers this page sends itself, with the files they hold: until they are complete or gone from the list. */
  private _pageJobs = new Map<string, { job: PageTransfer; stop: AbortController; ended: Promise<TransferOutcome> }>();

  /** Runs a transfer of the page's own, shown and cancelled like every other. Resolves, never rejects. */
  async runHere(job: PageTransfer): Promise<TransferOutcome> {
    const transferId = `page-${crypto.randomUUID()}`;
    return this._startJob(transferId, job);
  }

  /** `after`: the run before it, which may still be giving its upload up. */
  private _startJob(transferId: string, job: PageTransfer, after?: Promise<unknown>): Promise<TransferOutcome> {
    const stop = new AbortController();
    const own = { job, stop, ended: Promise.resolve() as unknown as Promise<TransferOutcome> };
    this._pageJobs.set(transferId, own);
    return (own.ended = this._runJob(transferId, job, stop, after));
  }

  /** Shows `next` without the oldest ended ones. A page's transfer that is gone from the list has no Retry any more. */
  private _show(next: Map<string, TransferEntry>): void {
    retireFinished(next);
    this.transfers = next;
    for (const [id, own] of this._pageJobs) {
      if (next.has(id)) continue;
      this._pageJobs.delete(id);
      void own.ended.then(() => own.job.discard?.());
    }
  }

  private _put(transferId: string, change: Partial<TransferEntry>): TransferEntry | undefined {
    const entry = this.transfers.get(transferId);
    if (!entry) return undefined;
    const updated = { ...entry, ...change };
    const next = new Map(this.transfers).set(transferId, updated);
    this._show(next);
    flushSync();
    return updated;
  }

  private async _runJob(transferId: string, job: PageTransfer, stop: AbortController, after?: Promise<unknown>): Promise<TransferOutcome> {
    this.transfers = new Map(this.transfers).set(transferId, {
      transferId, filename: job.filename, direction: 'upload', status: 'active', bytesTransferred: 0, totalBytes: 0,
      startedAt: Date.now(), speedSamples: [], retry: PAGE_RETRY,
    });
    flushSync();
    try {
      if (after) await after;
      if (stop.signal.aborted) return { ok: false, transferId, error: 'Cancelled' };
      const done = await job.work({
        signal: stop.signal,
        progress: (bytes, total) => {
          const entry = this.transfers.get(transferId);
          if (stop.signal.aborted || entry?.status !== 'active') return;
          const speedSamples = [...entry.speedSamples, { time: Date.now(), bytes }].slice(-MAX_SPEED_SAMPLES);
          this._put(transferId, { bytesTransferred: bytes, totalBytes: total, speedSamples });
        },
      });
      this._pageJobs.delete(transferId);
      const entry = this._put(transferId, { status: 'complete', completedAt: Date.now(), bytesTransferred: done.bytes, files: done.files, retry: undefined });
      if (!entry) return { ok: false, transferId, error: 'The transfer is no longer tracked' };
      return { ok: true, transferId, entry, localPath: done.localPath, filesTransferred: done.files };
    } catch (err) {
      if (stop.signal.aborted) {
        if (!(err instanceof CancelledWithNote)) return { ok: false, transferId, error: 'Cancelled' };
        // Unless it runs again already.
        if (this.transfers.get(transferId)?.status === 'cancelled') this._put(transferId, { error: err.message });
        return { ok: false, transferId, error: 'Cancelled', note: err.message };
      }
      const error = err instanceof Error ? err.message : String(err);
      this._put(transferId, { status: 'error', error, completedAt: Date.now() });
      return { ok: false, transferId, error };
    }
  }

  retry(transferId: string) {
    const entry = this.transfers.get(transferId);
    if (!entry || (entry.status !== 'error' && entry.status !== 'cancelled')) return;
    const own = this._pageJobs.get(transferId);
    if (own) {
      void this._startJob(transferId, own.job, own.ended);
      return;
    }

    // Replay the original request. Without the descriptor there is nothing faithful to send
    // (a filename alone names neither the source, the target nor the session), so do nothing
    // rather than send a request the backend would reject or misroute.
    if (!entry.retry) return;
    send(entry.retry.type, { ...entry.retry.payload });
  }

  /**
   * Sends a transfer request and follows it to its end.
   *
   * A bare `send('transfer:…')` learns nothing: the reply stream is keyed by a transfer id the
   * sender does not have yet, so a caller could show "Uploading…" and never find out it was
   * refused. This correlates the request with its `transfer:started` (or the `transfer:error`
   * that came instead), then waits on that transfer's id. Resolves — never rejects — when the
   * transfer completes, fails, or the link drops.
   */
  async run(
    type: string,
    payload: Record<string, unknown>,
    /** Called once the backend has started the transfer, with its id — before it ends. */
    opts: { onStarted?: (transferId: string) => void } = {}
  ): Promise<TransferOutcome> {
    type FirstReply = Partial<TransferStartedPayload> & Partial<TransferErrorPayload>;
    // The error is listened for as a RESULT so its payload (transfer id, retry) is kept; as an
    // error type only its text would survive.
    const first = await tryRequest<FirstReply>(type, payload, {
      resultTypes: ['transfer:started', 'transfer:error'],
      errorTypes: [],
      errorField: false,
    });
    if (!first.ok) return { ok: false, error: first.error.message };

    const transferId = first.value.transferId ?? undefined;
    if (typeof first.value.error === 'string' && first.value.error !== '') {
      return { ok: false, transferId, error: first.value.error };
    }
    if (!transferId) return { ok: false, error: `${type}: the backend started a transfer without an id` };
    opts.onStarted?.(transferId);

    return new Promise<TransferOutcome>((resolve) => {
      const unsubs: (() => void)[] = [];
      const settle = (outcome: TransferOutcome) => {
        for (const unsub of unsubs.splice(0)) unsub();
        this._waiters.delete(transferId);
        resolve(outcome);
      };
      this._waiters.set(transferId, settle);
      const completed = (extra: { localPath?: string; filesTransferred?: number } = {}) => {
        const entry = this.transfers.get(transferId);
        if (entry) settle({ ok: true, transferId, entry, ...extra });
        else settle({ ok: false, transferId, error: 'The transfer is no longer tracked' });
      };

      unsubs.push(
        on<TransferCompletePayload & { localPath?: string; filesTransferred?: number }>(
          'transfer:complete',
          (p) => {
            if (p.transferId !== transferId) return;
            completed({ localPath: p.localPath, filesTransferred: p.filesTransferred });
          }
        ),
        on<TransferErrorPayload>('transfer:error', (p) => {
          if (p.transferId === transferId) settle({ ok: false, transferId, error: p.error });
        }),
        onConnectionChange((change) => {
          if (change.status !== 'disconnected') return;
          settle({ ok: false, transferId, error: 'The connection to the backend dropped' });
        })
      );

      // Settled between the first reply and the subscriptions above.
      const now = this.transfers.get(transferId);
      if (now?.status === 'complete') completed();
      else if (now?.status === 'error') settle({ ok: false, transferId, error: now.error ?? 'Transfer failed' });
    });
  }

  /**
   * Cancels a transfer: asks the host to stop it, and ends it HERE at once — the user decided, and
   * a host that has stopped answering must not be able to keep a bar on screen. See
   * {@link TransferStatus}.
   */
  cancel(transferId: string) {
    const own = this._pageJobs.get(transferId);
    if (own) own.stop.abort();
    else send('transfer:cancel', { transferId });
    const entry = this.transfers.get(transferId);
    if (entry && entry.status === 'active') {
      const next = new Map(this.transfers);
      next.set(transferId, { ...entry, status: 'cancelled', completedAt: Date.now() });
      this._show(next);
    }
    this._waiters.get(transferId)?.({ ok: false, transferId, error: 'Cancelled' });
  }

  /**
   * Opens a completed folder download in the system file manager. The backend is told the transfer,
   * never a path: it opens only folders it downloaded itself.
   */
  async openFolder(transferId: string): Promise<{ ok: true } | { ok: false; error: string }> {
    const reply = await tryRequest('transfer:openFolder', { transferId });
    return reply.ok ? { ok: true } : { ok: false, error: reply.error.message };
  }

  /** Removes a finished (complete, failed or cancelled) transfer from view. Active ones stay. */
  dismiss(transferId: string) {
    const entry = this.transfers.get(transferId);
    if (!entry || entry.status === 'active') return;
    const next = new Map(this.transfers);
    next.delete(transferId);
    this._show(next);
  }

  destroy() {
    this._unsubs.forEach((u) => u());
    this._unsubs = [];
    this._initialized = false;
  }
}

export const transferStore = new TransferStore();

/**
 * Calculate transfer speed in bytes per second from speed samples.
 * Returns 0 if insufficient samples.
 */
export function calculateSpeed(samples: { time: number; bytes: number }[]): number {
  if (samples.length < 2) return 0;
  const first = samples[0];
  const last = samples[samples.length - 1];
  const timeDelta = (last.time - first.time) / 1000;
  if (timeDelta <= 0) return 0;
  const bytesDelta = last.bytes - first.bytes;
  return bytesDelta / timeDelta;
}

export { formatBytes };

/**
 * Format speed in bytes/sec to a human-readable rate string.
 */
export function formatSpeed(bytesPerSec: number): string {
  if (bytesPerSec <= 0) return '-- /s';
  return `${formatBytes(bytesPerSec)}/s`;
}

/**
 * Calculate ETA string from remaining bytes and speed.
 * Returns '--' if speed is zero or negative.
 */
export function formatEta(remainingBytes: number, bytesPerSec: number): string {
  if (bytesPerSec <= 0 || remainingBytes <= 0) return '--';
  const seconds = remainingBytes / bytesPerSec;
  if (seconds < 60) return `${Math.ceil(seconds)}s`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m ${Math.ceil(seconds % 60)}s`;
  const hours = Math.floor(seconds / 3600);
  const mins = Math.ceil((seconds % 3600) / 60);
  return `${hours}h ${mins}m`;
}

/**
 * Format a duration in milliseconds to a human-readable string.
 */
export function formatDuration(ms: number): string {
  const seconds = ms / 1000;
  if (seconds < 1) return `${Math.round(ms)}ms`;
  if (seconds < 60) return `${count(seconds, 1)}s`;
  return `${Math.floor(seconds / 60)}m ${Math.ceil(seconds % 60)}s`;
}
