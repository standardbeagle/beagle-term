// e2e: linux
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, closeDockedProcesses } from '../fixtures/index';
import { dockOpen } from '../fixtures/dock';

/**
 * The sidebar's line of a desktop counts its running terminals. A terminal that goes to the dock and comes back into the
 * console is one terminal all the time: for a moment the store has it twice, and the line stayed at that "2 running".
 * Only a browser shows it: the store was right, and so was every mounted test of the tree.
 */
const ACTIVE = '.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block';
const line = (page: Page) => page.locator('.tab-bar .card.tab.active .sgw');

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
});

test('a terminal that comes back from the dock is counted once', async ({ localPage: page }) => {
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await runCommand(page, '/x sleep 600');
  const block = page.locator(ACTIVE).filter({ has: page.getByTestId('pane-dock') }).last();
  await expect(block.getByTestId('pane-dock')).toBeVisible({ timeout: 30_000 });
  await expect(line(page)).toContainText('1 running', { timeout: 15_000 });

  await block.getByTestId('pane-dock').click();
  const card = page.locator('aside.dock-sidebar').getByTestId('dock-card');
  await expect(card).toHaveCount(1, { timeout: 15_000 });
  await expect(line(page)).toContainText('1 running');

  await dockOpen(card).click();
  await expect(card).toHaveCount(0, { timeout: 15_000 });
  await expect(block.getByTestId('pane-dock')).toBeVisible({ timeout: 15_000 });
  // What the page draws for the move is drawn: a count that is wrong now stays wrong.
  await page.evaluate(() => new Promise<void>((done) => requestAnimationFrame(() => requestAnimationFrame(() => done()))));
  await expect(line(page)).toContainText('1 running');
  expect(errors).toEqual([]);
});
