// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import type { Locator } from '@playwright/test';
import { leaveOneShell, textarea, runCommand, closeDockedProcesses } from '../fixtures/index';
import { dockCards } from '../fixtures/dock';

/**
 * Docking a terminal takes its block out of the transcript. The blocks around it — a `git --version`
 * run earlier, itself an inline terminal that has since exited — must keep their output through the
 * dock, through scrolling away and back, and through the tab being switched away from and back to.
 *
 * Two defects made the git block come back empty. The dock painted the new tile in front for one
 * flush, which remounted every block of the tab; and a COMPLETED inline terminal that remounts had
 * nothing to draw (its process is gone, so there is nothing to attach to), so it rendered as an
 * empty box. The second is reached by any foreground switch, which is why the spec switches too.
 */
/** What a block shows, but for the folder in its header: that is shortened to fit, and docking makes the pane narrower. */
const shownIn = async (block: Locator) => (await block.innerText()).trim().replace(/^last in .*$/m, 'last in …');

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  // The worker page is shared: a terminal another spec left docked would be a second card here.
  await closeDockedProcesses(localPage);
  await leaveOneShell(localPage);
});

// The terminal ends this test off the dock, as a tile: the next spec would dock it for one of its own.
test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
  await leaveOneShell(localPage);
});

test('a block run before a dock still shows its output after docking, scrolling and switching tabs', async ({
  localPage: page
}) => {
  test.setTimeout(120_000);

  await runCommand(page, 'git --version');
  // The transcript's blocks: a docked terminal's block stays mounted (parked, display:none) so its
  // screen survives, and is not part of the transcript the user sees.
  const blocks = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
  const gitBlock = blocks.first();
  // Done, as the user's was: on Windows the daemon reports a ConPTY child's exit after a drain of
  // up to ~2s, and until then the block is (correctly) still a live terminal.
  await expect(gitBlock.locator('.badge.success')).toBeVisible({ timeout: 30_000 });
  await expect(gitBlock.locator('[data-testid="execution-stop"]')).toHaveCount(0);
  await expect(gitBlock.locator('.inline-pty.exited')).toHaveCount(1);
  // The exit shrinks the terminal to its content on a short timer; read it once that has run.
  await page.waitForTimeout(500);
  const before = await shownIn(gitBlock);
  expect(before).toContain('git version');

  await textarea(page).fill('/x pwsh -NoProfile');
  await textarea(page).press('Enter');
  const terminals = page.locator('.desktop-content:not(.hidden) .inline-pty .xterm');
  await expect(terminals).toHaveCount(2, { timeout: 20_000 });

  const ptyBlock = blocks.last();
  await expect(ptyBlock.locator('[data-testid="pane-dock"]')).toBeVisible({ timeout: 20_000 });
  await ptyBlock.locator('[data-testid="pane-dock"]').click();
  await expect(dockCards(page)).toHaveCount(1, { timeout: 10_000 });
  await expect(blocks).toHaveCount(1);

  // Scroll the transcript away and back, as the user did.
  const output = page.locator('.desktop-content:not(.hidden) .output-container');
  await output.evaluate((el) => { el.scrollTop = 0; });
  await page.waitForTimeout(300);
  await output.evaluate((el) => { el.scrollTop = el.scrollHeight; });
  await page.waitForTimeout(300);

  await expect(gitBlock).not.toContainText('Could not attach');
  // A failed attach is an interruption marker now (inline-attach-failure.ts), not a text line.
  await expect(gitBlock.locator('[data-testid="pane-interruption"]')).toHaveCount(0);
  expect(await shownIn(gitBlock)).toBe(before);

  // Away to the docked tile and back: the tab's blocks unmount and remount. The completed git
  // block has no process to attach to, so what it shows now is the screen it kept.
  // By type, not by text: a terminal running pwsh is named after it too ("PowerShell", on Windows).
  const row = (type: 'pty' | 'powershell') =>
    page.locator(`.children[data-active] [data-testid="process-row"][data-process-type="${type}"]`);
  await row('pty').click();
  await expect(row('pty')).toHaveClass(/foreground/);
  await row('powershell').click();
  await expect(row('powershell')).toHaveClass(/foreground/);

  const gitAgain = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').filter({ hasText: 'git --version' });
  await expect(gitAgain).toHaveCount(1);
  await expect(gitAgain).toContainText('git version', { timeout: 10_000 });
  await expect(gitAgain).not.toContainText('Could not attach');
  await expect(gitAgain.locator('[data-testid="pane-interruption"]')).toHaveCount(0);
  await expect(gitAgain.locator('[data-testid="execution-stop"]')).toHaveCount(0);
});
