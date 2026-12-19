/**
 * A failed `cd` is impossible to miss on the command bar.
 *
 * The daemon decides "this command was a folder change and it failed" (FolderChangeVerdict, sent on `sm:complete` as
 * `folderChange`); the bar draws it — a labelled warning icon, the theme's warning tint, and a line saying where the
 * shell still is — until the session's next command completes. A user who typed `cd ../personal/story` from the wrong
 * folder saw only an error block in the transcript, then started `claude` in the wrong project.
 *
 * Local session always; the WSL session (a remote daemon, the sm.* path over the bridge) when its fixture is there,
 * skipped visibly otherwise.
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  tabs,
  runCommand,
  PS_TEMP_DIR,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  clickNewDesktop,
} from '../fixtures';
import type { Page } from '@playwright/test';

const isWindows = process.platform === 'win32';

const bar = (page: Page) => page.locator('.desktop-content:not(.hidden) .command-input');
const failedLine = (page: Page) => bar(page).getByTestId('folder-change-failed');
const promptCwd = (page: Page) => bar(page).locator('.prompt-cwd');

/** A folder that exists nowhere: a fresh name under the filesystem root. */
const missing = () => `/bt-no-such-folder-${Date.now().toString(36)}`;

async function expectFailedState(page: Page, cwdBefore: string) {
  await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });
  await expect(bar(page)).toHaveClass(/folder-failed/);
  // Not colour alone: a labelled icon and words.
  await expect(failedLine(page).getByRole('img', { name: 'Warning' })).toBeVisible();
  await expect(failedLine(page)).toContainText('cd failed: still in');
  // The line's title is the uncollapsed folder the shell is still in — the one it started in.
  await expect(failedLine(page).locator('.folder-failed-text')).toHaveAttribute('title', cwdBefore);
}

async function expectClear(page: Page) {
  await expect(failedLine(page)).toHaveCount(0, { timeout: 10_000 });
  await expect(bar(page)).not.toHaveClass(/folder-failed/);
}

test.describe.configure({ mode: 'serial' });

test.describe('failed cd on a local session', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('the bar turns to the failed state after cd to a missing folder, and back after a good cd', async ({ localPage: page }) => {
    await expect(promptCwd(page)).toBeVisible({ timeout: 10_000 });
    const before = (await promptCwd(page).getAttribute('title'))!;
    expect(before).toBeTruthy();

    await runCommand(page, `cd ${missing()}`);
    await expectFailedState(page, before);

    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expectClear(page);
    await expect(promptCwd(page)).toContainText(/(temp|tmp)/i, { timeout: 10_000 });
  });

  test('any next command that completes clears it, so it never lingers', async ({ localPage: page }) => {
    await expect(promptCwd(page)).toBeVisible({ timeout: 10_000 });
    const before = (await promptCwd(page).getAttribute('title'))!;

    await runCommand(page, `cd ${missing()}`);
    await expectFailedState(page, before);
    // Still shown while the user types the next command — it does not vanish before it can be seen.
    await textarea(page).fill('Get-Date');
    await expect(failedLine(page)).toBeVisible();

    await runCommand(page, 'Get-Date');
    await expectClear(page);
  });
});

test.describe('failed cd on a WSL session', () => {
  let wslAvailable = false;
  let distro: string | null = null;

  test.beforeAll(async () => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    if (!await checkWslSessionServer()) wslAvailable = false;
  });

  test.beforeEach(async ({ localPage }) => {
    test.skip(!isWindows || !wslAvailable || !distro, 'WSL fixture not available');
    await resetAppState(localPage);
  });

  test('the daemon on the WSL host reports the failed cd, and a good cd clears it', async ({ localPage: page }) => {
    test.setTimeout(180_000);
    const tabsBefore = await tabs(page).count();
    await clickNewDesktop(page);
    await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
    await tabs(page).nth(tabsBefore).click();
    const autocomplete = page.locator('.autocomplete-input');
    await expect(autocomplete).toBeVisible({ timeout: 5_000 });
    await autocomplete.fill(`wsl://${distro}`);
    await autocomplete.press('Enter');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 150_000 });

    await runCommand(page, 'cd /tmp');
    await expect(promptCwd(page)).toHaveAttribute('title', '/tmp', { timeout: 10_000 });

    await runCommand(page, `cd ${missing()}`);
    await expectFailedState(page, '/tmp');

    await runCommand(page, 'cd /');
    await expectClear(page);
  });
});
