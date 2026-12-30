// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  gotoApp,
  gotoAppWithConnection,
  gotoWorkspaceApp,
  waitForSession,
  resetAppState,
  textarea,
  executionOutput,
  xtermContainer,
  activePty,
  ptyHeader,
  runCommand,
  checkSshFixture,
  checkDockerFixture,
  getDefaultWslDistro,
  destructiveWslAllowed,
  DESTRUCTIVE_WSL_SKIP_REASON,
  checkWslFixture,
  checkWslSessionServer,
  checkWorkspaceServer,
  assertRichObjectOutput,
  assertTextOutput,
  focusXterm,
  typeInXterm,
  isWindows,
  PS_TEMP_DIR,
  PS_HOME_DIR,
} from '../fixtures';
import { REMOTE_SOCKET_SUFFIX } from '../fixtures/remote-layout';

// All describe groups run serially; each manages its own context/page.
test.describe.configure({ mode: 'serial' });

// ── Local PS session ─────────────────────────────────────────────────────────

test.describe('local session', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('ls returns rich object directory listing', async ({ localPage: page }) => {
    // Exact user action: type ls, expect rich PS object table (not PTY, not plain text, not error).
    await runCommand(page, 'ls');
    // ls in local PS must NOT launch a PTY overlay — it's an alias for Get-ChildItem.
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertRichObjectOutput(page);
  });

  test('Get-Location shows current path', async ({ localPage: page }) => {
    await runCommand(page, 'Get-Location');
    await assertTextOutput(page, /[/\\]/);
  });

  test('cd $HOME then Get-Location shows home directory', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_HOME_DIR}; Get-Location`);
    await assertTextOutput(page, /[/\\]/);
  });

  test('cd to temp dir then ls produces rich object output', async ({ localPage: page }) => {
    // ls must produce a table of FileInfo/DirectoryInfo objects — not plain text, not an error.
    await runCommand(page, `cd ${PS_TEMP_DIR}; ls | Select-Object -First 5`);
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertRichObjectOutput(page);
  });

  test('session state persists across commands', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_TEMP_DIR}; Get-Location`);
    await assertTextOutput(page, /(tmp|temp)/i);

    await runCommand(page, 'Get-Location');
    await assertTextOutput(page, /(tmp|temp)/i);
  });
});

// ── WSL workspace session ────────────────────────────────────────────────────

test.describe('WSL workspace session', () => {
  let context: BrowserContext;
  let page: Page;
  let distro: string | null = null;
  let wslAvailable = false;
  let sessionServerDeployed = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    sessionServerDeployed = await checkWslSessionServer();

    // Navigate once — all 12 tests share this single WSL connection
    if (wslAvailable && distro && sessionServerDeployed) {
      context = await browser.newContext();
      page = await context.newPage();
      try {
        await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      } catch {
        // Connection failed — tests will skip via beforeEach guards
        await context.close();
        context = undefined!;
        page = undefined!;
        wslAvailable = false;
      }
    }
  });

  test.afterAll(async () => {
    await context?.close();
  });

  test.beforeEach(async () => {
    if (!isWindows || !wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distros with pwsh installed');
      return;
    }
    if (!sessionServerDeployed) {
      test.skip(true, 'WSL session server not deployed (run scripts/deploy-dev-session-server.sh)');
      return;
    }
    await resetAppState(page);
  });

  test('ls runs as PowerShell (not PTY) and produces rich object output', async () => {
    // THE core user scenario: type ls in a WSL session, expect rich PS object table.
    // This test fails if ls is routed to PTY, fails silently, or renders an error.
    await runCommand(page, 'ls');

    // ls must NOT launch a PTY overlay — NativeCommandOverrides maps ls → Get-ChildItem.
    // If pty-layer appears, the command was incorrectly routed to a native binary.
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });

    // Must produce rich object output (FileInfo/DirectoryInfo), not plain text or an error.
    await assertRichObjectOutput(page);
  });

  test('Get-ChildItem returns Linux directory listing as rich objects', async () => {
    await runCommand(page, 'Get-ChildItem');
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertRichObjectOutput(page);
  });

  test('cd /tmp then Get-Location shows Linux path', async () => {
    await runCommand(page, 'cd /tmp; Get-Location');
    // Get-Location returns a PathInfo object rendered as text
    await assertTextOutput(page, '/tmp');
  });

  test('ls is handled by BeagleTerm NativeCommandOverrides (not a PS alias on Linux)', async () => {
    // Linux PS 7.4 does NOT define ls/cat/cp etc. as built-in aliases (unlike Windows PS).
    // BeagleTerm handles ls → Get-ChildItem at the app layer via CommandAliasResolver.NativeCommandOverrides.
    // Verify that ls still produces rich object output (not PTY, not error).
    await runCommand(page, 'ls /');
    await expect(page.locator('.error-message')).toHaveCount(0);
    await expect(page.locator('.object-table-wrapper').last()).toBeVisible({ timeout: 15_000 });
  });

  test('ls /tmp produces rich object rows — not plain text, not PTY, not error', async () => {
    // Runs ls on a path with guaranteed entries (/tmp exists on all Linux distros).
    await runCommand(page, 'ls /tmp | Select-Object -First 3');

    // PTY overlay must stay hidden — ls goes through PS, not a native binary.
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });

    // Specific check: must render .object-table-wrapper (rich table widget).
    // A plain .output-block would mean objects fell through to text rendering.
    // An .error-message would mean the command failed. Say WHAT it said: a bare count is the
    // difference between a product defect and a leaked prompt from another spec.
    await expect(page.locator('.object-table-wrapper, .fallback-row, .error-message').first()).toBeVisible({ timeout: 15_000 });
    const errors = await page.locator('.error-message').allInnerTexts();
    expect(errors, `ls /tmp rendered an error: ${errors.join(' | ')}`).toEqual([]);
    await expect(page.locator('.object-table-wrapper, .fallback-row').first()).toBeVisible({ timeout: 15_000 });
  });

  test('cat reads file content via PowerShell Get-Content in WSL', async () => {
    await runCommand(page, "Set-Content /tmp/beagle-cat-test.txt 'hello-from-beagle-pwsh'");
    await expect(page.locator('.error-message')).toHaveCount(0);

    await runCommand(page, 'cat /tmp/beagle-cat-test.txt');
    // cat is Get-Content — produces text output, not PTY.
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertTextOutput(page, 'hello-from-beagle-pwsh');
  });

  test('pwd shows Linux path via PowerShell in WSL', async () => {
    await runCommand(page, 'cd /tmp; pwd');
    // pwd is Get-Location — plain text output.
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertTextOutput(page, '/tmp');
  });

  test('dir /tmp produces rich objects (same as ls)', async () => {
    await runCommand(page, 'dir /tmp | Select-Object -First 3');
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertRichObjectOutput(page);
  });

  test('dir alias resolves to Get-ChildItem in WSL PowerShell', async () => {
    await runCommand(page, 'Get-Alias -Name dir -ErrorAction SilentlyContinue | Select-Object -ExpandProperty ResolvedCommandName');
    await expect(page.locator('.error-message')).toHaveCount(0);
    const output = executionOutput(page).last();
    await expect(output).toBeVisible({ timeout: 15_000 });
    const text = await output.innerText().catch(() => '');
    test.skip(!text.trim(), 'dir alias not available in WSL PS');
    expect(text).toMatch(/Get-ChildItem/);
  });

  test('htop launches PTY overlay (WSL)', async () => {
    await textarea(page).fill('/x wsl htop');
    await textarea(page).press('Enter');

    const ptyVisible = await xtermContainer(page)
      .waitFor({ state: 'visible', timeout: 15_000 })
      .then(() => true)
      .catch(() => false);
    test.skip(!ptyVisible, 'htop not available in WSL distro');

    await expect(ptyHeader(page)).toBeVisible({ timeout: 5_000 });
    await page.keyboard.press('q');
    await expect(activePty(page)).toBeHidden({ timeout: 15_000 });
    await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
  });

  test('claude CLI is available in WSL (if installed)', async () => {
    await runCommand(page, 'Get-Command claude -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source');
    const output = executionOutput(page).last();
    await expect(output).toBeVisible({ timeout: 15_000 });
    const text = await output.textContent() ?? '';
    test.skip(!text.includes('claude'), 'claude CLI not installed in WSL');
    expect(text).toMatch(/claude/);
  });
});

// ── WSL daemon survival (regression test) ────────────────────────────────────
//
// Regression test for: daemon was launched with `nohup` which only protects
// against SIGHUP. WSL2 sends SIGTERM to the session's process group when
// the wsl.exe command-mode process exits, killing the daemon. The fix uses
// `setsid` to put the daemon in its own session/process group.
//
// This test kills any running daemon, then opens a fresh WSL connection
// (which triggers the full bootstrap code path), and verifies that `ls`
// returns rich object output — proving the daemon survived the bootstrap
// wsl.exe exit and the bridge successfully connected to it.

// @destructive: beforeAll kills the distro's session daemons so the connect must bootstrap.
test.describe('WSL daemon survival (regression)', { tag: '@destructive' }, () => {
  let context: BrowserContext;
  let page: Page;
  let distro: string | null = null;
  let wslAvailable = false;
  let sessionServerDeployed = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows || !destructiveWslAllowed()) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    sessionServerDeployed = await checkWslSessionServer();

    if (wslAvailable && distro && sessionServerDeployed) {
      // Kill any existing daemon so the connection must bootstrap from scratch
      try {
        const { execSync } = await import('child_process');
        execSync(
          `wsl -d ${distro} -e sh -c "` +
            // The E2E instance's socket directory (fixtures/remote-layout.ts).
            `_BD=\\"\\\${XDG_RUNTIME_DIR:+\\\${XDG_RUNTIME_DIR}/beagle-term${REMOTE_SOCKET_SUFFIX}}\\"; ` +
            `_BD=\\"\\\${_BD:-/tmp/beagle-term-\\$(id -un)${REMOTE_SOCKET_SUFFIX}}\\"; ` +
            `PID=\\$(cat \\"\\\$_BD/session-server.pid\\" 2>/dev/null); ` +
            `[ -n \\"\\\$PID\\" ] && kill \\"\\\$PID\\" 2>/dev/null; ` +
            `sleep 0.5; ` +
            `rm -f \\"\\\$_BD/session-server.sock\\" \\"\\\$_BD/session-server.pid\\" \\"\\\$_BD/session-server.sock.key\\"; ` +
            `for P in \\$(pgrep -f 'dotnet.*SessionServer' 2>/dev/null); do kill \\"\\\$P\\" 2>/dev/null; done; ` +
            `sleep 0.3"`,
          { stdio: 'ignore', timeout: 15_000 },
        );
      } catch {
        // Best effort — daemon may not have been running
      }

      // Navigate — this triggers WslConnection.ConnectAsync (bootstrap + bridge)
      context = await browser.newContext();
      page = await context.newPage();
      try {
        await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      } catch {
        await context.close();
        context = undefined!;
        page = undefined!;
        wslAvailable = false;
      }
    }
  });

  test.afterAll(async () => {
    await context?.close();
  });

  test.beforeEach(async () => {
    if (isWindows && !destructiveWslAllowed()) {
      test.skip(true, DESTRUCTIVE_WSL_SKIP_REASON);
      return;
    }
    if (!isWindows || !wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distros with pwsh installed');
      return;
    }
    if (!sessionServerDeployed) {
      test.skip(true, 'WSL session server not deployed (run scripts/deploy-dev-session-server.sh)');
      return;
    }
    await resetAppState(page);
  });

  test('ls returns rich objects after daemon kill + fresh bootstrap', async () => {
    // If the daemon died when the bootstrap wsl.exe exited (the nohup/SIGTERM bug),
    // the bridge would get "Connection refused" and the UI would show an error —
    // this assertion would fail.
    await runCommand(page, 'ls /tmp | Select-Object -First 3');
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertRichObjectOutput(page);
  });

  test('Get-Location returns Linux path after fresh bootstrap', async () => {
    await runCommand(page, 'cd /tmp; Get-Location');
    await assertTextOutput(page, '/tmp');
  });
});

// ── Workspace session (SSH + SessionServer) ───────────────────────────────────

test.describe('workspace session (SSH + server)', () => {
  let context: BrowserContext;
  let page: Page;
  let sshAvailable = false;
  let workspaceServerDeployed = false;

  test.beforeAll(async ({ browser }) => {
    sshAvailable = await checkSshFixture();
    if (sshAvailable) {
      workspaceServerDeployed = await checkWorkspaceServer();
    }
    if (sshAvailable && workspaceServerDeployed) {
      context = await browser.newContext();
      page = await context.newPage();
      try {
        await waitForSession(page, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`);
      } catch {
        await context.close();
        context = undefined!;
        page = undefined!;
        sshAvailable = false;
      }
    }
  });

  test.afterAll(async () => {
    await context?.close();
  });

  test.beforeEach(async () => {
    if (!sshAvailable) test.skip(true, 'SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)');
    if (!workspaceServerDeployed) test.skip(true, 'Workspace server not deployed in SSH fixture (run ./scripts/build.sh first)');
    await resetAppState(page);
  });

  test('ls returns rich object remote directory listing', async () => {
    // Same user scenario as WSL: type ls, expect rich object table not PTY or error.
    await runCommand(page, 'ls');
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await assertRichObjectOutput(page);
  });

  test('cd /tmp then Get-Location shows remote Linux path', async () => {
    await runCommand(page, 'cd /tmp; Get-Location');
    await assertTextOutput(page, '/tmp');
  });

  test('cat reads file content from /tmp on the remote host', async () => {
    // Bash mode (the default) transpiles `cat /tmp/x` to `Invoke-BashCat $env:TEMP\x`. The remote
    // session server runs on Linux, where TEMP is unset, so the path used to collapse to /x.
    await runCommand(page, "Set-Content /tmp/beagle-ssh-cat-test.txt 'hello-from-beagle-ssh'");
    await expect(page.locator('.error-message')).toHaveCount(0);

    await runCommand(page, 'cat /tmp/beagle-ssh-cat-test.txt');
    await expect(activePty(page)).toBeHidden({ timeout: 2_000 });
    await expect(page.locator('.error-message')).toHaveCount(0);
    await assertTextOutput(page, 'hello-from-beagle-ssh');
  });
});

// ── SSH connection timeout (regression test) ──────────────────────────────────
//
// Verifies that connecting to an unreachable SSH host produces a user-visible
// error within the configured timeout, rather than hanging indefinitely.
// Uses 192.0.2.1 (RFC 5737 TEST-NET-1) which is guaranteed non-routable.

test.describe('SSH connection timeout', () => {
  // The backend ConnectionTimeout is 30s; with SSH.NET SshConnectTimeout at 15s,
  // the error should surface well within 45s. Set the test timeout to 60s.
  test.setTimeout(60_000);

  test('unreachable SSH host shows error, does not hang', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();

    try {
      // Navigate with an unreachable workspace host. The frontend creates a pending process and
      // asks for the connection; the backend times out and reports the failure.
      await page.goto(
        `/?auto-session=${encodeURIComponent('workspace://testuser@192.0.2.1')}`
      );

      // The failure is shown IN the page — a toast for a stub tab that is removed, a
      // "Connection failed" status plus a retry marker for a tab that is kept — and never as a
      // browser alert(): that ran inside a WebSocket handler and stalled every later frame until
      // it was dismissed (desktop.svelte.ts, workspace:error). This test waited on a `dialog`
      // event for as long as that has been true, and went unnoticed because an earlier failure
      // in this serial file skipped it.
      //
      // The SSH connect timeout is 15s and the overall handler timeout is 30s, so this should
      // resolve in under 30s. A 45s wait gives margin for system load.
      // Scoped to the toast: the same text also lands in the (closed) notification list, which
      // comes first in the DOM and is not visible. The toast reads "Could not open session —
      // workspace://testuser@192.0.2.1: Connection to 192.0.2.1 was cancelled or timed out while
      // connecting", at ~17s.
      await expect(
        page.locator('.toast')
          .filter({ hasText: /could not open session|connection failed|timed out|refused|unreachable/i })
          .first()
      ).toBeVisible({ timeout: 45_000 });
    } finally {
      await context.close();
    }
  });
});

// ── Docker PTY session ────────────────────────────────────────────────────────
// Each test uses its own context+page to avoid cross-test PTY layer pollution.
// On Windows, `docker exec -it bash` run through ConPTY doesn't propagate the
// bash exit back to the host layer, so the end is never reported and the overlay
// never auto-closes — a per-test context is the cleanest isolation strategy.
//
// On Windows, Docker only exists inside WSL (docker.exe is not on the Windows PATH),
// so we spawn via `wsl docker exec -it` which routes through WSL's Docker CLI.

test.describe('Docker PTY session', () => {
  let dockerAvailable = false;
  // On Windows docker.exe is not on the Windows PATH; WSL has it.
  const dockerExecCmd = process.platform === 'win32'
    ? '/x wsl docker exec -it'
    : '/x docker exec -it';

  test.beforeAll(async () => {
    dockerAvailable = await checkDockerFixture();
  });

  test('bash PTY session: echo shows output from container', async ({ browser }) => {
    if (!dockerAvailable) {
      test.skip(true, 'Docker fixture not running (cd tests/playwright/fixtures/docker && ./setup.sh)');
      return;
    }
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await textarea(page).fill(`${dockerExecCmd} beagleterm-docker-fixture bash`);
      await textarea(page).press('Enter');

      await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
      await expect(ptyHeader(page)).toBeVisible({ timeout: 10_000 });

      // Focus the xterm helper textarea directly so keyboard events reach bash.
      await focusXterm(page);
      // Wait for bash prompt before typing — ensures the shell is ready.
      await expect(xtermContainer(page)).toContainText('$', { timeout: 15_000 });
      await page.keyboard.type('echo hello-from-bash\n');
      await expect(xtermContainer(page)).toContainText('hello-from-bash', { timeout: 10_000 });

      await page.keyboard.type('exit\n');
      await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
    } finally {
      await context.close();
    }
  });

  test('bash PTY session: cd /tmp then pwd shows /tmp', async ({ browser }) => {
    if (!dockerAvailable) {
      test.skip(true, 'Docker fixture not running (cd tests/playwright/fixtures/docker && ./setup.sh)');
      return;
    }
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await textarea(page).fill(`${dockerExecCmd} beagleterm-docker-fixture bash`);
      await textarea(page).press('Enter');

      await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
      await expect(ptyHeader(page)).toBeVisible({ timeout: 10_000 });
      await focusXterm(page);
      // Wait for bash prompt before typing — ensures the shell is ready.
      await expect(xtermContainer(page)).toContainText('$', { timeout: 15_000 });

      await page.keyboard.type('cd /tmp && pwd\n');
      await expect(xtermContainer(page)).toContainText('/tmp', { timeout: 10_000 });

      await page.keyboard.type('exit\n');
      await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
    } finally {
      await context.close();
    }
  });
});
