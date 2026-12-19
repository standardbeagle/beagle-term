// @vitest-environment happy-dom
import { describe, it, expect, vi } from 'vitest';

// What a chunk that cannot be fetched looks like to the caller. Its own file so the renderer has
// never loaded (see markdown-renderer.test.ts for why resetting modules is not an option).
vi.mock('./markdown', () => {
  throw new Error('Failed to fetch dynamically imported module');
});

import { markdownRenderer as renderer } from './markdown-renderer.svelte';

describe('markdownRenderer when its chunk cannot load', () => {
  it('surfaces a failed load instead of swallowing it, and never rejects', async () => {
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {});

    await expect(renderer.ensure()).resolves.toBeUndefined();
    expect(renderer.render).toBeNull();
    // Vitest rewraps a throwing mock factory's message, so assert the shape, not the words.
    expect(renderer.error).toEqual(expect.any(String));
    expect(renderer.error).not.toBe('');
    expect(logged).toHaveBeenCalledWith(expect.stringContaining('[markdown]'), expect.anything());
  });

  it('tries again on the next ensure rather than caching the failure', async () => {
    // Vitest 4's spyOn hands back the spy the test above installed, calls included: count from here.
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {});
    logged.mockClear();
    await renderer.ensure();
    await renderer.ensure();
    expect(logged).toHaveBeenCalledTimes(2);
  });
});
