import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  ptyLayer,
  xtermContainer,
  focusXterm,
  readXtermContent,
  readXtermGeometry,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('xterm refits after viewport resize and remains interactive', async ({ localPage: page }) => {
  await page.setViewportSize({ width: 900, height: 600 });
  await textarea(page).fill('/x pwsh');
  await textarea(page).press('Enter');

  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await expect.poll(() => readXtermGeometry(page), { timeout: 10_000 }).not.toBeNull();
  const before = await readXtermGeometry(page);

  await page.setViewportSize({ width: 1400, height: 900 });
  await expect.poll(async () => {
    const current = await readXtermGeometry(page);
    return current && before && (current.cols !== before.cols || current.rows !== before.rows);
  }, { timeout: 10_000 }).toBe(true);

  await focusXterm(page);
  await page.keyboard.type('Write-Output "resize-still-interactive"');
  await page.keyboard.press('Enter');
  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('resize-still-interactive');

  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
  await expect(ptyLayer(page)).toBeHidden({ timeout: 20_000 });
});
