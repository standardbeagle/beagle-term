// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';
import { perfBudget } from '../../test-setup/perf-budget';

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
// That is the load the lazy chunk exists to defer, not a hang — it always completes — so it is
// held only by the suite's hang bound (vite.config.ts testTimeout), and its time is a budget that
// reports, never fails: an overrun is a lead on the chunk's size, or a loaded machine.
const COLD_IMPORT_BUDGET_MS = 5_000;

describe('markdownRenderer', () => {
  it('has no renderer until asked, then renders markdown with math', async () => {
    const started = performance.now();
    const renderer = await freshRenderer();
    expect(renderer.render).toBeNull();

    await renderer.ensure();
    perfBudget('cold import of the markdown renderer chunk', performance.now() - started, COLD_IMPORT_BUDGET_MS);
    expect(renderer.error).toBeNull();
    const html = renderer.render!('**bold** and $x^2$');
    expect(html).toContain('<strong>bold</strong>');
    expect(html).toContain('katex');
    // Sanitization is the renderer's own (markdown.test.ts); this is the same function.
    expect(renderer.render).toBe((await import('./markdown')).renderMarkdown);
  });
});
