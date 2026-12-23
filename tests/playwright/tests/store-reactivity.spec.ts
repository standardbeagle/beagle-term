// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, tabs, newTabButton, clickNewDesktop } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('store debug: initial state shows count=1', async ({ localPage: page }) => {
  const debug = page.locator('#store-debug');
  await expect(debug).toHaveAttribute('data-count', '1', { timeout: 10_000 });
});

test('store debug: count updates on new tab', async ({ localPage: page }) => {
  const debug = page.locator('#store-debug');
  await expect(debug).toHaveAttribute('data-count', '1', { timeout: 10_000 });

  await clickNewDesktop(page);
  await expect(debug).toHaveAttribute('data-count', '2', { timeout: 5_000 });
});

test('store debug: activeId changes on tab click', async ({ localPage: page }) => {
  const debug = page.locator('#store-debug');
  await expect(debug).toHaveAttribute('data-count', '1', { timeout: 10_000 });

  await clickNewDesktop(page);
  await expect(debug).toHaveAttribute('data-count', '2', { timeout: 5_000 });

  const activeIdAfterCreate = await debug.getAttribute('data-active-id');

  await tabs(page).nth(0).click();
  await page.waitForTimeout(500);

  await expect(debug).not.toHaveAttribute('data-active-id', activeIdAfterCreate!, { timeout: 10_000 });
});

test('store debug: class toggles on tab switch', async ({ localPage: page }) => {
  const debug = page.locator('#store-debug');
  await expect(debug).toHaveAttribute('data-count', '1', { timeout: 10_000 });

  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 5_000 });

  // Second tab should be active
  await expect(tabs(page).nth(1)).toHaveClass(/active/, { timeout: 5_000 });

  // Click first tab
  await tabs(page).nth(0).click();

  // First tab should become active, second should lose active
  await expect(tabs(page).nth(0)).toHaveClass(/active/, { timeout: 5_000 });
  await expect(tabs(page).nth(1)).not.toHaveClass(/active/);
});
