import { test, expect } from '@playwright/test';
import { closeAllSessions, tabs, activeTab, newTabButton } from '../fixtures';

/**
 * Desktop Layout Persistence tests.
 *
 * These test the SQLite-backed desktop save/restore cycle:
 *   1. Create/rename/reorder desktops with ?auto-session (starts a PS session)
 *   2. Wait for the debounced save (500ms → wait 800ms to be safe)
 *   3. Reload to "/" (no ?auto-session) so restoration runs without being
 *      skipped by the auto-session guard
 *   4. Verify the restored DOM state
 *
 * Each test uses its own BrowserContext (test-scoped) because worker-scoped
 * localPage cannot be reloaded independently across tests.
 */

test.describe('Desktop Layout Persistence', () => {
  test.beforeEach(async () => {
    await closeAllSessions();
  });

  test('desktop layout persists across page reload', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      // Start with auto-session to create a local PS session
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Create a second desktop
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(2, { timeout: 5_000 });

      // Wait for debounced save to fire
      await page.waitForTimeout(800);

      // Reload without auto-session so restoration runs cleanly
      await page.goto('/');
      await page.waitForTimeout(1500); // Let restore complete

      // Both desktops should be restored
      await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
    } finally {
      await context.close();
    }
  });

  test('multiple desktops with names persist', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Create two more desktops (3 total)
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(2, { timeout: 5_000 });
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(3, { timeout: 5_000 });

      // Rename each desktop
      const names = ['Alpha', 'Beta', 'Gamma'];
      for (let i = 0; i < 3; i++) {
        await tabs(page).nth(i).dblclick();
        const renameInput = page.locator('.tab-rename-input');
        await expect(renameInput).toBeVisible({ timeout: 3_000 });
        await renameInput.fill(names[i]);
        await renameInput.press('Enter');
        await expect(renameInput).not.toBeVisible({ timeout: 3_000 });
      }

      // Verify names are set before save
      const tabNames = await tabs(page).locator('.tab-name').allTextContents();
      expect(tabNames).toEqual(names);

      // Wait for debounced save
      await page.waitForTimeout(800);

      // Reload without auto-session
      await page.goto('/');
      await page.waitForTimeout(1500);

      // All three desktops with correct names should be restored
      await expect(tabs(page)).toHaveCount(3, { timeout: 10_000 });
      const restoredNames = await tabs(page).locator('.tab-name').allTextContents();
      expect(restoredNames).toEqual(names);
    } finally {
      await context.close();
    }
  });

  test('active desktop restored on reload', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Create a second desktop and rename both for identification
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(2, { timeout: 5_000 });

      // Rename tab 1
      await tabs(page).nth(0).click();
      await tabs(page).nth(0).dblclick();
      const renameInput = page.locator('.tab-rename-input');
      await expect(renameInput).toBeVisible();
      await renameInput.fill('First');
      await renameInput.press('Enter');

      // Rename tab 2
      await tabs(page).nth(1).click();
      await tabs(page).nth(1).dblclick();
      await expect(renameInput).toBeVisible();
      await renameInput.fill('Second');
      await renameInput.press('Enter');

      // Make the first tab active (click it)
      await tabs(page).nth(0).click();
      await expect(tabs(page).nth(0)).toHaveClass(/active/);

      // Wait for debounced save
      await page.waitForTimeout(800);

      // Reload without auto-session
      await page.goto('/');
      await page.waitForTimeout(1500);

      // The first tab should be active after restore
      await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
      await expect(activeTab(page).locator('.tab-name')).toHaveText('First', { timeout: 5_000 });
    } finally {
      await context.close();
    }
  });

  test('desktop order preserved after reload', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Create 3 desktops total and name them with order indicators
      await newTabButton(page).click();
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(3, { timeout: 5_000 });

      const orderedNames = ['One', 'Two', 'Three'];
      for (let i = 0; i < 3; i++) {
        await tabs(page).nth(i).dblclick();
        const renameInput = page.locator('.tab-rename-input');
        await expect(renameInput).toBeVisible({ timeout: 3_000 });
        await renameInput.fill(orderedNames[i]);
        await renameInput.press('Enter');
        await expect(renameInput).not.toBeVisible({ timeout: 3_000 });
      }

      // Wait for debounced save
      await page.waitForTimeout(800);

      // Reload without auto-session
      await page.goto('/');
      await page.waitForTimeout(1500);

      await expect(tabs(page)).toHaveCount(3, { timeout: 10_000 });
      const restoredNames = await tabs(page).locator('.tab-name').allTextContents();
      expect(restoredNames).toEqual(orderedNames);
    } finally {
      await context.close();
    }
  });

  test('renamed desktop persists name', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Rename the single desktop
      const customName = 'My Workspace';
      await activeTab(page).dblclick();
      const renameInput = page.locator('.tab-rename-input');
      await expect(renameInput).toBeVisible({ timeout: 3_000 });
      await renameInput.fill(customName);
      await renameInput.press('Enter');
      await expect(renameInput).not.toBeVisible();

      // Verify rename took effect
      await expect(activeTab(page).locator('.tab-name')).toHaveText(customName);

      // Wait for debounced save
      await page.waitForTimeout(800);

      // Reload without auto-session
      await page.goto('/');
      await page.waitForTimeout(1500);

      // The renamed desktop should be restored with its custom name
      await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
      await expect(activeTab(page).locator('.tab-name')).toHaveText(customName, { timeout: 5_000 });
    } finally {
      await context.close();
    }
  });

  test('empty state after clearing all desktops', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Create a second desktop, rename it, then close it so only one remains
      await newTabButton(page).click();
      await expect(tabs(page)).toHaveCount(2, { timeout: 5_000 });

      // Close the second tab (close button on last tab)
      const secondTab = tabs(page).nth(1);
      await secondTab.locator('.tab-close').click({ force: true });
      await expect(tabs(page)).toHaveCount(1, { timeout: 5_000 });

      // Wait for debounced save
      await page.waitForTimeout(800);

      // Reload without auto-session — should get exactly 1 desktop
      await page.goto('/');
      await page.waitForTimeout(1500);

      // One desktop should remain (the original one, or a fresh default)
      await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
    } finally {
      await context.close();
    }
  });

  test('rapid desktop create/delete settles correctly', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      await page.goto('/?auto-session');
      await expect(tabs(page)).toHaveCount(1, { timeout: 15_000 });

      // Rapidly create 4 more desktops
      for (let i = 0; i < 4; i++) {
        await newTabButton(page).click();
      }
      await expect(tabs(page)).toHaveCount(5, { timeout: 5_000 });

      // Rapidly close 2 of them (from the end)
      for (let i = 0; i < 2; i++) {
        const count = await tabs(page).count();
        await tabs(page).nth(count - 1).locator('.tab-close').click({ force: true });
      }
      await expect(tabs(page)).toHaveCount(3, { timeout: 5_000 });

      // Rename the surviving tabs for verification
      const finalNames = ['Rapid-A', 'Rapid-B', 'Rapid-C'];
      for (let i = 0; i < 3; i++) {
        await tabs(page).nth(i).dblclick();
        const renameInput = page.locator('.tab-rename-input');
        await expect(renameInput).toBeVisible({ timeout: 3_000 });
        await renameInput.fill(finalNames[i]);
        await renameInput.press('Enter');
        await expect(renameInput).not.toBeVisible({ timeout: 3_000 });
      }

      // Wait for the debounced save — the rapid mutations should coalesce
      // into a single final save after the last change + 500ms debounce
      await page.waitForTimeout(800);

      // Reload without auto-session
      await page.goto('/');
      await page.waitForTimeout(1500);

      // Exactly 3 desktops with the correct names should be restored
      await expect(tabs(page)).toHaveCount(3, { timeout: 10_000 });
      const restoredNames = await tabs(page).locator('.tab-name').allTextContents();
      expect(restoredNames).toEqual(finalNames);
    } finally {
      await context.close();
    }
  });
});
