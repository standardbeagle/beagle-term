import { on, send } from '$lib/stores/messages';

export type TransferStatus = 'active' | 'complete' | 'error';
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
}

interface TransferProgressPayload {
  transferId: string;
  bytesTransferred: number;
  totalBytes: number;
}

interface TransferCompletePayload {
  transferId: string;
  bytesTransferred: number;
  duration: number;
}

interface TransferErrorPayload {
  transferId: string;
  error: string;
}

const MAX_SPEED_SAMPLES = 5;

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
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, entry);
        this.transfers = next;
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
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, updated);
        this.transfers = next;
      }),

      on<TransferCompletePayload>('transfer:complete', (payload) => {
        const existing = this.transfers.get(payload.transferId);
        if (!existing) return;

        const updated: TransferEntry = {
          ...existing,
          status: 'complete',
          bytesTransferred: payload.bytesTransferred,
          completedAt: Date.now(),
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, updated);
        this.transfers = next;
      }),

      on<TransferErrorPayload>('transfer:error', (payload) => {
        const existing = this.transfers.get(payload.transferId);
        if (!existing) return;

        const updated: TransferEntry = {
          ...existing,
          status: 'error',
          error: payload.error,
        };
        const next = new Map(this.transfers);
        next.set(payload.transferId, updated);
        this.transfers = next;
      })
    );
  }

  get(transferId: string): TransferEntry | undefined {
    return this.transfers.get(transferId);
  }

  retry(transferId: string) {
    const entry = this.transfers.get(transferId);
    if (!entry || entry.status !== 'error') return;

    const messageType =
      entry.direction === 'download' ? 'transfer:download' : 'transfer:upload';
    send(messageType, {
      transferId: entry.transferId,
      filename: entry.filename,
    });
  }

  cancel(transferId: string) {
    send('transfer:cancel', { transferId });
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

/**
 * Format bytes into a human-readable string (B, KB, MB, GB).
 */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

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
  if (seconds < 60) return `${seconds.toFixed(1)}s`;
  return `${Math.floor(seconds / 60)}m ${Math.ceil(seconds % 60)}s`;
}
