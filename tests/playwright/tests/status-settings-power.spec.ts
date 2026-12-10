/**
 * Settings and the window's power acts are named on the status bar and reachable three more ways:
 * Ctrl+,, the ⋯ menu and Go to. The power control opens a menu; nothing acts from the button itself.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, statusMenu, textarea } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const settingsDialog = (page: import('@playwright/test').Page) => page.getByRole('dialog', { name: /Settings/i });

test('the status bar names Settings and Exit…, and the power menu says what each act does', async ({ localPage: page }) => {
  await page.setViewportSize({ width: 1400, height: 800 });
  const settings = page.getByTestId('status-settings');
  const power = page.getByTestId('status-power');
  await expect(settings).toContainText('Settings');
  await expect(power).toContainText('Exit…');
  await page.locator('.status-bar').screenshot({ path: test.info().outputPath('status-bar-wide.png') });

  await power.click();
  const menu = page.getByTestId('power-menu');
  await expect(menu).toBeVisible();
  await expect(menu.getByRole('menuitem')).toHaveCount(3);
  await expect(menu.getByTestId('app-reload')).toContainText('nothing stops');
  await expect(menu.getByTestId('app-exit')).toContainText('sessions keep running');
  await expect(menu.getByTestId('app-close-all')).toContainText('Close all…');
  await page.screenshot({ path: test.info().outputPath('power-menu.png') });

  // Close all asks; a "no" ends nothing and the app is still here.
  page.once('dialog', (d) => void d.dismiss());
  await menu.getByTestId('app-close-all').click();
  await expect(menu).toBeHidden();
  await expect(textarea(page)).toBeVisible();

  // Narrow (the tablet): the glyphs stay, the names go to the tooltip.
  await page.setViewportSize({ width: 820, height: 800 });
  await expect(settings.locator('.status-label')).toBeHidden();
  await expect(settings).toHaveAttribute('title', /Settings/);
  await page.locator('.status-bar').screenshot({ path: test.info().outputPath('status-bar-narrow.png') });
  await page.setViewportSize({ width: 1400, height: 800 });
});

test('Settings opens from Ctrl+, and from the ⋯ menu', async ({ localPage: page }) => {
  await textarea(page).click();
  await page.keyboard.press('Control+Comma');
  await expect(settingsDialog(page)).toBeVisible({ timeout: 5_000 });
  await page.keyboard.press('Escape');
  await expect(settingsDialog(page)).toHaveCount(0, { timeout: 5_000 });

  await statusMenu(page, 'settings');
  await expect(settingsDialog(page)).toBeVisible({ timeout: 5_000 });
  await page.keyboard.press('Escape');
  await expect(settingsDialog(page)).toHaveCount(0, { timeout: 5_000 });
});
