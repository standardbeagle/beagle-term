// e2e: linux
/**
 * The dock's columns are shown and hidden one by one (`DockView` in lib/utils/dock-columns.ts).
 *
 *   - × on a column hides that column only: it takes 0 px, the content gets its room, what is in it stays docked, and
 *     the status bar counts it and brings it back in one click. All four combinations.
 *   - "Icons only" / "Minis only" (the dock's menu, the status bar's) draw EVERY docked terminal as one kind, and
 *     "Minis and icons" puts each back in the column it came from.
 *   - A dock lands where it is seen; Ctrl+Shift+F opens the column its card is in.
 *   - It survives a reload, and a second desktop's columns are its own.
 */
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { addDesktop, clearBackgroundWork, resetAppState, sidebar as dock, statusMenu, tabs, textarea, unfoldActiveDesktop } from '../fixtures';
import { dockOpen } from '../fixtures/dock';

const columns = (page: Page) => dock(page).locator('[data-testid="dock-column"]');
const mini = (page: Page) => dock(page).locator('[data-testid="dock-column"][data-column-type="preview"]');
const icon = (page: Page) => dock(page).locator('[data-testid="dock-column"][data-column-type="compact"]');
const cards = (page: Page) => dock(page).getByTestId('dock-card');
const chip = (page: Page) => page.getByTestId('status-dock-hidden');
const rows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const contentWidth = (page: Page) =>
  page.locator('.desktop-content:not(.hidden)').first().evaluate((el) => Math.round(el.getBoundingClientRect().width));
const dockWidth = (page: Page) => dock(page).evaluate((el) => Math.round(el.getBoundingClientRect().width));
const idsIn = (page: Page, column: ReturnType<typeof mini>) =>
  column.getByTestId('dock-card').evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));

async function addProcess(page: Page): Promise<void> {
  const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]');
  if (await folded.count()) {
    await folded.first().focus();
    await page.keyboard.press('ArrowRight');
  }
  const before = await rows(page).count();
  await statusMenu(page, 'new');
  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill('local');
  await page.locator('.autocomplete-item').first().click();
  await expect(rows(page)).toHaveCount(Math.max(before + 1, 2), { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

/** Docks the first process that is not docked yet, from its row's menu; returns its id. */
async function dockOne(page: Page): Promise<string> {
  // A reload folds the rail.
  await unfoldActiveDesktop(page);
  const menu = page.locator('.context-menu');
  for (let i = 0; i < await rows(page).count(); i++) {
    const id = (await rows(page).nth(i).getAttribute('data-process-id'))!;
    await rows(page).nth(i).click({ button: 'right' });
    await expect(menu).toBeVisible({ timeout: 3_000 });
    const item = menu.locator('.context-menu-item', { hasText: /Dock to/ });
    if (await item.count()) {
      await item.click();
      return id;
    }
    await page.keyboard.press('Escape');
    await expect(menu).toBeHidden({ timeout: 3_000 });
  }
  throw new Error('no undocked process on the active desktop');
}

async function dockView(page: Page, view: 'both' | 'icons' | 'minis'): Promise<void> {
  await dock(page).getByTestId('dock-view-menu').click();
  await page.getByTestId(`dock-view-${view}`).click();
}

test.describe('what the dock shows', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('each column hides by itself, icons only shows every terminal, and it all comes back', async ({ localPage: page }, testInfo) => {
    test.setTimeout(300_000);
    const shoot = async (name: string) => {
      const path = testInfo.outputPath(`${name}.png`);
      await page.screenshot({ path });
      await testInfo.attach(name, { path, contentType: 'image/png' });
    };
    // A desktop of its own: the dock outlives a test, and its columns are the desktop's.
    await addDesktop(page);
    const here = (await tabs(page).count()) - 1;
    for (let i = 0; i < 4; i++) await addProcess(page);
    const a = await dockOne(page);
    const b = await dockOne(page);
    await expect(cards(page)).toHaveCount(2, { timeout: 5_000 });
    // b goes to an icon column.
    await cards(page).and(page.locator(`[data-process-id="${b}"]`)).getByTestId('dock-tile-menu').click();
    await page.getByTestId('dock-move-to-new-compact').click();
    await expect(columns(page)).toHaveCount(2);
    expect(await idsIn(page, mini(page))).toEqual([a]);
    expect(await idsIn(page, icon(page))).toEqual([b]);
    await clearBackgroundWork(page);

    try {
      // ---- content + minis + icons --------------------------------------------------------------
      const all = { dock: await dockWidth(page), content: await contentWidth(page) };
      const miniW = await mini(page).evaluate((el) => Math.round(el.getBoundingClientRect().width));
      // Nothing runs in the background: the dock is its two columns and its own edge.
      expect(all.dock - miniW - await icon(page).evaluate((el) => Math.round(el.getBoundingClientRect().width))).toBeLessThanOrEqual(1);
      const iconW = await icon(page).evaluate((el) => Math.round(el.getBoundingClientRect().width));
      await expect(chip(page)).toHaveCount(0);
      await shoot('both');

      // ---- content + icons: closing the minis leaves the icons ------------------------------------
      await mini(page).getByTestId('dock-column-hide').click();
      await expect(mini(page)).toHaveCount(0);
      await expect(icon(page)).toBeVisible();
      expect(await idsIn(page, icon(page))).toEqual([b]);
      await expect.poll(() => dockWidth(page)).toBe(all.dock - miniW);
      await expect.poll(() => contentWidth(page), { message: 'the content did not get the room' }).toBe(all.content + miniW);
      await expect(chip(page)).toHaveText('1 hidden in the dock');
      await shoot('content-and-icons');

      // It stays, and a new dock lands where it is seen.
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
      await tabs(page).nth(here).click();
      await expect(icon(page)).toBeVisible({ timeout: 15_000 });
      await expect(mini(page)).toHaveCount(0);
      await expect(chip(page)).toHaveAttribute('data-count', '1');
      const c = await dockOne(page);
      await expect.poll(() => idsIn(page, icon(page))).toEqual([b, c]);

      // ---- content + minis --------------------------------------------------------------------------
      await chip(page).click();
      await expect(columns(page)).toHaveCount(2);
      expect(await idsIn(page, mini(page)), 'what was hidden moved').toEqual([a]);
      await icon(page).getByTestId('dock-column-hide').click();
      await expect(icon(page)).toHaveCount(0);
      await expect(mini(page)).toBeVisible();
      await expect.poll(() => contentWidth(page)).toBe(all.content + iconW);
      await expect(chip(page)).toHaveAttribute('data-count', '2');
      await shoot('content-and-minis');

      // ---- content alone: one column has one bar, whose menu hides it ---------------------------------
      await expect(mini(page).locator('.dock-column-head')).toHaveCount(0);
      await dock(page).getByTestId('dock-view-menu').click();
      await page.getByTestId('dock-column-menu-hide').click();
      await expect(columns(page)).toHaveCount(0);
      await expect(dock(page), 'nothing of the dock may stay').toBeHidden();
      await expect.poll(() => contentWidth(page)).toBe(all.content + all.dock);
      await expect(chip(page)).toHaveAttribute('data-count', '3');
      await shoot('content-only');

      // Another desktop's columns are its own.
      await tabs(page).nth(0).click();
      await expect(chip(page)).toHaveCount(0);
      await tabs(page).nth(here).click();
      await expect(chip(page)).toHaveAttribute('data-count', '3');

      // The keyboard opens the column its card is in, and only that one.
      await page.keyboard.press('Control+Shift+F');
      await expect(dockOpen(cards(page)).and(page.locator(':focus'))).toHaveCount(1, { timeout: 5_000 });
      await expect(columns(page)).toHaveCount(1);
      await chip(page).click();
      await expect(columns(page)).toHaveCount(2);

      // ---- icons only, minis only, and back ------------------------------------------------------------
      await dockView(page, 'icons');
      await expect(columns(page)).toHaveCount(1);
      await expect.poll(async () => (await idsIn(page, icon(page))).sort()).toEqual([a, b, c].sort());
      await expect(chip(page)).toHaveCount(0);
      await shoot('icons-only');
      const d = await dockOne(page);
      await expect.poll(() => idsIn(page, icon(page))).toContain(d);

      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
      await tabs(page).nth(here).click();
      await expect.poll(async () => (await idsIn(page, icon(page))).length, { timeout: 15_000 }).toBe(4);

      await page.getByTestId('status-more').click();
      await page.getByTestId('status-menu-dock-view-minis').click();
      await expect.poll(async () => (await idsIn(page, mini(page))).length).toBe(4);
      await expect(icon(page)).toHaveCount(0);
      await shoot('minis-only');

      await dockView(page, 'both');
      await expect(columns(page)).toHaveCount(2);
      expect(await idsIn(page, mini(page))).toEqual(expect.arrayContaining([a, d]));
      expect((await idsIn(page, icon(page))).sort(), 'a view changed whose column a terminal is in').toEqual([b, c].sort());

      // ---- the whole dock, from its own bar --------------------------------------------------------------
      await dock(page).getByTestId('dock-hide').click();
      await expect(dock(page)).toBeHidden();
      await statusMenu(page, 'dock');
      await expect(columns(page)).toHaveCount(2);
    } finally {
      // The view is the window's: leave it as every other spec expects it.
      if (await dock(page).getByTestId('dock-view-menu').isVisible().catch(() => false)) await dockView(page, 'both').catch(() => {});
    }
  });
});
