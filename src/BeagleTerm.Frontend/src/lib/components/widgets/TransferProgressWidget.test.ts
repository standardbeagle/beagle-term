// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// The mounted block below renders the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick, flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import TransferProgressWidget from './TransferProgressWidget.svelte';
import { transferStore, type TransferEntry } from '$lib/stores/transfer.svelte';
import {
  calculateSpeed,
  formatBytes,
  formatSpeed,
  formatEta,
  formatDuration,
} from '$lib/stores/transfer.svelte';
import { calculatePercent } from '$lib/utils/progress';

describe('calculateSpeed', () => {
  it('returns 0 with fewer than 2 samples', () => {
    expect(calculateSpeed([])).toBe(0);
    expect(calculateSpeed([{ time: 1000, bytes: 500 }])).toBe(0);
  });

  it('calculates speed from two samples', () => {
    const samples = [
      { time: 1000, bytes: 0 },
      { time: 2000, bytes: 1024 },
    ];
    expect(calculateSpeed(samples)).toBe(1024);
  });

  it('calculates speed from multiple samples using first and last', () => {
    const samples = [
      { time: 0, bytes: 0 },
      { time: 500, bytes: 200 },
      { time: 1000, bytes: 500 },
      { time: 2000, bytes: 2000 },
    ];
    expect(calculateSpeed(samples)).toBe(1000);
  });

  it('returns 0 when time delta is zero', () => {
    const samples = [
      { time: 1000, bytes: 0 },
      { time: 1000, bytes: 500 },
    ];
    expect(calculateSpeed(samples)).toBe(0);
  });
});

describe('formatBytes', () => {
  it('formats bytes under 1 KB', () => {
    expect(formatBytes(0)).toBe('0 B');
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(1023)).toBe('1023 B');
  });

  it('formats kilobytes', () => {
    expect(formatBytes(1024)).toBe('1.0 KB');
    expect(formatBytes(1536)).toBe('1.5 KB');
  });

  it('formats megabytes', () => {
    expect(formatBytes(1024 * 1024)).toBe('1.0 MB');
    expect(formatBytes(2.3 * 1024 * 1024)).toBe('2.3 MB');
  });

  it('formats gigabytes', () => {
    expect(formatBytes(1024 * 1024 * 1024)).toBe('1.00 GB');
  });
});

describe('formatSpeed', () => {
  it('returns placeholder for zero speed', () => {
    expect(formatSpeed(0)).toBe('-- /s');
  });

  it('returns placeholder for negative speed', () => {
    expect(formatSpeed(-100)).toBe('-- /s');
  });

  it('formats positive speed', () => {
    expect(formatSpeed(1024 * 1024)).toBe('1.0 MB/s');
    expect(formatSpeed(512)).toBe('512 B/s');
  });
});

describe('formatEta', () => {
  it('returns placeholder for zero speed', () => {
    expect(formatEta(1000, 0)).toBe('--');
  });

  it('returns placeholder for zero remaining', () => {
    expect(formatEta(0, 1000)).toBe('--');
  });

  it('formats seconds', () => {
    expect(formatEta(500, 100)).toBe('5s');
  });

  it('formats minutes and seconds', () => {
    expect(formatEta(9000, 100)).toBe('1m 30s');
  });

  it('formats hours and minutes', () => {
    expect(formatEta(7200000, 1000)).toBe('2h 0m');
  });
});

describe('formatDuration', () => {
  it('formats sub-second durations', () => {
    expect(formatDuration(500)).toBe('500ms');
  });

  it('formats seconds', () => {
    expect(formatDuration(1200)).toBe('1.2s');
  });

  it('formats minutes', () => {
    expect(formatDuration(90000)).toBe('1m 30s');
  });
});

describe('transfer widget derived values', () => {
  it('calculates percent from bytes transferred and total', () => {
    expect(calculatePercent(500, 1000)).toBe(50);
    expect(calculatePercent(0, 1000)).toBe(0);
    expect(calculatePercent(1000, 1000)).toBe(100);
  });

  it('clamps percent to 0-100 range', () => {
    expect(calculatePercent(1500, 1000)).toBe(100);
    expect(calculatePercent(-100, 1000)).toBe(0);
  });

  it('handles zero total', () => {
    expect(calculatePercent(500, 0)).toBe(0);
  });

  it('extracts transferId from data', () => {
    const data: Record<string, unknown> = { transferId: 'abc-123' };
    const transferId = (data.transferId as string) ?? '';
    expect(transferId).toBe('abc-123');
  });

  it('defaults transferId to empty string when missing', () => {
    const data: Record<string, unknown> = {};
    const transferId = (data.transferId as string) ?? '';
    expect(transferId).toBe('');
  });

  it('extracts filename from data when no store entry', () => {
    const data: Record<string, unknown> = { filename: 'test.zip' };
    const filename = (data.filename as string) ?? '';
    expect(filename).toBe('test.zip');
  });
});

describe('TransferProgressWidget (mounted)', () => {
  let host: HTMLElement | null = null;
  let mounted: Record<string, unknown> | null = null;

  afterEach(async () => {
    vi.useRealTimers();
    if (mounted) { await unmount(mounted); mounted = null; }
    host?.remove();
    host = null;
    transferStore.transfers = new Map();
    vi.mocked(send).mockClear();
  });

  function render(data: Record<string, unknown>): HTMLElement {
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(TransferProgressWidget as never, { target: host, props: { data } }) as Record<string, unknown>;
    flushSync();
    return host;
  }

  const text = (el: HTMLElement) => (el.textContent ?? '').replace(/\s+/g, ' ').trim();

  function seed(entry: Partial<TransferEntry> & { transferId: string }) {
    const full: TransferEntry = {
      filename: 'build.zip', direction: 'upload', status: 'active', bytesTransferred: 0, totalBytes: 0,
      startedAt: 1000, speedSamples: [], ...entry
    };
    transferStore.transfers = new Map([[full.transferId, full]]);
    flushSync();
  }

  it('names files that changed while they were copied apart from those not copied', () => {
    seed({ transferId: 't1', status: 'complete', folder: true, skippedCount: 1, skipped: [{ path: 'app.log', reason: 'changed' }] });
    const note = () => text(host!.querySelector('[data-testid="transfer-skipped"]') as HTMLElement);
    render({ transferId: 't1' });
    expect(note()).toBe('1 file changed while being copied, so the copy may be mixed.');
    seed({ transferId: 't1', status: 'complete', folder: true, skippedCount: 2, skipped: [{ path: 'app.log', reason: 'changed' }, { path: 'p', reason: 'special' }] });
    expect(note()).toBe('Not copied: 1 devices or pipes. 1 file changed while being copied, so the copy may be mixed.');
  });

  it('an active transfer shows its bytes and bar, and Cancel ends it here and asks the host', async () => {
    seed({ transferId: 't1', bytesTransferred: 512, totalBytes: 2048 });
    const el = render({ transferId: 't1' });
    expect(text(el)).toContain('build.zip');
    expect(text(el)).toContain('512 B / 2.0 KB');
    expect((el.querySelector('.transfer-fill') as HTMLElement).style.width).toBe('25%');

    (el.querySelector('.transfer-cancel') as HTMLButtonElement).click();
    flushSync();
    expect(send).toHaveBeenCalledWith('transfer:cancel', { transferId: 't1' });
    await tick();
    expect(el.querySelector('[data-testid="transfer-cancelled"]')).not.toBeNull();
    expect(text(el)).toContain('cancelled at 512 B');
    // No retry descriptor: nothing faithful to resend, so no button.
    expect(el.querySelector('.transfer-retry')).toBeNull();
  });

  it('complete and error states; Retry replays the recorded request', async () => {
    seed({ transferId: 't2', status: 'complete', bytesTransferred: 2048, totalBytes: 2048, completedAt: 3000 });
    let el = render({ transferId: 't2' });
    expect(text(el)).toContain('build.zip (2.0 KB, 2.0s)');
    await unmount(mounted!); mounted = null; host!.remove();

    seed({
      transferId: 't3', status: 'error', error: 'Permission denied',
      retry: { type: 'transfer:uploadTree', payload: { paths: ['C:\\a'] } }
    });
    el = render({ transferId: 't3' });
    expect(text(el)).toContain('Permission denied');
    (el.querySelector('.transfer-retry') as HTMLButtonElement).click();
    expect(send).toHaveBeenCalledWith('transfer:uploadTree', { paths: ['C:\\a'] });
  });

  it('with no entry it is "starting" for the grace period, then "unknown" — and the timer is cleared on unmount', async () => {
    vi.useFakeTimers();
    const el = render({ transferId: 'never-seen', filename: 'old.tar' });
    expect(el.querySelector('[data-testid="transfer-starting"]')).not.toBeNull();
    expect(text(el)).toContain('old.tar');

    vi.advanceTimersByTime(4_999);
    flushSync();
    expect(el.querySelector('[data-testid="transfer-starting"]')).not.toBeNull();
    vi.advanceTimersByTime(1);
    flushSync();
    expect(el.querySelector('[data-testid="transfer-unknown"]')).not.toBeNull();

    await unmount(mounted!); mounted = null;
    render({ transferId: 'also-never-seen' });
    expect(vi.getTimerCount()).toBe(1);
    await unmount(mounted!); mounted = null;
    expect(vi.getTimerCount()).toBe(0);
  });
});
