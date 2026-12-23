// e2e: linux
/**
 * Settings > Appearance imports a Ghostty colour scheme: the terminal colours change, the choice is
 * remembered, and deleting it puts the app back on System. Stored in this browser profile's localStorage.
 */
import { test, expect } from '../fixtures/shared';
import { openSettings, resetAppState } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const GHOSTTY = ['background = 102030', 'foreground = f0e0d0', 'palette = 1=#aa0000'].join('\n');

test('importing a Ghostty theme applies its terminal colours and can be removed', async ({ localPage: page }) => {
  await openSettings(page);
  await page.getByRole('button', { name: /Appearance/ }).click();

  // The visible "Import from file…" button opens this hidden input.
  await page.locator('input[type="file"][aria-label="Import colour scheme"]').setInputFiles({
    name: 'e2e-ocean.conf',
    mimeType: 'text/plain',
    buffer: Buffer.from(GHOSTTY)
  });

  // Imported, listed, and chosen as the scheme.
  const imported = page.getByRole('list', { name: 'schemes' });
  await expect(imported.getByText('e2e-ocean', { exact: true })).toBeVisible({ timeout: 10_000 });
  await expect(page.getByRole('combobox', { name: 'Scheme' }).locator('option:checked')).toHaveText('e2e-ocean');
  await expect
    .poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--term-bg').trim()))
    .toBe('#102030');

  // Deleting it goes at once (it can be undone) and puts the app back on System.
  await page.getByRole('button', { name: 'Delete e2e-ocean' }).click();
  await expect(imported.getByText('e2e-ocean', { exact: true })).toHaveCount(0);
  // The scheme list's own Undo. Page-wide, "Undo" also matches the rail's toast for a desktop
  // resetAppState just closed ("Closed \"Desktop 2\"" · Undo), a strict-mode violation.
  await expect(page.getByLabel('Imported schemes').getByRole('button', { name: 'Undo' })).toBeVisible();
  await expect(page.getByRole('combobox', { name: 'Scheme' })).toHaveValue('system');
  await expect
    .poll(() => page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--term-bg').trim()))
    .not.toBe('#102030');

  // The page is the worker's shared one: a Settings dialog left open covers the next spec's
  // resetAppState clicks (window-commands timed out in its beforeEach on exactly that).
  await page.getByRole('button', { name: 'Close settings' }).click();
  await expect(page.getByRole('dialog', { name: 'Settings' })).toHaveCount(0);
});
