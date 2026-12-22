// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures/index';

/**
 * A finished inline terminal is a record, not a scroller. A long output (a `git pull` listing every file
 * it created) used to end with two pairs of scrollbars: the output's own, and a second pair inside the
 * finished block. The output's vertical scrollbar appeared after the block had sized its terminal to the
 * wider pane, so the block stuck out sideways, and its text copy (`.pty-text`) scrolled inside it.
 */

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a finished block with more output than the pane holds adds no scrollbars of its own', async ({
  localPage: page,
}) => {
  test.setTimeout(120_000);

  // ~200 lines on every host (no pager: in a terminal git would page it and never exit): taller than the pane, so the output scroller gets its vertical scrollbar.
  await runCommand(page, 'git --no-pager help -a');
  const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
  const text = block.locator('.inline-pty.exited .pty-text');
  await expect(text).toContainText('git', { timeout: 30_000 });

  const sizes = await page.evaluate(() => {
    const pre = [...document.querySelectorAll<HTMLElement>(
      '.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block .inline-pty.exited .pty-text',
    )].pop()!;
    const scroller = pre.closest<HTMLElement>('.pane, .output-container')!;
    return {
      pre: { sw: pre.scrollWidth, cw: pre.clientWidth, sh: pre.scrollHeight, ch: pre.clientHeight, ox: getComputedStyle(pre).overflowX, oy: getComputedStyle(pre).overflowY },
      scroller: { sw: scroller.scrollWidth, cw: scroller.clientWidth, sh: scroller.scrollHeight, ch: scroller.clientHeight },
    };
  });

  // The output really is taller than its scroller: this is the case that broke.
  expect(sizes.scroller.sh).toBeGreaterThan(sizes.scroller.ch);
  // The output does not scroll sideways.
  expect(sizes.scroller.sw).toBeLessThanOrEqual(sizes.scroller.cw);
  // The finished block's text is not a scroller of its own.
  expect(sizes.pre.ox).toBe('hidden');
  expect(sizes.pre.oy).toBe('hidden');
});
