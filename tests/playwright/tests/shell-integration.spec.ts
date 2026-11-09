/**
 * In a real PTY: a program's OSC 52 sets the clipboard, a query is refused, and OSC 133;A prompt
 * marks let Ctrl+Shift+Up/Down jump between prompts.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, focusXterm, xtermContainer } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function openBash(page: import('@playwright/test').Page) {
  await textarea(page).fill('/x bash');
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toContainText('$', { timeout: 45_000 });
  await focusXterm(page);
}

const viewportY = (page: import('@playwright/test').Page) =>
  page.evaluate(() => {
    const el = document.querySelector('.desktop-content:not(.hidden) .xterm') as
      | (HTMLElement & { __beagleXterm?: { buffer: { active: { viewportY: number } } } })
      | null;
    return el?.__beagleXterm?.buffer.active.viewportY ?? -1;
  });

test('OSC 52 from a program sets the clipboard; a query leaves it alone', async ({ localPage: page }) => {
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.evaluate(() => navigator.clipboard.writeText('before'));
  await openBash(page);

  await page.keyboard.type(`printf '\\033]52;c;?\\007'`);
  await page.keyboard.press('Enter');
  await page.waitForTimeout(500);
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe('before');

  await page.keyboard.type(`printf '\\033]52;c;%s\\007' "$(printf osc52-e2e | base64)"`);
  await page.keyboard.press('Enter');
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText()), { timeout: 10_000 }).toBe('osc52-e2e');
});

test('Ctrl+Shift+Up/Down jump between OSC 133 prompt marks', async ({ localPage: page }) => {
  await openBash(page);
  // Three marked prompts far enough apart that the viewport has to move between them.
  await page.keyboard.type(
    `for n in 1 2 3; do printf '\\033]133;A\\007PROMPT-%s\\n' $n; seq 1 60 | sed 's/^/pad /'; done; echo DONE-MARK`
  );
  await page.keyboard.press('Enter');
  await expect(xtermContainer(page)).toContainText('DONE-MARK', { timeout: 20_000 });
  await page.waitForTimeout(300);

  const bottom = await viewportY(page);
  await page.keyboard.press('Control+Shift+ArrowUp');
  const up1 = await viewportY(page);
  expect(up1).toBeLessThan(bottom);
  await page.keyboard.press('Control+Shift+ArrowUp');
  const up2 = await viewportY(page);
  expect(up2).toBeLessThan(up1);
  await page.keyboard.press('Control+Shift+ArrowDown');
  expect(await viewportY(page)).toBe(up1);
});
