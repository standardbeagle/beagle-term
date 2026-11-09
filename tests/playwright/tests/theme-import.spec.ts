/**
 * Settings > Appearance imports a Ghostty colour scheme: the terminal colours change, the choice is
 * remembered, and Remove puts the app back on System. Stored in this browser profile's localStorage.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const GHOSTTY = ['background = 102030', 'foreground = f0e0d0', 'palette = 1=#aa0000'].join('\n');

test('importing a Ghostty theme applies its terminal colours and can be removed', async ({ localPage: page }) => {
  await page.locator('.settings-btn').click();
  await page.getByRole('button', { name: /Appearance/ }).click();

  await page.getByLabel('Import colour scheme').setInputFiles({
    name: 'e2e-ocean.conf',
    mimeType: 'text/plain',
    buffer: Buffer.from(GHOSTTY)
  });

  const chosen = page.getByRole('button', { name: 'e2e-ocean', exact: true });
  await expect(chosen).toBeVisible({ timeout: 10_000 });
  await expect(chosen).toHaveClass(/selected/);
  await expect
    .poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--term-bg').trim()))
    .toBe('#102030');

  await page.getByRole('button', { name: 'Remove e2e-ocean' }).click();
  await expect(page.getByRole('button', { name: 'e2e-ocean', exact: true })).toHaveCount(0);
  await expect
    .poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--term-bg').trim()))
    .not.toBe('#102030');
});
