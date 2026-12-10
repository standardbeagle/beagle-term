import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { resetAppState, textarea } from '../fixtures/index';

/**
 * The dock's columns: a desktop's dock is a row of columns beside its tiles, each a preview
 * (the terminal's screen, scaled) or a compact (an icon with badges) column. The columns and which
 * terminal is in which are the desktop's, kept by its daemon — so both survive a reload.
 *
 * Moves are made both ways a user has: the card's ⋯ menu (keyboard and touch) and a drag.
 */

const dock = (page: Page) => page.locator('aside.dock-sidebar');
const columns = (page: Page) => dock(page).getByTestId('dock-column');
const column = (page: Page, n: number) => columns(page).nth(n);
const cardsIn = (page: Page, n: number) => column(page, n).getByTestId('dock-card');

/** Two processes on the active desktop, so the taskbar (where docking is reached) shows. */
async function addProcess(page: Page): Promise<void> {
  const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]');
  if (await folded.count()) {
    await folded.first().focus();
    await page.keyboard.press('ArrowRight');
  }
  const rows = page.locator('.children[data-active] [data-testid="process-row"]');
  const before = await rows.count();
  await page.locator('.status-bar .new-session-btn').click();
  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill('local');
  await page.locator('.autocomplete-item').first().click();
  await expect(rows).toHaveCount(Math.max(before + 1, 2), { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

/** Docks the first process of the active desktop that is not docked yet; returns its id. */
async function dockOne(page: Page): Promise<string> {
  const before = new Set(await dock(page).getByTestId('dock-card')
    .evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id'))).catch(() => [] as (string | null)[]));
  const rows = page.locator('.children[data-active] [data-testid="process-row"]');
  const menu = page.locator('.context-menu');
  for (let i = 0; i < await rows.count(); i++) {
    await rows.nth(i).click({ button: 'right' });
    await expect(menu).toBeVisible({ timeout: 3_000 });
    const item = menu.locator('.context-menu-item', { hasText: /Dock to/ });
    if (await item.count()) {
      await item.click();
      await expect(dock(page)).toBeVisible({ timeout: 5_000 });
      await expect.poll(async () => dock(page).getByTestId('dock-card').count()).toBe(before.size + 1);
      const now = await dock(page).getByTestId('dock-card').evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
      return now.find((id) => id && !before.has(id))!;
    }
    await page.keyboard.press('Escape');
    await expect(menu).toBeHidden({ timeout: 3_000 });
  }
  throw new Error('no undocked process on the active desktop');
}

/** Back to one preview column with nothing docked: the desktop's dock outlives a test. */
async function resetDock(page: Page): Promise<void> {
  if (!(await dock(page).isVisible().catch(() => false))) {
    if ((await dock(page).getByTestId('dock-card').count()) === 0 && (await columns(page).count()) <= 1) return;
    await page.locator('.status-btn.dock-toggle').click();
  }
  for (let i = 0; i < 10 && (await dock(page).getByTestId('dock-card').count()) > 0; i++) {
    // A card's click undocks it, a preview's and an icon's alike.
    await dock(page).getByTestId('dock-card').first().click({ timeout: 5_000 });
  }
  await expect(dock(page).getByTestId('dock-card')).toHaveCount(0, { timeout: 5_000 });
  for (let i = 0; i < 6 && (await columns(page).count()) > 1; i++) {
    await column(page, 1).getByTestId('dock-column-menu').click({ timeout: 5_000 });
    await page.getByTestId('dock-column-remove').click({ timeout: 5_000 });
  }
}

test.describe('Dock columns', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
    await resetDock(localPage);
  });

  // Bounded on its own: a cleanup that waits on a gone element must not fail the test it follows.
  test.afterEach(async ({ localPage }) => {
    await Promise.race([resetDock(localPage), new Promise((r) => setTimeout(r, 30_000))]).catch(() => {});
  });

  test('a card moves to a compact column by its menu and by a drag, and both stay across a reload', async ({ localPage: page }) => {
    test.setTimeout(210_000);

    await addProcess(page);
    await addProcess(page);
    await addProcess(page);
    const first = await dockOne(page);
    // One preview column to start: the default for every desktop.
    await expect(columns(page)).toHaveCount(1);
    await expect(column(page, 0)).toHaveAttribute('data-column-type', 'preview');
    await expect(cardsIn(page, 0)).toHaveCount(1);
    await expect(cardsIn(page, 0).first()).toHaveAttribute('data-view', 'preview');

    // The card's ⋯ menu: into a new compact column (the keyboard and touch way).
    await cardsIn(page, 0).first().getByTestId('dock-tile-menu').click();
    await page.getByTestId('dock-move-to-new-compact').click();
    await expect(columns(page)).toHaveCount(2);
    await expect(column(page, 1)).toHaveAttribute('data-column-type', 'compact');
    await expect(cardsIn(page, 1)).toHaveCount(1);
    await expect(cardsIn(page, 1).first()).toHaveAttribute('data-process-id', first);
    await expect(cardsIn(page, 1).first()).toHaveAttribute('data-view', 'compact');
    await expect(cardsIn(page, 0)).toHaveCount(0);

    // A second card, docked into the first column, dragged across to the compact one.
    const second = await dockOne(page);
    await expect(cardsIn(page, 0)).toHaveCount(1);
    const from = (await cardsIn(page, 0).first().boundingBox())!;
    const to = (await column(page, 1).boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + 20);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y + to.height - 20, { steps: 12 });
    await page.mouse.up();
    await expect(cardsIn(page, 1)).toHaveCount(2, { timeout: 5_000 });
    await expect(cardsIn(page, 0)).toHaveCount(0);

    // Kept by the daemon: the columns, their types and who is where come back on a reload.
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(columns(page)).toHaveCount(2, { timeout: 15_000 });
    await expect(column(page, 1)).toHaveAttribute('data-column-type', 'compact');
    await expect(cardsIn(page, 1)).toHaveCount(2, { timeout: 15_000 });
    const ids = await cardsIn(page, 1).evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
    expect(ids.sort()).toEqual([first, second].sort());
    // For review: the window with a preview column and a compact one.
    await page.screenshot({ path: test.info().outputPath('dock-columns-window.png') });

    // A column's type changes in place: its cards become previews.
    await column(page, 1).getByTestId('dock-column-menu').click();
    await page.getByTestId('dock-column-type-preview').click();
    await expect(column(page, 1)).toHaveAttribute('data-column-type', 'preview');
    await expect(cardsIn(page, 1).first()).toHaveAttribute('data-view', 'preview');
    await page.screenshot({ path: test.info().outputPath('dock-columns-two-previews.png') });
  });
});
