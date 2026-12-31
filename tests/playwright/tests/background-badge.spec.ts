// e2e: linux
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { resetAppState, textarea, addDesktop, tabs } from '../fixtures';

/**
 * A backgrounded command keeps running, and its block says how it ended when it does (SPEC 2.5,
 * phase 1c-i). Backgrounding sets the block's `endTime` — the spinner stops — while the command
 * still runs and still holds the shell, which the command bar says; its later `sm:complete` used to be dropped on the floor
 * by "already ended", so the block read "(backgrounded)" for ever.
 */

test.describe.configure({ mode: 'serial' });

const activeBlocks = (page: Page) =>
  page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** Submits `command`, backgrounds it while it runs, and returns its block. */
async function runInBackground(page: Page, command: string) {
  const index = await activeBlocks(page).count();
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  const block = activeBlocks(page).nth(index);
  const background = page.locator('.desktop-content:not(.hidden) .background-btn');
  await expect(background).toBeVisible({ timeout: 15_000 });
  await background.click();
  await expect(block.locator('.badge.backgrounded')).toBeVisible({ timeout: 5_000 });
  // The command still holds the shell, so the bar names it: a line typed now waits.
  await expect(textarea(page)).toHaveAttribute('placeholder', `Still running ${command}... (type to queue)`, { timeout: 5_000 });
  return block;
}

test('a backgrounded command that succeeds shows a tick when it ends', async ({ localPage: page }) => {
  const block = await runInBackground(page, 'Start-Sleep -Seconds 4');

  await expect(block.locator('.badge.success')).toHaveText('✓', { timeout: 20_000 });
  await expect(block.locator('.badge.backgrounded')).toHaveCount(0);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 5_000 });
  // Not asserted: the output it wrote after backgrounding. Backgrounding drops the block's route
  // (as it always has), so later output is not shown; only the ending reaches the block, through
  // its turn. Showing that output is a later phase's.
});

test('a backgrounded command that fails shows its exit code as a finding, on a desktop the user left and came back to', async ({ localPage: page }) => {
  const block = await runInBackground(page, "Start-Sleep -Seconds 5; Write-Error 'bg-boom'");

  // Away on another desktop while it ends: the ending is the store's, not the mounted block's.
  await addDesktop(page, undefined, 30_000);
  await page.waitForTimeout(6_000);
  await tabs(page).nth(0).click();

  // The command ran and gave its result: the daemon calls that a verdict (failed-verdict), a finding shown
  // plainly with its code, never the red ✗ reserved for the machinery's own faults.
  const failed = block.locator('.badge.exit-finding');
  await expect(failed).toBeVisible({ timeout: 20_000 });
  await expect(failed).toHaveText(/^exit [1-9]\d*$/);
  await expect(failed).toHaveAttribute('data-tone', 'finding');
  await expect(block.locator('.badge.exit-code')).toHaveCount(0);
  await expect(block.locator('.badge.backgrounded')).toHaveCount(0);
  await expect(block.locator('.badge.success')).toHaveCount(0);
});
