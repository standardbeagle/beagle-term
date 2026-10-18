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

// The first test imports the real renderer chunk (marked + KaTeX and its stylesheet + DOMPurify)
// through Vite's transform pipeline. Cold, that costs 2-5s on a loaded machine (measured: 2.0,
// 3.1, 2.7, 3.2, 3.7s across passing runs, and 6 of 30 isolated runs crossed the 5s default).
// That is the load the lazy chunk exists to defer, not a hang — it always completes — so give the
// suite a budget sized for the cold import rather than the default for a unit test.
const COLD_IMPORT_BUDGET_MS = 30_000;

describe('markdownRenderer', { timeout: COLD_IMPORT_BUDGET_MS }, () => {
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
