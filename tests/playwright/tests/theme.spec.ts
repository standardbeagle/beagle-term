// e2e: linux
import { test, expect, type Page } from '@playwright/test';

// Theme is applied purely client-side at load (main.ts -> themeStore.init()),
// so these don't need a backend session. Each test uses its own page with a
// forced color scheme.

async function surfaceBase(page: Page): Promise<string> {
  return page.evaluate(() =>
    getComputedStyle(document.documentElement).getPropertyValue('--surface-base').trim()
  );
}

async function appearance(page: Page): Promise<string | undefined> {
  return page.evaluate(() => document.documentElement.dataset.appearance);
}

test.describe('theme follows prefers-color-scheme', () => {
  test('dark scheme applies dark surface', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#1e1e1e');
    expect(await appearance(page)).toBe('dark');
  });

  test('light scheme applies light surface', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'light' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#ffffff');
    expect(await appearance(page)).toBe('light');
  });

  test('no-preference resolves to the light default', async ({ page }) => {
    // We key off the dark query; with no OS preference the dark query is false,
    // so the app uses the light default. (On real Windows the OS always reports
    // a concrete light/dark setting, so this case is effectively test-only.)
    await page.emulateMedia({ colorScheme: 'no-preference' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#ffffff');
    expect(await appearance(page)).toBe('light');
  });

  test('live OS change re-themes without reload', async ({ page }) => {
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto('/');
    await expect.poll(() => surfaceBase(page)).toBe('#1e1e1e');

    await page.emulateMedia({ colorScheme: 'light' });
    await expect.poll(() => surfaceBase(page)).toBe('#ffffff');
    expect(await appearance(page)).toBe('light');

    await page.emulateMedia({ colorScheme: 'dark' });
    await expect.poll(() => surfaceBase(page)).toBe('#1e1e1e');
  });
});
