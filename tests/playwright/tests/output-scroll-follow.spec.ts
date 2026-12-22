// e2e: linux
/**
 * The history follows new output only while it is scrolled to the bottom.
 *
 * Terminal.svelte pinned the history to its bottom every time the desktop's execution list was
 * re-derived — which live terminals do constantly — so with three xterms running the user could
 * not scroll up to the first one: the page dropped back to the bottom on the next update.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea } from '../fixtures';
import type { Page } from '@playwright/test';

const HISTORY = '.desktop-content:not(.hidden) .output-container';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

function scrollState(page: Page) {
  return page.locator(HISTORY).evaluate((el) => ({
    top: el.scrollTop,
    fromBottom: el.scrollHeight - el.scrollTop - el.clientHeight,
  }));
}

test('a history scrolled up stays put while output streams, and follows again at the bottom', async ({ localPage: page }) => {
  test.setTimeout(90_000);

  // Taller than the viewport, so there is somewhere to scroll to.
  await runCommand(page, '1..300');
  await expect.poll(async () => (await scrollState(page)).top, { timeout: 10_000 }).toBeGreaterThan(200);

  // A command that keeps producing output for a while. Submitting it follows (a new command).
  const ta = textarea(page);
  await ta.fill('1..60 | ForEach-Object { "tick-$_"; Start-Sleep -Milliseconds 200 }');
  await ta.press('Enter');
  const history = page.locator(HISTORY);
  await expect(history).toContainText('tick-2', { timeout: 30_000 });

  // The user scrolls up to the top while it streams...
  await history.evaluate((el) => { el.scrollTop = 0; });
  await expect(history).toContainText('tick-12', { timeout: 30_000 });
  // ...and the output that arrived since did not pull the view back down.
  expect((await scrollState(page)).top).toBeLessThan(50);

  // Back at the bottom, following resumes.
  await history.evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await expect(history).toContainText('tick-25', { timeout: 30_000 });
  await expect.poll(async () => (await scrollState(page)).fromBottom, { timeout: 5_000 }).toBeLessThan(30);

  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
});
