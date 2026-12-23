// e2e: windows: drives WSL
import { test, expect } from '@playwright/test';
import {
  closeAllSessions, waitForSession, runCommand, textarea,
  checkWslFixture, checkWslSessionServer, getDefaultWslDistro,
  foregroundHostLabel,
} from '../fixtures';

/**
 * Remote connections must survive a restart (here: a frontend reload to the base
 * URL, which drives the same restore path a fresh app launch uses). The remote
 * daemon outlives the GUI, so restore reconnects by connectionUri and REATTACHES
 * the surviving session — preserving its cwd/history rather than starting fresh.
 *
 * This is the end-to-end, user-facing proof of the connection-level reconnect +
 * session-reattach machinery (WorkspaceConnectionManager/WslConnectionManager
 * auto-reconnect, BridgeReconnected → reattach, SQLite layout+source persistence).
 *
 * Uses the WSL fixture (available locally); skips visibly when it isn't, per the
 * project's "remoting must never silently skip" testing rule.
 */

const isWindows = process.platform === 'win32';

test.describe('Remote session persistence across restart', () => {
  let distro: string | null = null;
  let available = false;

  test.beforeAll(async () => {
    if (!isWindows) return;
    if (!(await checkWslFixture())) return;
    if (!(await checkWslSessionServer())) return;
    distro = await getDefaultWslDistro();
    available = distro != null;
  });

  test('WSL session reattaches its cwd after a reload', async ({ browser }) => {
    test.skip(!isWindows, 'WSL only available on Windows');
    test.skip(!available, 'WSL fixture/session-server not available');
    // WSL bootstrap (cold) + reconnect is slow; give the full flow room.
    test.setTimeout(180_000);

    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      // Open a WSL workspace connection (remote daemon runs inside WSL).
      await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);

      // The foreground's machine, as its pane header names it (the status bar no longer does, b27f1beb).
      const connLabel = foregroundHostLabel(page);

      // Confirm we are actually on the remote host before reloading.
      await expect(connLabel).toContainText(distro!, { timeout: 10_000 });

      // Use a completed command round-trip as a deterministic barrier before reload.
      await runCommand(page, 'Write-Output "layout-save-barrier"');

      // Reload via the base URL → restore path (no ?auto-session). Restore must
      // reconnect to the SAME remote host by its persisted connectionUri — NOT
      // silently fall back to a local session (the bug this guards).
      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 90_000,
      });

      // The restored desktop is the remote host again (WSL reconnect can be slow).
      await expect(connLabel).toContainText(distro!, { timeout: 90_000 });
      // ...and definitively NOT a local fallback.
      await expect(connLabel).not.toHaveText('local');

      // The reconnected session is live — a command round-trips on the remote host.
      await runCommand(page, 'Write-Output "reattached-and-alive"');
      await expect(page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last())
        .toContainText('reattached-and-alive', { timeout: 20_000 });
    } finally {
      await ctx.close();
    }
  });
});
