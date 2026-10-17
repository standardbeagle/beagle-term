// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

afterEach(() => {
  vi.doUnmock('./markdown');
  vi.restoreAllMocks();
  vi.resetModules();
});

async function freshRenderer() {
  vi.resetModules();
  return (await import('./markdown-renderer.svelte')).markdownRenderer;
}

describe('markdownRenderer', () => {
  it('has no renderer until asked, then renders markdown with math', async () => {
    const renderer = await freshRenderer();
    expect(renderer.render).toBeNull();

    await renderer.ensure();
    expect(renderer.error).toBeNull();
    const html = renderer.render!('**bold** and $x^2$');
    expect(html).toContain('<strong>bold</strong>');
    expect(html).toContain('katex');
    // Sanitization is the renderer's own (markdown.test.ts); this is the same function.
    expect(renderer.render).toBe((await import('./markdown')).renderMarkdown);
  });

  it('surfaces a failed load instead of swallowing it, and never rejects', async () => {
    // What a chunk that cannot be fetched looks like to the caller.
    vi.doMock('./markdown', () => {
      throw new Error('Failed to fetch dynamically imported module');
    });
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {});
    const renderer = await freshRenderer();

    await expect(renderer.ensure()).resolves.toBeUndefined();
    expect(renderer.render).toBeNull();
    // Vitest rewraps a throwing mock factory's message, so assert the shape, not the words.
    expect(renderer.error).toEqual(expect.any(String));
    expect(renderer.error).not.toBe('');
    expect(logged).toHaveBeenCalledWith(expect.stringContaining('[markdown]'), expect.anything());
  });
});
