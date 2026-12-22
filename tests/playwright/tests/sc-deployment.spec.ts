// e2e: windows: an SSH session never binds its foreground process on a Linux backend (Linux tier run 2026-12-13); investigate
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  closeAllSessions,
  runCommand,
  textarea,
  checkSshFixture,
  checkWorkspaceServer,
  checkNoDotnetFixture,
  assertTextOutput,
} from '../fixtures';
import { execSync } from 'child_process';
import { FIXTURE_SERVER_DIR } from '../fixtures/remote-layout';

/**
 * SC (self-contained) deployment path E2E tests.
 *
 * Verifies that the backend correctly selects the self-contained (SC) binary
 * when the remote host has no .NET runtime installed (port 2229, no-dotnet
 * container), and that the framework-dependent (FD) path still works when
 * .NET IS present (port 2232, standard container).
 *
 * The SC binary is deployed from session-server/linux-x64/BeagleTerm.SessionServer.
 * The FD binary is deployed from session-server/linux-x64-fd/BeagleTerm.SessionServer.
 *
 * The hash-based auto-redeploy path is also tested for the SC binary, mirroring
 * the stale-binary-upgrade.spec.ts pattern for the FD path.
 */

const docker = process.platform === 'win32' ? 'wsl docker' : 'docker';
const NODOTNET_CONTAINER = 'beagleterm-ssh-nodotnet';
// The E2E instance's install directory (fixtures/remote-layout.ts): what the e2e backend deploys.
const NODOTNET_VERSION_FILE = `${FIXTURE_SERVER_DIR}/.version`;

function dockerExec(container: string, cmd: string): string {
  try {
    return execSync(`${docker} exec ${container} sh -c ${JSON.stringify(cmd)}`, {
      encoding: 'utf8',
      stdio: 'pipe',
    }).trim();
  } catch {
    return '';
  }
}

// ── Test 1: SC binary is chosen when dotnet is absent ────────────────────────

test.describe('SC deployment: no-dotnet container uses SC binary', () => {
  let noDotnetAvailable = false;
  let context: BrowserContext;
  let page: Page;

  test.beforeAll(async ({ browser }) => {
    noDotnetAvailable = await checkNoDotnetFixture();
    if (!noDotnetAvailable) return;

    context = await browser.newContext();
    page = await context.newPage();
  });

  test.afterAll(async () => {
    await context?.close();
  });

  function skipIfUnavailable(): boolean {
    if (!noDotnetAvailable) {
      test.skip(
        true,
        'No-dotnet SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)'
      );
      return true;
    }
    return false;
  }

  test('SC binary is chosen when dotnet is absent: sm.connect succeeds and command returns output', async () => {
    test.setTimeout(90_000);
    if (skipIfUnavailable()) return;
    // Start from an empty layout. The E2E instance keeps its desktops between tests, and each
    // fresh context below adds a tab to the restored Desktop 1: without this every later test
    // restored — and reconnected, on hosts whose daemons these tests kill — every tab the earlier
    // ones opened, plus whatever an earlier spec left (a recovered chat over the terminal).
    await closeAllSessions();

    // Connect to the no-dotnet container (port 2229) — backend must detect that
    // dotnet is absent and deploy the SC binary from session-server/linux-x64/.
    const freshCtx = await page.context().browser()!.newContext();
    const freshPage = await freshCtx.newPage();
    try {
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh-nodotnet')}`
      );

      // Session must be usable — textarea ready in "Enter command" state.
      await expect(textarea(freshPage)).toBeEnabled({ timeout: 15_000 });
      await expect(textarea(freshPage)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 10_000,
      });

      // Run a command — fails immediately if sm.connect did not succeed.
      await runCommand(freshPage, "'sc-binary-ok'");

      // Must not have any sm.connect error.
      const errors = await freshPage.locator('.error-message').all();
      for (const err of errors) {
        const text = await err.textContent();
        expect(text ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
      }

      await assertTextOutput(freshPage, 'sc-binary-ok');
    } finally {
      await freshCtx.close();
    }
  });

  test('dotnet is absent in no-dotnet container', async () => {
    test.setTimeout(30_000);
    if (skipIfUnavailable()) return;

    // Confirm the container genuinely lacks dotnet — this validates the test premise.
    const dotnetCheck = dockerExec(NODOTNET_CONTAINER, 'which dotnet 2>/dev/null || echo absent');
    expect(dotnetCheck, 'dotnet must not be on PATH in the no-dotnet container').toBe('absent');
  });
});

// ── Test 2: SC stale binary triggers upgrade ──────────────────────────────────

test.describe('SC deployment: stale SC binary triggers auto-redeploy', () => {
  let noDotnetAvailable = false;
  let context: BrowserContext;
  let page: Page;

  /** Corrupt the .version file so the hash appears stale without breaking the binary. */
  function corruptVersionFile(): void {
    dockerExec(NODOTNET_CONTAINER, `echo 'stale-hash-xxxxxxxxxxxxxxxx' > ${NODOTNET_VERSION_FILE}`);
  }

  /** Kill the running daemon inside the no-dotnet container. */
  async function killContainerDaemon(): Promise<void> {
    // The SC deploy renames the executable to workspace-server, so the old pattern on
    // BeagleTerm.SessionServer matched nothing in this container: the stale daemon kept serving,
    // the connect asked before replacing a live server, and headless E2E has nobody to answer.
    dockerExec(NODOTNET_CONTAINER, 'pkill -f "[w]orkspace-server --daemon" 2>/dev/null; pkill -f "[S]essionServer.dll --daemon" 2>/dev/null || true');
    await new Promise((r) => setTimeout(r, 500));
  }

  test.beforeAll(async ({ browser }) => {
    noDotnetAvailable = await checkNoDotnetFixture();
    if (!noDotnetAvailable) return;

    context = await browser.newContext();
    page = await context.newPage();
  });

  test.afterAll(async () => {
    await context?.close();
  });

  function skipIfUnavailable(): boolean {
    if (!noDotnetAvailable) {
      test.skip(
        true,
        'No-dotnet SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)'
      );
      return true;
    }
    return false;
  }

  test('SC stale binary triggers upgrade: hash mismatch triggers redeploy, sm.connect succeeds', async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;
    // Start from an empty layout. The E2E instance keeps its desktops between tests, and each
    // fresh context below adds a tab to the restored Desktop 1: without this every later test
    // restored — and reconnected, on hosts whose daemons these tests kill — every tab the earlier
    // ones opened, plus whatever an earlier spec left (a recovered chat over the terminal).
    await closeAllSessions();

    // Step 1: Overwrite the .version file with a wrong hash and kill the daemon.
    // Overwriting the version file (not the binary) is sufficient: on next connect
    // the backend reads .version, sees a hash mismatch, and redeploys the SC binary.
    corruptVersionFile();
    await killContainerDaemon();

    // Step 2: Connect via a fresh browser context — backend must detect hash
    // mismatch, redeploy the SC binary, restart daemon, then return sm:connected.
    const freshCtx = await page.context().browser()!.newContext();
    const freshPage = await freshCtx.newPage();
    try {
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh-nodotnet')}`
      );

      // Step 3: Session must be usable after the upgrade.
      await expect(textarea(freshPage)).toBeEnabled({ timeout: 15_000 });
      await expect(textarea(freshPage)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 10_000,
      });

      // Step 4: Run a command — fails immediately if sm.connect did not succeed.
      await runCommand(freshPage, "'sc-stale-binary-upgrade-ok'");

      // Must not have any sm.connect error.
      const errors = await freshPage.locator('.error-message').all();
      for (const err of errors) {
        const text = await err.textContent();
        expect(text ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
      }

      await assertTextOutput(freshPage, 'sc-stale-binary-upgrade-ok');
    } finally {
      await freshCtx.close();
    }
  });

  test('version file is written after SC redeploy', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // After the previous test triggered a redeploy, .version should contain a
    // non-empty, non-stale hash written by the backend.
    //
    // Polled, not read once (the same rule wsl-bootstrap.spec.ts follows): the previous test's
    // session can be answered through the shared connection's reconnect while the redeploy still
    // runs beside it, and the marker is the LAST thing the deploy chain writes. Read once, this
    // passed or failed on how quickly the previous test happened to finish.
    const readVersion = () => dockerExec(
      NODOTNET_CONTAINER,
      `cat ${NODOTNET_VERSION_FILE} 2>/dev/null || echo MISSING`
    ).trim();
    await expect
      .poll(readVersion, { message: '.version still stale after the SC redeploy', timeout: 45_000 })
      .not.toMatch(/stale-hash|^MISSING$|^$/);
    const versionContent = readVersion();
    expect(versionContent, '.version file must exist after SC redeploy').not.toBe('MISSING');
    expect(versionContent.trim(), '.version file must not be empty').not.toBe('');
    expect(versionContent.trim(), '.version file must not contain stale hash').not.toMatch(
      /stale-hash/
    );
  });
});

// ── Test 3: FD binary is chosen when dotnet IS present (regression guard) ────

test.describe('FD deployment: standard container uses FD binary (regression guard)', () => {
  let sshAvailable = false;
  let workspaceServerDeployed = false;
  let context: BrowserContext;
  let page: Page;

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

  function skipIfUnavailable(): boolean {
    if (!sshAvailable) {
      test.skip(
        true,
        'SSH Docker fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)'
      );
      return true;
    }
    if (!workspaceServerDeployed) {
      test.skip(true, 'Workspace server not deployed in SSH fixture');
      return true;
    }
    return false;
  }

  test('FD binary is chosen when dotnet is present: sm.connect succeeds and command returns output', async () => {
    test.setTimeout(90_000);
    if (skipIfUnavailable()) return;
    // Start from an empty layout. The E2E instance keeps its desktops between tests, and each
    // fresh context below adds a tab to the restored Desktop 1: without this every later test
    // restored — and reconnected, on hosts whose daemons these tests kill — every tab the earlier
    // ones opened, plus whatever an earlier spec left (a recovered chat over the terminal).
    await closeAllSessions();

    // Connect to the standard dotnet container (port 2232, beagle-test-ssh).
    // Backend detects dotnet is present and uses the FD binary from linux-x64-fd/.
    const freshCtx = await page.context().browser()!.newContext();
    const freshPage = await freshCtx.newPage();
    try {
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`
      );

      // Session must be usable.
      await expect(textarea(freshPage)).toBeEnabled({ timeout: 15_000 });
      await expect(textarea(freshPage)).toHaveAttribute('placeholder', /Enter command/, {
        timeout: 10_000,
      });

      // Run a command — fails immediately if sm.connect did not succeed.
      await runCommand(freshPage, "'fd-binary-regression-ok'");

      // Must not have any sm.connect error.
      const errors = await freshPage.locator('.error-message').all();
      for (const err of errors) {
        const text = await err.textContent();
        expect(text ?? '').not.toMatch(/sm\.connect|not found|session manager/i);
      }

      await assertTextOutput(freshPage, 'fd-binary-regression-ok');
    } finally {
      await freshCtx.close();
    }
  });
});

// ── Test 4: SC package ships the native SQLite asset + managed provider ──────────

test.describe('SC deployment: native SQLite asset shipped in the SC package', () => {
  let noDotnetAvailable = false;

  test.beforeAll(async () => {
    noDotnetAvailable = await checkNoDotnetFixture();
  });

  test('deployed SC session-server dir contains libe_sqlite3.so and the managed provider', async () => {
    test.setTimeout(30_000);
    if (!noDotnetAvailable) {
      test.skip(
        true,
        'No-dotnet SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)'
      );
      return;
    }

    // The SC (self-contained) package is deployed to the E2E instance's directory in the
    // no-dotnet container. Without the native e_sqlite3 next to the managed provider, db.connect
    // degrades to CapabilityUnavailable — so both must physically ship inside the SC artifact.
    const listing = dockerExec(NODOTNET_CONTAINER, `ls -1 ${FIXTURE_SERVER_DIR} 2>/dev/null`);
    expect(listing, 'SC package must ship the native linux-x64 SQLite asset').toMatch(
      /libe_sqlite3\.so/
    );
    expect(listing, 'SC package must ship the managed Microsoft.Data.Sqlite provider').toMatch(
      /Microsoft\.Data\.Sqlite\.dll/
    );
  });
});
