// e2e: linux
/**
 * The app menu (≡, top left of the rail) holds Settings and the ways of leaving the window, which used
 * to be the status bar's ⚙ Settings and ⏻ Exit…. It is a menu button: keyboard first, and nothing acts
 * from the button itself. Settings is still Ctrl+, and the keyboard help is still F1.
 */
import { test, expect } from '../fixtures/shared';
import { addDesktop, appMenu, desktopSidebar, resetAppState, tabs, textarea } from '../fixtures';
import { runLeader } from '../fixtures/leader';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const settingsDialog = (page: import('@playwright/test').Page) => page.getByRole('dialog', { name: /Settings/i });

test('≡ in the rail opens the app menu; the status bar no longer carries Settings or Exit…', async ({ localPage: page }) => {
  await page.setViewportSize({ width: 1400, height: 800 });
  await expect(page.getByTestId('status-settings')).toHaveCount(0);
  await expect(page.getByTestId('status-power')).toHaveCount(0);

  const button = desktopSidebar(page).getByTestId('app-menu');
  await expect(button).toHaveAttribute('aria-haspopup', 'menu');
  await button.click();
  const menu = page.getByTestId('app-menu-list');
  await expect(menu).toBeVisible();
  for (const id of ['app-menu-settings', 'app-menu-shortcuts', 'app-menu-help', 'app-menu-desktop-close',
    'app-menu-desktop-shutdown', 'app-menu-changelog', 'app-menu-report', 'app-menu-feedback', 'app-reload', 'app-exit', 'app-close-all']) {
    await expect(menu.getByTestId(id)).toBeVisible();
  }
  await expect(menu.getByTestId('app-reload')).toContainText('nothing stops');
  await expect(menu.getByTestId('app-exit')).toContainText('sessions keep running');
  await expect(menu.getByTestId('app-menu-settings')).toContainText('Ctrl+,');
  await page.screenshot({ path: test.info().outputPath('app-menu.png') });
  await page.locator('.status-bar').screenshot({ path: test.info().outputPath('status-bar.png') });

  // Close all asks; a "no" ends nothing and the app is still here.
  page.once('dialog', (d) => void d.dismiss());
  await menu.getByTestId('app-close-all').click();
  await expect(menu).toBeHidden();
  await expect(textarea(page)).toBeVisible();
});

test('the menu is keyboard operable: ↓ opens on the first item, arrows move, Escape returns focus', async ({ localPage: page }) => {
  const button = desktopSidebar(page).getByTestId('app-menu');
  await button.focus();
  await page.keyboard.press('ArrowDown');
  const menu = page.getByTestId('app-menu-list');
  await expect(menu).toBeVisible();
  await expect(menu.getByTestId('app-menu-settings')).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(menu.getByTestId('app-menu-shortcuts')).toBeFocused();
  await page.keyboard.press('End');
  await expect(menu.getByTestId('app-close-all')).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(menu).toBeHidden();
  await expect(button).toBeFocused();

  // Enter on the button opens it too, and Enter on an item runs it.
  await page.keyboard.press('Enter');
  await expect(menu.getByTestId('app-menu-settings')).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(settingsDialog(page)).toBeVisible({ timeout: 5_000 });
  await page.keyboard.press('Escape');
  await expect(settingsDialog(page)).toHaveCount(0, { timeout: 5_000 });
});

test('Settings still opens from Ctrl+, and the keyboard help from F1 and the menu', async ({ localPage: page }) => {
  await textarea(page).click();
  await page.keyboard.press('Control+Comma');
  await expect(settingsDialog(page)).toBeVisible({ timeout: 5_000 });
  await page.keyboard.press('Escape');
  await expect(settingsDialog(page)).toHaveCount(0, { timeout: 5_000 });

  const help = page.getByRole('dialog', { name: 'Keyboard help' });
  await appMenu(page, 'shortcuts');
  await expect(help).toBeVisible({ timeout: 5_000 });
  await page.keyboard.press('Escape');
  await expect(help).toHaveCount(0, { timeout: 5_000 });
});

test("What's new… lists the changes the dev server serves, and Escape closes it", async ({ localPage: page }) => {
  const served = (await (await page.request.get('/changelog.json')).json()) as { entries: { t: string | null }[] };
  const titled = served.entries.filter((e) => e.t).length;
  expect(titled, 'the dev server read no history from git').toBeGreaterThan(0);

  await appMenu(page, 'changelog');
  const dialog = page.getByRole('dialog', { name: "What's new" });
  await expect(dialog).toBeVisible({ timeout: 5_000 });
  await expect(dialog.locator('li')).toHaveCount(titled, { timeout: 10_000 });
  await page.screenshot({ path: test.info().outputPath('whats-new.png') });
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0, { timeout: 5_000 });
});

test('Close desktop from the menu detaches the desktop on screen', async ({ localPage: page }) => {
  await addDesktop(page);
  const before = await tabs(page).count();
  await appMenu(page, 'desktop-close');
  await expect(tabs(page)).toHaveCount(before - 1, { timeout: 10_000 });
});

test('the menu stays reachable when the rail is collapsed', async ({ localPage: page }) => {
  await textarea(page).click();
  await runLeader(page, 'view', 'sidebar:toggle-collapse');
  await expect(desktopSidebar(page)).toHaveClass(/collapsed/, { timeout: 5_000 });
  await desktopSidebar(page).getByTestId('app-menu').click();
  await expect(page.getByTestId('app-menu-list')).toBeVisible();
  await page.screenshot({ path: test.info().outputPath('app-menu-collapsed.png') });
  await page.keyboard.press('Escape');
  await runLeader(page, 'view', 'sidebar:toggle-collapse');
  await expect(desktopSidebar(page)).not.toHaveClass(/collapsed/, { timeout: 5_000 });
});
