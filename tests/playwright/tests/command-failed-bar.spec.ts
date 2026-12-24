// e2e: windows: drives WSL
/**
 * A failed command — most of all a failed `cd` — is impossible to miss on the command bar.
 *
 * The daemon decides whether the command failed, and whether it was a folder change that left the shell where it was
 * (CommandFailureVerdict, sent on `sm:complete` as `commandFailure`); the bar draws it — a labelled warning icon, the
 * theme's warning tint, and a line ("cd failed: still in …", or "<command> failed (exit N)") — until the session's
 * next command starts. A cancel is not a failure. A user who typed `cd ../personal/story` from the wrong folder saw
 * only an error block in the transcript, then started `claude` in the wrong project.
 *
 * Local session always; the WSL session (a remote daemon, the sm.* path over the bridge) when its fixture is there,
 * skipped visibly otherwise.
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  runCommand,
  PS_TEMP_DIR,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  addDesktop,
} from '../fixtures';
import type { Page } from '@playwright/test';

const isWindows = process.platform === 'win32';

const bar = (page: Page) => page.locator('.desktop-content:not(.hidden) .command-input');
const failedLine = (page: Page) => bar(page).getByTestId('command-failed');
const promptCwd = (page: Page) => bar(page).locator('.prompt-cwd');

/** A folder that exists nowhere: a fresh name under the filesystem root. */
const missing = () => `/bt-no-such-folder-${Date.now().toString(36)}`;

async function expectFailedState(page: Page, cwdBefore: string) {
  await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });
  await expect(bar(page)).toHaveClass(/command-failed/);
  await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'folder-change');
  // Not colour alone: a labelled icon and words.
  await expect(failedLine(page).getByRole('img', { name: 'Warning' })).toBeVisible();
  await expect(failedLine(page)).toContainText('cd failed: still in');
  // The line's title is the uncollapsed folder the shell is still in — the one it started in.
  await expect(failedLine(page)).toHaveAttribute('title', cwdBefore);
}

async function expectClear(page: Page) {
  await expect(failedLine(page)).toHaveCount(0, { timeout: 10_000 });
  await expect(bar(page)).not.toHaveClass(/command-failed/);
}

test.describe.configure({ mode: 'serial' });

test.describe('failed commands on a local session', () => {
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

  test('any failed command marks the bar with its name; the next command starting clears it', async ({ localPage: page }) => {
    await runCommand(page, `Get-Item ${missing()}`);
    await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });
    await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'failed');
    await expect(failedLine(page)).toContainText(/Get-Item (failed \(exit \d+\)|reported an error)/);
    await expect(failedLine(page).getByRole('img', { name: 'Warning' })).toBeVisible();
    // Still shown while the user types the next command — it does not vanish before it can be seen.
    await textarea(page).fill('Get-Date');
    await expect(failedLine(page)).toBeVisible();

    await runCommand(page, 'Get-Date');
    await expectClear(page);
  });

  test('the X and Escape clear the message only: the command and its output stay, also after a reload', async ({ localPage: page }, info) => {
    const command = `Get-Item ${missing()}`;
    const clear = bar(page).getByTestId('command-failed-clear');
    const block = page.locator('.desktop-content:not(.hidden) .execution-block', { hasText: command });
    await runCommand(page, command);
    await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });
    await page.screenshot({ path: info.outputPath('command-error.png') });

    await clear.click();
    await expectClear(page);
    await expect(textarea(page)).toBeFocused();
    await expect(block).toBeVisible();
    await page.screenshot({ path: info.outputPath('command-error-cleared.png') });
    // The history still has it.
    await textarea(page).press('ArrowUp');
    await expect(textarea(page)).toHaveValue(command);
    await textarea(page).fill('');

    // A new error shows again. Escape first clears what is typed, then the message.
    await runCommand(page, `Get-Item ${missing()}`);
    await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });
    await textarea(page).fill('Get-Da');
    await textarea(page).press('Escape');
    await expect(textarea(page)).toHaveValue('');
    await expect(failedLine(page)).toBeVisible();
    await textarea(page).press('Escape');
    await expectClear(page);

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await expect(block).toBeVisible({ timeout: 15_000 });
    await expect(failedLine(page)).toHaveCount(0);
  });

  test('a command the user cancels is not a failure', async ({ localPage: page }) => {
    await runCommand(page, `cd ${missing()}`);
    await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });

    const ta = textarea(page);
    await ta.fill('Start-Sleep -Seconds 60');
    await ta.press('Enter');
    await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 15_000 });
    // The previous command's failure went when this one started.
    await expectClear(page);
    await ta.press('Control+c');
    await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await expect(failedLine(page)).toHaveCount(0);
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
    await addDesktop(page, `wsl://${distro}`, 150_000);

    await runCommand(page, 'cd /tmp');
    await expect(promptCwd(page)).toHaveAttribute('title', '/tmp', { timeout: 10_000 });

    await runCommand(page, `cd ${missing()}`);
    await expectFailedState(page, '/tmp');

    await runCommand(page, 'cd /');
    await expectClear(page);
  });
});
