// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  textarea,
  executionOutput,
  runCommand,
  resetAppState,
  waitForSession,
  closeAllSessions,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  destructiveWslAllowed,
  DESTRUCTIVE_WSL_SKIP_REASON,
  assertTextOutput,
  isWindows,
} from '../fixtures';
// The E2E backend's install directory on the distro (fixtures/remote-layout.ts).
import { REMOTE_SERVER_DIR } from '../fixtures/remote-layout';

/**
 * WSL sm:connect round-trip after fresh bootstrap.
 *
 * Problem that exposed this gap: The WSL session server binary was from March 28;
 * sm.connect was added April 2. The hash-based auto-redeploy should have caught
 * this, but there was no E2E test to verify the round-trip. The bug was only
 * discovered when the user manually clicked WSL.
 *
 * What these tests verify:
 *   1. Killing the daemon and removing version files (simulates stale deployment)
 *      triggers a fresh bootstrap when connecting to WSL.
 *   2. After bootstrap, sm:connect succeeds (a sessionManagerId is returned).
 *   3. A process can be created (no "sm.connect not found" error).
 *   4. The process can execute a command and return output.
 */

// All tests run serially — they share a single WSL context and mutate daemon state.
test.describe.configure({ mode: 'serial' });

// @destructive: every test here kills the distro's session daemons to force a bootstrap.
test.describe('WSL sm:connect round-trip after fresh bootstrap', { tag: '@destructive' }, () => {
  let wslContext: BrowserContext;
  let wslPage: Page;
  let distro: string | null = null;
  let wslAvailable = false;
  let sessionServerDeployed = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows || !destructiveWslAllowed()) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    sessionServerDeployed = await checkWslSessionServer();

    // Navigate once — all tests in this describe share the WSL connection.
    if (wslAvailable && distro && sessionServerDeployed) {
      wslContext = await browser.newContext();
      wslPage = await wslContext.newPage();
      try {
        await waitForSession(
          wslPage,
          `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`
        );
      } catch {
        await wslContext.close();
        wslContext = undefined!;
        wslPage = undefined!;
        wslAvailable = false;
      }
    }
  });

  test.afterAll(async () => {
    await wslContext?.close();
  });

  function skipIfUnavailable() {
    if (!isWindows) {
      test.skip(true, 'WSL tests only run on Windows');
      return true;
    }
    if (!destructiveWslAllowed()) {
      test.skip(true, DESTRUCTIVE_WSL_SKIP_REASON);
      return true;
    }
    if (!wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distros with pwsh installed');
      return true;
    }
    if (!sessionServerDeployed) {
      test.skip(
        true,
        'WSL session server not deployed (run scripts/deploy-dev-session-server.sh)'
      );
      return true;
    }
    return false;
  }

  /**
   * Helper: run a shell command in WSL and return stdout (trimmed).
   * Used to inspect daemon state from within tests.
   */
  async function wslExec(cmd: string): Promise<string> {
    const { execSync } = await import('child_process');
    try {
      const out = execSync(`wsl -d ${distro} -- sh -c ${JSON.stringify(cmd)}`, {
        encoding: 'utf8',
        stdio: 'pipe',
      });
      return out.trim();
    } catch {
      return '';
    }
  }

  /**
   * Kill the WSL session server daemon and remove the version/socket files so
   * the next connect is forced to perform a full bootstrap + redeploy.
   */
  async function resetWslDaemon(): Promise<void> {
    // Kill the daemon process (pkill returns non-zero if nothing was killed — ignore).
    await wslExec(
      // Narrow on purpose: `pkill -f BeagleTerm.SessionServer` also matched the bootstrap PROBE
      // (its script text names the dll and sits in the shell's cmdline) and killed a connect
      // in flight, which left the shared page bound to a local session.
      // No quotes inside: this string is JSON.stringify'd into a Windows command line, where
      // nested double quotes do not survive. The regex dot matches the space.
      // Both daemon shapes: the self-contained deploy runs as `workspace-server --daemon`,
      // which the dll pattern alone never matched — so the daemon survived and the connect
      // refused to replace a live server instead of bootstrapping.
      'pkill -f "[w]orkspace-server --daemon" 2>/dev/null; pkill -f "[S]essionServer.dll --daemon" 2>/dev/null || true'
    );
    // Remove version files that guard against unnecessary redeploy.
    await wslExec(`rm -f ~/${REMOTE_SERVER_DIR}/.version ~/${REMOTE_SERVER_DIR}/.version-fd 2>/dev/null || true`);
    // Small pause to let WSL process table settle.
    await new Promise((r) => setTimeout(r, 500));
  }

  // ── Test 1: Version file present after fresh bootstrap ────────────────────────

  test(`bootstrap creates .version file in ~/${REMOTE_SERVER_DIR}/`, async () => {
    test.setTimeout(90_000);
    if (skipIfUnavailable()) return;

    // Kill daemon and remove version files to force a full bootstrap.
    await resetWslDaemon();

    // Close existing sessions so the next page navigation triggers a fresh connect.
    await closeAllSessions();

    // Navigate fresh — this forces the backend to bootstrap the session server.
    const freshContext = await wslPage.context().browser()!.newContext();
    const freshPage = await freshContext.newPage();
    try {
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`
      );

      // Confirm the bootstrap wrote a version marker. WHICH marker depends on the deploy
      // topology ServerDeployment.IsDotNetCompatible chose: framework-dependent writes
      // `.version-fd`, self-contained writes `.version`. A host with .NET 10+ takes the FD
      // path, so asserting `.version` alone fails on exactly the common configuration.
      // Polled, not read once: the session can be usable before the deploy that this reset
      // forced has finished — the connect rides the shared session manager's reconnect while
      // bootstrap runs beside it, and the marker is the LAST thing the deploy chain writes.
      // (Measured: marker present ~15s after the socket answered.)
      const readMarker = () =>
        wslExec(`cat ~/${REMOTE_SERVER_DIR}/.version-fd 2>/dev/null || cat ~/${REMOTE_SERVER_DIR}/.version 2>/dev/null || echo MISSING`);
      await expect
        .poll(readMarker, {
          message: 'a version marker (.version or .version-fd) should exist after bootstrap (stale-deploy detection failed)',
          timeout: 60_000,
        })
        .not.toBe('MISSING');
      expect((await readMarker()).trim()).not.toBe('');
    } finally {
      await freshContext.close();
    }
  });

  // ── Test 2: sm:connect succeeds and returns sessionManagerId ─────────────────

  test('sm:connect succeeds after fresh bootstrap (no sm.connect not found error)', async () => {
    test.setTimeout(90_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    // Verify the session is active — textarea must be enabled with "Enter command"
    // placeholder. If sm:connect failed, the placeholder shows an error.
    await expect(textarea(wslPage)).toBeEnabled({ timeout: 10_000 });
    await expect(textarea(wslPage)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 10_000,
    });

    // Run a simple command — this will fail immediately if sm:connect did not succeed.
    await runCommand(wslPage, "'sm-connect-ok'");

    // Must produce text output, not an error about sm.connect.
    const errorCount = await wslPage.locator('.error-message').count();
    if (errorCount > 0) {
      const errorText = await wslPage.locator('.error-message').first().textContent();
      // Fail with a descriptive message so regressions are obvious.
      expect(errorText ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
    }

    await assertTextOutput(wslPage, 'sm-connect-ok');
  });

  // ── Test 3: Fresh bootstrap — kill daemon, reconnect, execute a command ───────

  test('fresh bootstrap: kill daemon → reconnect → execute command succeeds', async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;

    // Simulate a stale deployment: kill the daemon and remove version files.
    await resetWslDaemon();

    // Close backend sessions so the reconnect will trigger a full re-bootstrap.
    await closeAllSessions();

    // Open a brand-new browser context to get a clean page with no cached state.
    const freshContext = await wslPage.context().browser()!.newContext();
    const freshPage = await freshContext.newPage();
    try {
      // This waitForSession call exercises the full bootstrap path:
      //   1. Backend detects no version file → deploys fresh binary
      //   2. Daemon starts in WSL
      //   3. sm:connect RPC succeeds
      //   4. Frontend gets sessionManagerId → session becomes "Enter command" ready
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`
      );

      // Execute a command to confirm the full round-trip works.
      await runCommand(freshPage, "'bootstrap-roundtrip-ok'");

      // Must produce output, not an sm:connect failure.
      const errorCount = await freshPage.locator('.error-message').count();
      if (errorCount > 0) {
        const errorText = await freshPage.locator('.error-message').first().textContent();
        expect(errorText ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
      }

      await expect(
        freshPage.locator('.output-block').last()
      ).toContainText('bootstrap-roundtrip-ok', { timeout: 15_000 });
    } finally {
      await freshContext.close();
    }
  });

  // ── Test 4: No sm.connect error with a basic Get-Location command ─────────────

  test('WSL session executes Get-Location without sm:connect error', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // A fresh context, like the tests before it: they call closeAllSessions() and kill the
    // daemon under the SHARED page, whose desktop then answers from whatever session the
    // reconnect left it on — observed as Get-Location printing C:\Users\... under a tab
    // still badged WSL. That is a test reading a page another test invalidated, not a
    // product result either way.
    const freshContext = await wslPage.context().browser()!.newContext();
    const freshPage = await freshContext.newPage();
    try {
      await waitForSession(freshPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      await runCommand(freshPage, 'Get-Location');

      // Must produce a path (Linux path), not an error.
      await expect(freshPage.locator('.error-message')).toHaveCount(0);
      await assertTextOutput(freshPage, /\//);
    } finally {
      await freshContext.close();
    }
  });
});
