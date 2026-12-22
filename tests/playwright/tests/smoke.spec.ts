// e2e: linux
/**
 * Raw loading tests — cold start, no session reuse.
 * These are the ONLY tests that navigate to a fresh page per test.
 * All other spec files share a single page+session via resetAppState().
 */
import { test, expect } from '@playwright/test';
import { textarea, statusBar, gotoApp } from '../fixtures';

test('app loads with status bar and title', async ({ page }) => {
  await page.goto('/');

  // The assertions wait for the app themselves (was a 3s sleep after goto).
  await expect(statusBar(page)).toBeVisible({ timeout: 10_000 });
  await expect(page).toHaveTitle('Beagle Terminal');
});

test('auto-session starts command input directly', async ({ page }) => {
  await gotoApp(page);

  await expect(textarea(page)).toBeVisible();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/);
  await expect(statusBar(page)).toBeVisible();
});
