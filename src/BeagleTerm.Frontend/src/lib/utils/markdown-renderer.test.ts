// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';

// The failed-load case lives in markdown-renderer-failure.test.ts. It needs a renderer that has
// never loaded, and getting one here meant `vi.resetModules()`, which re-evaluates Svelte's client
// runtime in the same happy-dom window: its dev guard then trips on the `$state` getter the first
// copy installed (rune_outside_svelte) and the test never ran. A file of its own is a fresh window.
async function freshRenderer() {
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
});
