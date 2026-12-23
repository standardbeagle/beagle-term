// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, addDesktop, tabs } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('Ctrl+C cancels a running command and re-enables the textarea', async ({ localPage: page }) => {
  await textarea(page).fill('Start-Sleep -Seconds 30');
  await textarea(page).press('Enter');

  // Textarea stays enabled during execution (allows command queueing) but
  // the placeholder changes to indicate a running command.
  await expect(textarea(page)).toHaveAttribute('placeholder', /Running/, {
    timeout: 10_000,
  });

  // Send Ctrl+C to cancel the running command
  await textarea(page).press('Control+c');

  // Placeholder should return to idle state after cancellation
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 8_000,
  });
});

test('Ctrl+C when idle does not crash and textarea stays enabled', async ({ localPage: page }) => {
  // Textarea is already enabled from beforeEach
  await expect(textarea(page)).toBeEnabled({ timeout: 5_000 });

  // Press Ctrl+C with nothing running — should be a no-op
  await textarea(page).press('Control+c');

  // Textarea must remain enabled
  await expect(textarea(page)).toBeEnabled({ timeout: 5_000 });
});

// ── Per-block Stop / queue Stop all / Dismiss ─────────────────────────────────
// Nothing may sit at "Running..." for good: every block that has not ended carries a Stop
// control (`execution-stop`) that asks the server, then — when the server does not settle it —
// escalates to Dismiss, which ends the block in the page alone.

const activeBlocks = (page: import('@playwright/test').Page) =>
  page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');

/** Drop the page's outbound `sm:cancel` frames, so the server never hears the stop. */
async function swallowCancels(page: import('@playwright/test').Page, on: boolean): Promise<void> {
  await page.evaluate((enable) => {
    const w = window as unknown as {
      __beagleBackendSocket?: WebSocket;
      __beagleOrigSend?: WebSocket['send'];
    };
    const socket = w.__beagleBackendSocket;
    if (!socket) throw new Error('backend socket seam missing');
    if (enable) {
      w.__beagleOrigSend ??= socket.send.bind(socket);
      const orig = w.__beagleOrigSend;
      socket.send = (data: Parameters<WebSocket['send']>[0]) => {
        if (typeof data === 'string' && data.includes('"type":"sm:cancel"')) return;
        orig(data);
      };
    } else if (w.__beagleOrigSend) {
      socket.send = w.__beagleOrigSend;
      delete w.__beagleOrigSend;
    }
  }, on);
}

test('a running block\'s Stop cancels it and the tab returns to idle', async ({ localPage: page }) => {
  const index = await activeBlocks(page).count();
  await textarea(page).fill('Start-Sleep -Seconds 30');
  await textarea(page).press('Enter');
  const block = activeBlocks(page).nth(index);
  const stop = block.getByTestId('execution-stop');
  await expect(stop).toHaveAttribute('data-state', 'stop', { timeout: 10_000 });

  await stop.click();

  await expect(block.locator('.badge.cancelled')).toBeVisible({ timeout: 10_000 });
  await expect(stop).toHaveCount(0);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 8_000 });
});

test('Stop all ends the running command and everything queued behind it', async ({ localPage: page }) => {
  const before = await activeBlocks(page).count();
  for (const cmd of ['Start-Sleep -Seconds 30', 'Start-Sleep -Seconds 31', 'Start-Sleep -Seconds 32']) {
    await textarea(page).fill(cmd);
    await textarea(page).press('Enter');
  }
  await expect(activeBlocks(page)).toHaveCount(before + 3, { timeout: 15_000 });
  const stopAll = page.locator('.desktop-content:not(.hidden)').getByTestId('queue-stop');
  await expect(stopAll).toHaveAttribute('data-state', 'stop', { timeout: 10_000 });

  await stopAll.click();

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  await expect(page.locator('.desktop-content:not(.hidden) .executing')).toHaveCount(0);
  for (let i = before; i < before + 3; i++) {
    await expect(activeBlocks(page).nth(i).getByTestId('execution-stop')).toHaveCount(0);
  }

  // The session is usable again: nothing is still queued behind the stopped commands.
  await runCommand(page, "Write-Output ('after' + '-stop-all')");
  await expect(activeBlocks(page).last()).toContainText('after-stop-all', { timeout: 15_000 });
});

test('a stop the server never confirms escalates to Dismiss, which ends the block locally', async ({ localPage: page }) => {
  // Pinned by index: `.last()` re-resolves to the newer block once another command runs.
  const index = await activeBlocks(page).count();
  await textarea(page).fill('Start-Sleep -Seconds 9');
  await textarea(page).press('Enter');
  const block = activeBlocks(page).nth(index);
  const stop = block.getByTestId('execution-stop');
  await expect(stop).toHaveAttribute('data-state', 'stop', { timeout: 10_000 });

  await swallowCancels(page, true);
  try {
    await stop.click();
    await expect(stop).toHaveAttribute('data-state', 'stopping', { timeout: 2_000 });
    // No confirmation arrives: after the stop deadline the control offers Dismiss.
    await expect(stop).toHaveAttribute('data-state', 'dismiss', { timeout: 8_000 });
    await stop.click();
  } finally {
    await swallowCancels(page, false);
  }

  const dismissed = block.getByTestId('execution-dismissed');
  await expect(dismissed).toHaveAttribute('data-reason', 'user', { timeout: 5_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 5_000 });

  // The command really ran on: its late completion must not resurrect or re-badge the block,
  // and the session must take commands again once it has finished there.
  await runCommand(page, "Write-Output ('after' + '-dismiss')");
  await expect(activeBlocks(page).last()).toContainText('after-dismiss', { timeout: 20_000 });
  await expect(dismissed).toBeVisible();
  await expect(block.locator('.badge.cancelled, .badge.success')).toHaveCount(0);
});

test('a command that ignores the cancel is reported abandoned and the session recovers', async ({ localPage: page }) => {
  // A blocking .NET call cannot be interrupted by StopPipeline: the daemon gives up waiting
  // after its grace period and completes the block as abandoned.
  const index = await activeBlocks(page).count();
  // The Stop must land INSIDE the blocking call: a command still QUEUED is (correctly) cancelled
  // outright, and one stopped between its two statements stops cleanly — neither is abandoned.
  // The previous test leaves a dismissed `Start-Sleep 9` running on the host by design, so in a
  // full run this command queues behind it. The marker is therefore COMPUTED: the block's header
  // shows the command line, and a literal marker matched it before the command had even started
  // (which is how this failed only as the first batch of a full run). The pause then puts the
  // pipeline well into the Sleep.
  await textarea(page).fill(`Write-Output ('abandon' + '-running'); [System.Threading.Thread]::Sleep(12000)`);
  await textarea(page).press('Enter');
  const block = activeBlocks(page).nth(index);
  const stop = block.getByTestId('execution-stop');
  await expect(block, 'the command never started running').toContainText('abandon-running', { timeout: 30_000 });
  await expect(stop).toHaveAttribute('data-state', 'stop', { timeout: 10_000 });
  await page.waitForTimeout(1_000);
  await stop.click();

  await expect(block.getByTestId('execution-abandoned')).toBeVisible({ timeout: 15_000 });
  await expect(stop).toHaveCount(0);

  // Later commands queue behind it on the host until it ends, then run.
  await textarea(page).fill("Write-Output ('after' + '-abandoned')");
  await textarea(page).press('Enter');
  await expect(activeBlocks(page).last()).toContainText('after-abandoned', { timeout: 30_000 });
});

test('Stop on a running terminal block ends its process and the tab takes commands again', async ({ localPage: page }) => {
  // An inline terminal runs until its program exits — a PTY is "Running..." by nature. Stop on
  // its block is the user's way to end it: the process is killed and the block closes.
  const index = await activeBlocks(page).count();
  await textarea(page).fill('/x pwsh -NoLogo -NoProfile');
  await textarea(page).press('Enter');
  const block = activeBlocks(page).nth(index);
  await expect(block.locator('.xterm'), 'the terminal never started').toBeVisible({ timeout: 30_000 });
  const stop = block.getByTestId('execution-stop');
  await expect(stop).toHaveAttribute('data-state', 'stop', { timeout: 10_000 });

  // Pressed as soon as it shows — possibly before the spawn is answered, which must still end
  // the terminal (it used to offer Dismiss and leave the PTY running once it came up).
  await stop.click();

  await expect(stop, 'the terminal block did not end when stopped').toHaveCount(0, { timeout: 15_000 });
  await runCommand(page, "Write-Output ('after' + '-pty-stop')");
  await expect(activeBlocks(page).last()).toContainText('after-pty-stop', { timeout: 15_000 });
});

test('Stop on one desktop leaves another desktop\'s command running', async ({ localPage: page }) => {
  const index1 = await activeBlocks(page).count();
  await textarea(page).fill("Start-Sleep -Seconds 6; Write-Output ('desk1' + '-survived')");
  await textarea(page).press('Enter');
  await expect(activeBlocks(page).nth(index1).getByTestId('execution-stop')).toBeVisible({ timeout: 10_000 });

  await addDesktop(page, undefined, 30_000);
  await textarea(page).fill('Start-Sleep -Seconds 30');
  await textarea(page).press('Enter');
  const block2 = activeBlocks(page).last();
  await block2.getByTestId('execution-stop').click();
  await expect(block2.locator('.badge.cancelled')).toBeVisible({ timeout: 10_000 });

  await tabs(page).nth(0).click();
  const block1 = activeBlocks(page).nth(index1);
  await expect(block1).toContainText('desk1-survived', { timeout: 15_000 });
  await expect(block1.locator('.badge.cancelled')).toHaveCount(0);
});
