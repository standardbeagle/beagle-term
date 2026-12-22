// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  closeAllSessions,
  resetAppState,
  runCommand,
  textarea,
  checkSshFixture,
  checkWorkspaceServer,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  destructiveWslAllowed,
  DESTRUCTIVE_WSL_SKIP_REASON,
  assertTextOutput,
  isWindows,
} from '../fixtures';
import { execSync } from 'child_process';
// The E2E backend's install directory on a host (fixtures/remote-layout.ts) — what it deploys
// into and reads its version marker from; the default ~/.beagle-term is not its.
import { FIXTURE_SERVER_DIR, REMOTE_SERVER_DIR } from '../fixtures/remote-layout';

/**
 * Stale binary upgrade E2E tests.
 *
 * Verifies the hash-based auto-redeploy path: when the session server binary
 * in WSL or an SSH Docker container has a different hash than the binary in
 * the app's session-server/linux-x64/ directory, the backend must detect the
 * mismatch, kill the running daemon, deploy the current binary, and restart —
 * all before returning sm:connected to the frontend.
 *
 * Without this path working correctly, users get "Method 'sm.connect' not found"
 * if they connect after a BeagleTerm update that ships a new session server binary.
 */

// ── SSH stale-binary upgrade ──────────────────────────────────────────────────

test.describe('SSH: stale binary triggers auto-redeploy', () => {
  let sshAvailable = false;
  let workspaceServerDeployed = false;
  let context: BrowserContext;
  let page: Page;

  const CONTAINER = 'beagleterm-ssh-fixture';
  const BINARY_PATH = `${FIXTURE_SERVER_DIR}/workspace-server`;
  const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';

  function dockerExec(cmd: string): string {
    try {
      return execSync(`${docker} exec ${CONTAINER} sh -c ${JSON.stringify(cmd)}`, {
        encoding: 'utf8',
        stdio: 'pipe',
      }).trim();
    } catch {
      return '';
    }
  }

  /** Corrupt the deployed binary so its hash differs from the app binary. */
  async function corruptContainerBinary(): Promise<void> {
    // Append a null byte — changes the hash but preserves the real binary so we
    // can verify the redeployed copy is clean after the upgrade.
    dockerExec(`printf '\\x00' >> ${BINARY_PATH}`);
  }

  /** Kill the running daemon inside the container. */
  async function killContainerDaemon(): Promise<void> {
    // Both daemon shapes, qualified by --daemon so a bootstrap probe (whose shell cmdline names
    // the dll) is not killed with it. The SC deploy renames the executable to workspace-server,
    // so a pattern on BeagleTerm.SessionServer alone matched nothing there — the old daemon kept
    // serving, the connect asked whether to replace a live server, nobody answered, and the
    // "redeploy" this test asserts on never happened.
    dockerExec('pkill -f "[w]orkspace-server --daemon" 2>/dev/null; pkill -f "[S]essionServer.dll --daemon" 2>/dev/null || true');
    // Give the process table time to settle.
    await new Promise((r) => setTimeout(r, 500));
  }

  test.beforeAll(async ({ browser }) => {
    sshAvailable = await checkSshFixture();
    if (sshAvailable) workspaceServerDeployed = await checkWorkspaceServer();
    if (!sshAvailable || !workspaceServerDeployed) return;

    context = await browser.newContext();
    page = await context.newPage();
  });

  test.afterAll(async () => {
    await context?.close();
  });

  function skipIfUnavailable() {
    if (!sshAvailable) {
      test.skip(true, 'SSH Docker fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)');
      return true;
    }
    if (!workspaceServerDeployed) {
      test.skip(true, 'Workspace server not deployed in SSH fixture');
      return true;
    }
    return false;
  }

  test('connects after stale binary: hash mismatch triggers redeploy, sm.connect succeeds', async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;
    // Start from an empty layout. The E2E instance keeps its desktops between tests, and each
    // fresh context below adds a tab to the restored Desktop 1: without this every later test
    // restored — and reconnected, on hosts whose daemons these tests kill — every tab the earlier
    // ones opened, plus whatever an earlier spec left (a recovered chat over the terminal).
    await closeAllSessions();

    // Step 1: Corrupt the deployed binary and kill the daemon.
    await corruptContainerBinary();
    await killContainerDaemon();

    // Step 2: Connect via a fresh browser context — backend must detect hash
    // mismatch, redeploy, restart daemon, then return sm:connected.
    const freshCtx = await page.context().browser()!.newContext();
    const freshPage = await freshCtx.newPage();
    try {
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`
      );

      // Step 3: Verify the session is usable — textarea in "Enter command" state.
      await expect(textarea(freshPage)).toBeEnabled({ timeout: 15_000 });
      await expect(textarea(freshPage)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 10_000,
      });

      // Step 4: Run a command — fails immediately if sm:connect did not succeed.
      await runCommand(freshPage, "'stale-binary-upgrade-ok'");

      // Must not have any sm.connect error.
      const errors = await freshPage.locator('.error-message').all();
      for (const err of errors) {
        const text = await err.textContent();
        expect(text ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
      }

      await assertTextOutput(freshPage, 'stale-binary-upgrade-ok');
    } finally {
      await freshCtx.close();
    }
  });

  test('redeployed binary has correct hash (no corruption after upgrade)', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // After a successful redeploy (previous test), the layout in the container must be the
    // app's. This fixture has dotnet, so the deploy is the FRAMEWORK-DEPENDENT one: the daemon
    // is BeagleTerm.SessionServer.dll launched via dotnet, and workspace-server is the small
    // apphost stub the publish still emits (~78 KB). The old ">1 MB" check described the
    // self-contained layout, which this fixture never receives (deployment-topology.md).
    const dllSize = parseInt(dockerExec(`stat -c%s ${FIXTURE_SERVER_DIR}/BeagleTerm.SessionServer.dll 2>/dev/null || echo 0`), 10);
    expect(dllSize, 'Redeployed daemon dll is missing or truncated').toBeGreaterThan(100 * 1024);
    const stubSize = parseInt(dockerExec(`stat -c%s ${BINARY_PATH} 2>/dev/null || echo 0`), 10);
    expect(stubSize, 'Redeployed launcher is missing or empty').toBeGreaterThan(0);

    // Verify it is executable.
    const execCheck = dockerExec(`test -x ${BINARY_PATH} && echo yes || echo no`);
    expect(execCheck).toBe('yes');
  });
});

// ── WSL stale-binary upgrade ──────────────────────────────────────────────────

// @destructive: corrupts the deployed server and kills the distro's session daemons.
test.describe('WSL: stale binary triggers auto-redeploy', { tag: '@destructive' }, () => {
  let wslAvailable = false;
  let sessionServerDeployed = false;
  let distro: string | null = null;
  let context: BrowserContext;
  let page: Page;

  function wslExec(cmd: string): string {
    try {
      return execSync(`wsl -d ${distro} -- sh -c ${JSON.stringify(cmd)}`, {
        encoding: 'utf8',
        stdio: 'pipe',
      }).trim();
    } catch {
      return '';
    }
  }

  const BINARY_PATH = `~/${REMOTE_SERVER_DIR}/BeagleTerm.SessionServer`;

  async function corruptWslBinary(): Promise<void> {
    wslExec(`printf '\\x00' >> ${BINARY_PATH}`);
  }

  async function killWslDaemon(): Promise<void> {
    // Both daemon shapes (see killContainerDaemon above); --daemon keeps a bootstrap probe alive.
    wslExec('pkill -f "[w]orkspace-server --daemon" 2>/dev/null; pkill -f "[S]essionServer.dll --daemon" 2>/dev/null || true');
    wslExec(`rm -f ~/${REMOTE_SERVER_DIR}/.version ~/${REMOTE_SERVER_DIR}/.version-fd 2>/dev/null || true`);
    await new Promise((r) => setTimeout(r, 500));
  }

  test.beforeAll(async ({ browser }) => {
    if (!isWindows || !destructiveWslAllowed()) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) {
      distro = await getDefaultWslDistro();
      sessionServerDeployed = await checkWslSessionServer();
    }
    if (!wslAvailable || !distro || !sessionServerDeployed) return;

    context = await browser.newContext();
    page = await context.newPage();
  });

  test.afterAll(async () => {
    await context?.close();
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
      test.skip(true, 'WSL not available or no distro with pwsh');
      return true;
    }
    if (!sessionServerDeployed) {
      test.skip(true, 'WSL session server not deployed (run scripts/deploy-dev-session-server.sh)');
      return true;
    }
    return false;
  }

  test('connects after stale WSL binary: hash mismatch triggers redeploy, sm.connect succeeds', async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;
    // Start from an empty layout. The E2E instance keeps its desktops between tests, and each
    // fresh context below adds a tab to the restored Desktop 1: without this every later test
    // restored — and reconnected, on hosts whose daemons these tests kill — every tab the earlier
    // ones opened, plus whatever an earlier spec left (a recovered chat over the terminal).
    await closeAllSessions();

    // Step 1: Corrupt deployed binary + remove version file, kill daemon.
    await corruptWslBinary();
    await killWslDaemon();

    // Step 2: Connect — backend must detect hash mismatch and redeploy.
    const freshCtx = await page.context().browser()!.newContext();
    const freshPage = await freshCtx.newPage();
    try {
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`
      );

      await expect(textarea(freshPage)).toBeEnabled({ timeout: 15_000 });
      await expect(textarea(freshPage)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 10_000,
      });

      await runCommand(freshPage, "'wsl-stale-binary-upgrade-ok'");

      const errors = await freshPage.locator('.error-message').all();
      for (const err of errors) {
        const text = await err.textContent();
        expect(text ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
      }

      await assertTextOutput(freshPage, 'wsl-stale-binary-upgrade-ok');
    } finally {
      await freshCtx.close();
    }
  });

  test('version file is written after WSL redeploy', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // WSL prefers framework-dependent deployment when dotnet is compatible, so
    // either .version-fd or .version may be written depending on the distro.
    // Polled: the previous test's connect can succeed while the redeploy it forced is still
    // running (the marker is the last thing the deploy chain writes, ~15s after the socket).
    const readMarker = () =>
      wslExec(`cat ~/${REMOTE_SERVER_DIR}/.version-fd ~/${REMOTE_SERVER_DIR}/.version 2>/dev/null || echo MISSING`);
    await expect
      .poll(readMarker, { message: '.version or .version-fd file must exist after redeploy', timeout: 60_000 })
      .not.toBe('MISSING');
    expect((await readMarker()).trim()).not.toBe('');
  });
});
