// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { execFileSync } from 'child_process';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  closeAllSessions,
  runCommand,
  assertTextOutput,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  destructiveWslAllowed,
  DESTRUCTIVE_WSL_SKIP_REASON,
  isWindows,
} from '../fixtures';
import { REMOTE_SERVER_DIR } from '../fixtures/remote-layout';

// A reconnect that cannot succeed must be stoppable by the user, stay stopped, and leave the tab
// recoverable — never "Reconnecting..." for good. The banner's Cancel sends sm:cancel-reconnect,
// which cancels both the in-flight attempt (CancelConnect) and the loop (CancelReconnect).
//
// The host is made unreachable in a way the loop cannot repair: the daemon is killed and its
// directory made unreadable, so every attempt fails (start and redeploy alike) until the test
// gives it back. @destructive — it kills the distro's session daemon — so it runs only against
// the dedicated E2E distro.
test.describe('WSL reconnect cancel', { tag: '@destructive' }, () => {
  let context: BrowserContext;
  let page: Page;
  let distro: string | null = null;
  let ready = false;

  const inDistro = (script: string) =>
    execFileSync('wsl.exe', ['-d', distro!, '--', 'sh', '-c', script], { stdio: 'pipe', timeout: 30_000 }).toString();

  /** Gives the daemon its directory back. Idempotent; runs on every exit path. */
  const restoreHost = () => {
    if (!distro) return;
    try { inDistro(`chmod 755 "$HOME/${REMOTE_SERVER_DIR}" 2>/dev/null; true`); } catch { /* best effort */ }
  };

  test.beforeAll(async ({ browser }) => {
    if (!isWindows || !destructiveWslAllowed()) return;
    if (!(await checkWslFixture()) || !(await checkWslSessionServer())) return;
    distro = await getDefaultWslDistro();
    if (!distro) return;
    restoreHost();
    // From an empty layout: the E2E instance keeps its desktops between specs, and a restored
    // overlay (an earlier spec's editor) would sit over the terminal this test types into.
    await closeAllSessions();
    context = await browser.newContext();
    page = await context.newPage();
    await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
    ready = true;
  });

  test.afterAll(async () => {
    restoreHost();
    await context?.close();
  });

  test('a failing reconnect can be cancelled, stays cancelled, and Reconnect recovers the tab', async () => {
    test.skip(isWindows && !destructiveWslAllowed(), DESTRUCTIVE_WSL_SKIP_REASON);
    test.skip(!ready, 'WSL fixture or deployed session server unavailable');
    test.setTimeout(300_000);

    await runCommand(page, 'Write-Output "before-drop"');
    await assertTextOutput(page, 'before-drop');

    try {
      // Unreachable for good: no daemon, and nothing the loop can start or redeploy.
      // The E2E instance's directory and daemon (fixtures/remote-layout.ts); the pattern is
      // bracketed so it cannot match this sh -c.
      inDistro(`chmod 000 "$HOME/${REMOTE_SERVER_DIR}"; pkill -f '[.]${REMOTE_SERVER_DIR.slice(1)}/.*--daemon'; true`);

      // One desktop, one foreground tab: the WSL one.
      const banner = page.locator('.reconnect-banner');
      await expect(banner, 'the dropped bridge never showed as reconnecting').toHaveClass(/reconnecting/, { timeout: 90_000 });
      await banner.getByRole('button', { name: 'Cancel' }).click();

      // Cancelled: the loop ends and the banner offers a manual Reconnect instead.
      await expect(banner, 'Cancel did not stop the reconnect').not.toHaveClass(/reconnecting/, { timeout: 20_000 });
      const reconnect = banner.getByRole('button', { name: 'Reconnect' });
      await expect(reconnect).toBeVisible();

      // ...and it stays stopped: nothing resumes the loop behind the user's back.
      await page.waitForTimeout(15_000);
      await expect(banner).not.toHaveClass(/reconnecting/);
      await expect(reconnect).toBeVisible();

      // Recoverable: once the host is usable again, Reconnect brings the tab back.
      restoreHost();
      await reconnect.click();
      await expect(banner, 'Reconnect did not recover the tab').toHaveCount(0, { timeout: 180_000 });
    } finally {
      restoreHost();
    }

    await runCommand(page, 'Write-Output "after-reconnect"');
    await assertTextOutput(page, 'after-reconnect');
  });
});
