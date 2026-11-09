/**
 * The problem-report form opens from Settings > General, shows a redacted preview, and closes.
 * Nothing is sent anywhere: the form only previews and saves locally.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('Settings has a Report a problem button that opens the form, and Close dismisses it', async ({ localPage: page }) => {
  await page.locator('.settings-btn').click();
  await page.getByRole('button', { name: /Report a problem/ }).click();

  const dialog = page.getByRole('dialog', { name: 'Report a problem' });
  await expect(dialog).toBeVisible({ timeout: 10_000 });
  // Settings stepped aside so the form is not stacked under it.
  await expect(page.getByRole('dialog', { name: /Settings/i })).toHaveCount(0);
  await expect(dialog.getByRole('checkbox', { name: /Hide my user name/ })).toBeChecked();

  await dialog.getByRole('button', { name: 'Close' }).click();
  await expect(dialog).toHaveCount(0);
});
