import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { LOAD_RETRY_MS, isLoadFailure, loadWithRetry } from './load-retry';

const gone = () => new TypeError('Failed to fetch dynamically imported module: http://host/a.js');

describe('loadWithRetry', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  it('asks again after a part did not arrive', async () => {
    const load = vi.fn().mockRejectedValueOnce(gone()).mockRejectedValueOnce(gone()).mockResolvedValueOnce('part');
    const got = loadWithRetry(load as () => Promise<string>);
    await vi.runAllTimersAsync();
    expect(await got).toBe('part');
    expect(load).toHaveBeenCalledTimes(3);
  });

  it('gives up after its few tries, with the browser\'s reason', async () => {
    const load = vi.fn().mockImplementation(() => Promise.reject(gone()));
    const got = expect(loadWithRetry(load)).rejects.toThrow('dynamically imported module');
    await vi.runAllTimersAsync();
    await got;
    expect(load).toHaveBeenCalledTimes(LOAD_RETRY_MS.length + 1);
  });

  it('does not repeat a part that arrived and is broken', async () => {
    const load = vi.fn().mockRejectedValue(new Error('x is not a function'));
    await expect(loadWithRetry(load)).rejects.toThrow('x is not a function');
    expect(load).toHaveBeenCalledTimes(1);
  });
});

describe('isLoadFailure', () => {
  it('knows each browser\'s words for it', () => {
    for (const m of ['Failed to fetch dynamically imported module: /a.js', 'error loading dynamically imported module: /a.js',
      'Importing a module script failed.', 'Unable to preload CSS for /a.css']) expect(isLoadFailure(new TypeError(m))).toBe(true);
    expect(isLoadFailure(new Error('boom'))).toBe(false);
    expect(isLoadFailure('boom')).toBe(false);
  });
});
