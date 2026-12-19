/**
 * In bash mode a command's ✓/✗ is bash's status, not PowerShell's `$?`.
 *
 * ps-bash keeps bash's status in `$LASTEXITCODE` only, so `false`, a `grep` that matched nothing and a failed `cd`
 * all showed ✓ while the next `echo $?` printed 1 (BashExitStatus in the daemon). The failed `cd` also ran as
 * ps-bash's module-mode alias, which printed PowerShell's "Cannot find path" and reported 0. With the status right,
 * the command bar's failed state (CommandFailureVerdict) fires for the case it was built for: `cd ../no/such/story`
 * from a folder shows ✗ and "cd failed: still in <folder>", `false` shows ✗ and "false failed (exit 1)", and a good
 * command clears it.
 *
 * Local session, bash mode (the default on every platform).
 */

import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, PS_TEMP_DIR } from '../fixtures';
import type { Page } from '@playwright/test';

const active = '.desktop-content:not(.hidden) ';
const bar = (page: Page) => page.locator(`${active}.command-input`);
const failedLine = (page: Page) => bar(page).getByTestId('command-failed');
const modeToggle = (page: Page) => bar(page).locator('.mode-toggle');
const lastBlock = (page: Page) => page.locator(`${active}.execution-block`).last();

async function expectFailed(page: Page, code: number) {
  await expect(lastBlock(page).getByTestId('execution-exit')).toContainText(String(code), { timeout: 15_000 });
  await expect(lastBlock(page).locator('.badge.success')).toHaveCount(0);
}

async function expectSucceeded(page: Page) {
  await expect(lastBlock(page).locator('.badge.success')).toBeVisible({ timeout: 15_000 });
}

test.describe.configure({ mode: 'serial' });

test.describe('bash mode reports bash\'s status', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
    // The default; a toggle left in PowerShell mode by another spec is put back.
    if ((await modeToggle(localPage).count()) > 0 && !(await modeToggle(localPage).evaluate((el) => el.classList.contains('bash-active')))) {
      await modeToggle(localPage).click();
    }
  });

  test('false, a grep with no match and a nested exit 3 are failures, and echo $? agrees', async ({ localPage: page }) => {
    await runCommand(page, 'false');
    await expectFailed(page, 1);
    await expect(failedLine(page)).toContainText('false failed (exit 1)', { timeout: 10_000 });

    await runCommand(page, 'echo "status=$?"');
    await expectSucceeded(page);
    await expect(lastBlock(page)).toContainText('status=1');
    await expect(failedLine(page)).toHaveCount(0, { timeout: 10_000 });

    await runCommand(page, 'echo alpha | grep zzz');
    await expectFailed(page, 1);

    await runCommand(page, "bash -c 'exit 3'");
    await expectFailed(page, 3);
    await runCommand(page, 'echo "status=$?"');
    await expect(lastBlock(page)).toContainText('status=3');
  });

  test('a failed cd shows ✗ and "cd failed: still in <folder>"; a good command clears it', async ({ localPage: page }) => {
    const stamp = Date.now().toString(36);
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await runCommand(page, `mkdir -p bt-bash-status-${stamp}/agnt && cd bt-bash-status-${stamp}/agnt`);
    await expectSucceeded(page);

    await runCommand(page, 'cd ../no/such/story');
    await expectFailed(page, 1);
    // bash's words, from the transpiled cd — not PowerShell's "Cannot find path".
    await expect(lastBlock(page)).toContainText('No such file or directory');
    await expect(failedLine(page)).toContainText('cd failed: still in', { timeout: 10_000 });
    await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'folder-change');
    await expect(failedLine(page)).toHaveAttribute('title', /agnt$/);

    await runCommand(page, 'pwd');
    await expectSucceeded(page);
    await expect(lastBlock(page)).toContainText('agnt');
    await expect(failedLine(page)).toHaveCount(0, { timeout: 10_000 });

    await runCommand(page, `cd ../.. && rm -rf bt-bash-status-${stamp}`);
    await expectSucceeded(page);
  });

  test('a cmdlet error is not reported with a code an earlier program left behind', async ({ localPage: page }) => {
    await runCommand(page, "bash -c 'exit 4'");
    await expectFailed(page, 4);

    await runCommand(page, `Get-Item /bt-no-such-item-${Date.now().toString(36)}`);
    await expectFailed(page, 1);
  });
});
