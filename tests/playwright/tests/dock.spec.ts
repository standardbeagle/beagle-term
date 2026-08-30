import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { resetAppState, textarea, runCommand } from '../fixtures/index';

/**
 * Docking a started process to the right rail.
 *
 * Docking is a DISPLAY decision, never a lifetime one — the same split the app draws for
 * closing a desktop, disconnecting a widget panel, and detaching an agent session. So the
 * load-bearing assertions here are that a docked process keeps running and comes back whole,
 * not merely that a card appears.
 */

const dockSidebar = (page: Page) => page.locator('aside.dock-sidebar');
const dockCards = (page: Page) => page.locator('aside.dock-sidebar .dock-card');

/**
 * Add a second process to the ACTIVE desktop (not a second desktop). The process taskbar only
 * renders once a desktop has more than one process, and the taskbar is where docking is
 * reached — so every test here needs two.
 */
async function addSecondProcess(page: Page): Promise<number> {
  // Count first and assert a RELATIVE increase. resetAppState prunes extra desktops but not
  // extra processes within one, so a desktop carries processes over from earlier tests —
  // asserting an absolute count of 2 passes only for whichever test happens to run first.
  const before = await page.locator('.process-taskbar .process-tab').count();

  await page.locator('.status-bar .new-session-btn').click();

  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill('local');

  // Click the matching entry rather than pressing Enter. Enter picks
  // `filteredItems[selectedIndex]` ONLY while something matches the filter; with an empty
  // list it falls through to onRunCommand, which would silently execute "local" as a shell
  // command and add no process at all.
  const localItem = page.locator('.autocomplete-item').first();
  await expect(localItem).toBeVisible({ timeout: 5_000 });
  await localItem.click();

  // `before` is 0 when the taskbar was hidden (it only renders past one process), so the
  // first added process takes the desktop to two.
  const expected = Math.max(before + 1, 2);
  await expect(page.locator('.process-taskbar .process-tab')).toHaveCount(expected, {
    timeout: 30_000
  });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000
  });
  return expected;
}

/** Dock (or restore) the Nth taskbar process through its context menu. */
async function contextMenuAction(page: Page, nth: number, label: RegExp): Promise<void> {
  await page.locator('.process-taskbar .process-tab').nth(nth).click({ button: 'right' });
  const menu = page.locator('.context-menu');
  await expect(menu).toBeVisible({ timeout: 3_000 });
  await menu.locator('.context-menu-item', { hasText: label }).click();
}

test.describe('Process docking', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);

    // The rail is persisted through ui:pref, so it survives resetAppState and carries over
    // from the previous test — which would leave a process already docked and make the
    // context menu offer "Restore from dock" instead. Empty it through the UI.
    for (let i = 0; i < 10; i++) {
      const card = dockCards(localPage).first();
      if (!(await card.isVisible({ timeout: 1_000 }).catch(() => false))) break;
      await card.locator('.dock-restore').click();
    }
    await expect(dockSidebar(localPage)).toHaveCount(0, { timeout: 5_000 });
  });

  test('dock reduces a process to a right-rail card and restore brings it back', async ({
    localPage: page
  }) => {
    test.setTimeout(90_000);

    // The rail does not exist at all until something is docked — an empty chrome column
    // would just be taking space from the terminal.
    await expect(dockSidebar(page)).toHaveCount(0);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);

    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });
    await expect(dockCards(page)).toHaveCount(1);

    // Same indicator vocabulary as the desktop cards on the left.
    await expect(dockCards(page).first().locator('.state-ring')).toHaveCount(1);

    // Restore removes the card, and with nothing left docked the rail goes away again.
    await dockCards(page).first().locator('.dock-restore').click();
    await expect(dockSidebar(page)).toHaveCount(0, { timeout: 5_000 });
  });

  test('a docked process keeps running and its output survives restore', async ({
    localPage: page
  }) => {
    test.setTimeout(120_000);

    const processCount = await addSecondProcess(page);

    // Produce output on the process we are about to dock, so we can prove the dock did not
    // discard it. Docking must never behave like closing.
    await runCommand(page, 'Write-Output "dock-survives-marker"');
    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(
      'dock-survives-marker',
      { timeout: 15_000 }
    );

    const active = await page
      .locator('.process-taskbar .process-tab')
      .evaluateAll((els) => els.findIndex((e) => e.className.includes('active')));
    await contextMenuAction(page, Math.max(active, 0), /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });

    // Still in the taskbar: docking hides it from the desktop, it does not end it.
    await expect(page.locator('.process-taskbar .process-tab')).toHaveCount(processCount);

    await dockCards(page).first().locator('.dock-restore').click();
    await expect(dockSidebar(page)).toHaveCount(0, { timeout: 5_000 });

    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(
      'dock-survives-marker',
      { timeout: 15_000 }
    );
  });

  test('the rail survives a reload', async ({ localPage: page }) => {
    test.setTimeout(120_000);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 45_000
    });

    // Persisted through ui:pref, so the rail comes back the way it was left.
    await expect(dockSidebar(page)).toBeVisible({ timeout: 15_000 });
    await expect(dockCards(page)).toHaveCount(1);
  });

  test('the rail collapses and expands', async ({ localPage: page }) => {
    test.setTimeout(90_000);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });

    const expanded = await dockSidebar(page).evaluate((el) => el.getBoundingClientRect().width);

    await dockSidebar(page).locator('.dock-collapse').click();
    await expect(dockSidebar(page)).toHaveClass(/collapsed/, { timeout: 3_000 });

    // Poll: the rail carries `transition: width 0.15s`, so a synchronous read here samples
    // the pre-click width and reads as "nothing happened".
    await expect
      .poll(async () => dockSidebar(page).evaluate((el) => el.getBoundingClientRect().width), {
        timeout: 5_000
      })
      .toBeLessThan(expanded);

    await dockSidebar(page).locator('.dock-collapse').click();
    await expect(dockSidebar(page)).not.toHaveClass(/collapsed/, { timeout: 3_000 });
  });
});
