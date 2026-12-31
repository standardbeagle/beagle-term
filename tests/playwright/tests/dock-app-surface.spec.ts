// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, closeDockedProcesses } from '../fixtures/index';
import { dockCards } from '../fixtures/dock';

/**
 * A docked terminal is hidden, so its card is all you see. A program can say what it is doing in-band
 * (OSC 1337 BeagleStatus / OSC 9;4 progress) and the card shows that, plus the last screen lines.
 *
 * The program here is a real pwsh child that writes the sequences to its own terminal, so the whole
 * chain runs: PTY -> daemon emulator -> ManagedProcess -> process.activity / process.preview -> card.
 * (That a notification raises the tab is pinned in DockCard.mounted.test.ts: an E2E page is the open,
 * focused tab, and nothing is raised for what the user is watching, by design.)
 */
test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

// The program sleeps for five minutes on the dock; the next spec on this worker page must not inherit it.
test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
});

function encodedPwsh(script: string): string {
  return Buffer.from(script, 'utf16le').toString('base64');
}

test('a docked program\'s status, progress and last lines show on its card', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  const script =
    "$e=[char]27;$b=[char]7;" +
    "[Console]::Out.Write(\"$e]1337;BeagleStatus=e2e-status-line$b\");" +
    "[Console]::Out.Write(\"$e]9;4;1;40$b\");" +
    "Write-Output 'e2e-preview-marker';" +
    'Start-Sleep -Seconds 300';
  await runCommand(page, 'git --version'); // something in the transcript beside the terminal
  const blocks = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
  // Typed while its terminal still starts or runs, the next line would be git's to read.
  await expect(blocks.locator('.inline-pty.exited')).toHaveCount(1, { timeout: 30_000 });
  await textarea(page).fill(`/x pwsh -NoProfile -NoLogo -EncodedCommand ${encodedPwsh(script)}`);
  await textarea(page).press('Enter');

  // By name, never `.last()`: until the /x block renders, the last block is `git --version`, itself
  // an inline terminal that stays live (and dockable) for the ~2s ConPTY drain after it exits —
  // and the git block was what got docked.
  // Its header says the command line only until the daemon names the program ("PowerShell").
  const ptyBlock = blocks.and(page.locator('[data-command^="/x pwsh"]'));
  await expect(ptyBlock.locator('[data-testid="pane-dock"]')).toBeVisible({ timeout: 30_000 });
  await ptyBlock.locator('[data-testid="pane-dock"]').click();

  const card = dockCards(page);
  await expect(card).toHaveCount(1, { timeout: 10_000 });

  // The daemon publishes at a 1s tick; the preview is pulled every 2s.
  await expect(card.locator('.dock-detail.status')).toHaveText('e2e-status-line', { timeout: 20_000 });
  await expect(card.locator('[role="progressbar"]')).toHaveAttribute('aria-valuenow', '40', { timeout: 20_000 });
  await expect(card.locator('[data-testid="dock-preview"]')).toContainText('e2e-preview-marker', {
    timeout: 20_000
  });
});
