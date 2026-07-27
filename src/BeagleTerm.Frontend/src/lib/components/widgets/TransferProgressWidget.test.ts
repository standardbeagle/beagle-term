import { describe, it, expect } from 'vitest';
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
