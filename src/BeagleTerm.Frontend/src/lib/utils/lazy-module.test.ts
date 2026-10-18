import { describe, it, expect, vi } from 'vitest';
import { lazyModule, describeLoadError } from './lazy-module';

describe('lazyModule', () => {
  it('does not load until first asked', () => {
    const load = vi.fn(async () => ({ value: 1 }));
    lazyModule(load);
    expect(load).not.toHaveBeenCalled();
  });

  it('loads once and hands every caller the same module', async () => {
    const mod = { value: 1 };
    const load = vi.fn(async () => mod);
    const get = lazyModule(load);
    const [a, b] = await Promise.all([get(), get()]);
    expect(await get()).toBe(mod);
    expect(a).toBe(mod);
    expect(b).toBe(mod);
    expect(load).toHaveBeenCalledTimes(1);
  });

  it('surfaces a failure, then retries on the next call instead of caching it', async () => {
    const mod = { value: 2 };
    const load = vi.fn()
      .mockRejectedValueOnce(new Error('chunk failed'))
      .mockResolvedValueOnce(mod);
    const get = lazyModule(load as () => Promise<typeof mod>);
    await expect(get()).rejects.toThrow('chunk failed');
    expect(await get()).toBe(mod);
    expect(load).toHaveBeenCalledTimes(2);
  });
});

describe('describeLoadError', () => {
  it('uses the error message, and never returns an empty string', () => {
    expect(describeLoadError(new Error('Failed to fetch dynamically imported module'))).toBe(
      'Failed to fetch dynamically imported module'
    );
    expect(describeLoadError(new Error(''))).toBe('unknown error');
    expect(describeLoadError(undefined)).toBe('unknown error');
    expect(describeLoadError('boom')).toBe('boom');
  });
});
