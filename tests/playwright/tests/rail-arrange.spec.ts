// e2e: linux
/**
 * The rail's tabs as the user arranges them: hiding puts a tab under More, the arrangement survives a reload, and
 * the words show wherever they fit. BEAGLE_E2E_RAIL_PICTURES names a directory for pictures of each state.
 */
import type { Page } from '@playwright/test';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import { desktopSidebar, resetAppState } from '../fixtures';
import { fixedDesktops, fixedTerminals, routeFixedHost } from '../fixtures/fixed-desktop';

const bar = (page: Page) => page.getByTestId('rail-lenses');
const tab = (page: Page, id: string) => bar(page).locator(`[data-lens="${id}"]`);
const more = (page: Page) => page.getByTestId('rail-more');
const panel = (page: Page) => page.getByTestId('rail-arrange');
const item = (page: Page, name: string) => page.locator('.context-menu').getByRole('menuitem', { name, exact: true });
const lenses = (page: Page) => bar(page).locator('[data-lens]').evaluateAll((els) => els.map((e) => (e as HTMLElement).dataset.lens));

async function openArrange(page: Page) {
  await tab(page, 'sessions').click({ button: 'right' });
  await item(page, 'Arrange tabs…').click();
  await expect(panel(page)).toBeVisible();
}

async function picture(page: Page, name: string) {
  const dir = process.env.BEAGLE_E2E_RAIL_PICTURES;
  if (!dir) return;
  for (const scheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme: scheme });
    await page.waitForTimeout(500); // the colours fade over
    await page.screenshot({ path: join(dir, `${name}-${scheme}.png`), animations: 'disabled' });
  }
}

test.beforeEach(async ({ localPage }) => {
  await localPage.setViewportSize({ width: 1440, height: 900 });
  await resetAppState(localPage);
});

test.afterEach(async ({ localPage }) => {
  // In a narrow window Escape puts the rail away, and its tabs with it.
  await localPage.setViewportSize({ width: 1440, height: 900 });
  await localPage.keyboard.press('Escape');
  if (!(await panel(localPage).isVisible())) await openArrange(localPage);
  await panel(localPage).getByRole('button', { name: 'Reset' }).click();
  await localPage.keyboard.press('Escape');
  await expect(more(localPage)).toHaveCount(0);
});

test('hidden tabs are under More, with words in the bar, and stay so after a reload', async ({ localPage: page }) => {
  await expect(more(page)).toHaveCount(0);
  await picture(page, '1-standard');
  await openArrange(page);
  for (const name of ['Inbox', 'Backlog', 'Fleet']) await panel(page).getByRole('checkbox', { name }).uncheck();
  await expect(panel(page).getByRole('checkbox', { name: 'Desktops' })).toBeDisabled();
  // The panel leaves the bar in sight, also where a wider font gives the words a line of their own under the buttons.
  const line = (await page.locator('.lens-bar').boundingBox())!;
  const buttons = (await desktopSidebar(page).locator('.new-btn').boundingBox())!;
  const top = (await panel(page).boundingBox())!.y;
  expect(top).toBeGreaterThanOrEqual(line.y + line.height);
  expect(top).toBeGreaterThanOrEqual(buttons.y + 2 * buttons.height);
  await picture(page, '2-arranging');
  await page.keyboard.press('Escape');
  await expect(panel(page)).toHaveCount(0);
  await expect.poll(() => lenses(page)).toEqual(['sessions', 'projects']);
  // The words are drawn, whole, and nothing in the header sticks out of the rail.
  for (const id of ['sessions', 'projects']) {
    await expect(tab(page, id).locator('.lbl')).toBeVisible();
    expect(await tab(page, id).evaluate((t) => t.scrollWidth - t.clientWidth)).toBeLessThanOrEqual(0);
  }
  const rail = (await desktopSidebar(page).boundingBox())!;
  const at = (await more(page).boundingBox())!;
  expect(at.x + at.width).toBeLessThanOrEqual(rail.x + rail.width);
  await picture(page, '3-two-tabs');

  await page.reload();
  await expect.poll(() => lenses(page), { timeout: 30_000 }).toEqual(['sessions', 'projects']);

  await more(page).click();
  await picture(page, '4-more');
  await item(page, 'Fleet').click();
  await expect(tab(page, 'fleet')).toHaveAttribute('aria-selected', 'true');
  await expect(tab(page, 'fleet')).toBeFocused();
  await tab(page, 'sessions').click();
  await expect(tab(page, 'fleet')).toHaveCount(0);
});

test('the panel works from the keyboard', async ({ localPage: page }) => {
  await openArrange(page);
  await expect(panel(page).getByRole('checkbox', { name: 'Inbox' })).toBeFocused();
  // Past Inbox's one button that works (down); the Desktops checkbox is disabled.
  await page.keyboard.press('Tab');
  await page.keyboard.press('Tab');
  await expect(panel(page).getByRole('button', { name: 'Move Desktops up' })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect.poll(() => lenses(page)).toEqual(['sessions', 'inbox', 'projects', 'backlog', 'fleet']);
  await expect(panel(page).getByRole('button', { name: 'Move Desktops down' })).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(panel(page)).toHaveCount(0);
  await expect(tab(page, 'sessions')).toBeFocused();
  await page.keyboard.press('ArrowRight');
  await expect(tab(page, 'inbox')).toHaveAttribute('aria-selected', 'true');
  await tab(page, 'sessions').click();
});

test('in a narrow window the panel stays inside it', async ({ localPage: page }) => {
  await page.setViewportSize({ width: 390, height: 260 });
  await desktopSidebar(page).getByTestId('rail-collapse').click();
  await openArrange(page);
  const box = (await panel(page).boundingBox())!;
  expect(box.x).toBeGreaterThanOrEqual(0);
  expect(box.x + box.width).toBeLessThanOrEqual(390);
  expect(box.y + box.height).toBeLessThanOrEqual(260);
  await panel(page).getByRole('button', { name: 'Reset' }).scrollIntoViewIfNeeded();
  await expect(panel(page).getByRole('button', { name: 'Reset' })).toBeInViewport();
  await page.setViewportSize({ width: 390, height: 800 });
  await picture(page, '5-narrow');
  await page.keyboard.press('Escape');
});

test('with nothing arranged the header is the one line it always was, at every width', async ({ browser, baseURL }) => {
  test.setTimeout(180_000);
  for (const width of [180, 264, 350, 420]) {
    const context = await browser.newContext({ baseURL, viewport: { width: 1400, height: 900 } });
    try {
      const page = await context.newPage();
      const now = Date.now();
      await routeFixedHost(page, { terminals: fixedTerminals(now).slice(0, 5), desktops: fixedDesktops(now), seen: [],
        prefs: { 'sidebar.width': String(width), 'sidebar.introSeen': 'true' } });
      await page.goto('/');
      await expect(tab(page, 'inbox')).toBeVisible({ timeout: 60_000 });
      await expect.poll(async () => Math.round((await desktopSidebar(page).boundingBox())!.width)).toBe(width);
      const header = page.locator('nav.sidebar .sidebar-header');
      const at = await header.evaluate((h) => ['.lens', '.new-btn'].map((s) => {
        const r = h.querySelector(s)!.getBoundingClientRect();
        return (r.top + r.bottom) / 2;
      }));
      expect(Math.abs(at[0] - at[1]), `${width}px`).toBeLessThan(4);
      await expect.poll(() => lenses(page)).toEqual(['inbox', 'sessions', 'projects', 'backlog', 'fleet']);
      const dir = process.env.BEAGLE_E2E_RAIL_PICTURES;
      if (dir) await header.screenshot({ path: join(dir, `header-${width}.png`), animations: 'disabled' });
    } finally {
      await context.close();
    }
  }
});
