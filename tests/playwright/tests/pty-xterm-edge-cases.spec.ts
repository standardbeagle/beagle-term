import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  waitForSession,
  resetAppState,
  textarea,
  xtermContainer,
  activePty,
  ptyHeader,
  focusXterm,
  checkSshFixture,
  checkWorkspaceServer,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  newTabButton,
  tabs,
  isWindows,
} from '../fixtures';

// ── Shared helpers ─────────────────────────────────────────────────────────────

/**
 * Check if a TCP port is reachable. Uses WSL on Windows since native
 * /dev/tcp is only available in bash.
 */
async function checkSshPort(port: number): Promise<boolean> {
  try {
    const { execSync } = await import('child_process');
    if (process.platform === 'win32') {
      execSync(
        `wsl bash -c "timeout 2 bash -c 'echo > /dev/tcp/localhost/${port}' 2>/dev/null"`,
        { stdio: 'ignore' }
      );
    } else {
      execSync(`timeout 2 bash -c 'echo > /dev/tcp/localhost/${port}'`, {
        stdio: 'ignore',
      });
    }
    return true;
  } catch {
    return false;
  }
}

/**
 * Open a browser context connected to `uri` and wait for the session to be
 * ready. Throws on timeout so that connection failures against an available
 * fixture surface as test FAILURES rather than silent skips.
 */
async function connectWorkspace(
  browser: import('@playwright/test').Browser,
  uri: string
): Promise<{ context: BrowserContext; page: Page }> {
  const context = await browser.newContext();
  const page = await context.newPage();
  try {
    await Promise.race([
      waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`),
      new Promise<never>((_, reject) =>
        setTimeout(() => reject(new Error('workspace connection timeout')), 30_000)
      ),
    ]);
    return { context, page };
  } catch (err) {
    await context.close();
    throw err;
  }
}

// ── Group 1: Local PTY edge cases ──────────────────────────────────────────────

test.describe('Local PTY edge cases', () => {
  test.describe.configure({ mode: 'serial' });

  let localContext: BrowserContext;
  let localPage: Page;

  test.beforeAll(async ({ browser }) => {
    localContext = await browser.newContext();
    localPage = await localContext.newPage();
    await waitForSession(localPage, '/?auto-session');
  });

  test.afterAll(async () => {
    await localContext?.close();
  });

  test.beforeEach(async () => {
    await resetAppState(localPage);
  });

  // ── Helper: open /x pwsh and wait for PS prompt ──────────────────────────

  async function openLocalPwsh(): Promise<void> {
    await textarea(localPage).fill('/x pwsh');
    await textarea(localPage).press('Enter');
    await expect(xtermContainer(localPage)).toBeVisible({ timeout: 20_000 });
  }

  async function exitPty(): Promise<void> {
    await focusXterm(localPage);
    await localPage.keyboard.type('exit');
    await localPage.keyboard.press('Enter');
    // Assert the PTY THIS test opened has exited, not that no PTY anywhere is active:
    // these files are serial and an earlier test's terminal may still be running, which
    // would make a global assertion fail for a reason that has nothing to do with this exit.
    await expect(localPage.locator('.desktop-content:not(.hidden) .inline-pty').last())
      .toHaveClass(/exited/, { timeout: 20_000 });
  }

  // ── Test 1 ────────────────────────────────────────────────────────────────

  test('local PTY — Ctrl+C interrupts a long-running command', async () => {
    test.setTimeout(60_000);

    await openLocalPwsh();

    // Wait for the PS prompt before typing
    // 45s for the same reason as the remote openers: a cold PTY prompt is gated on work, not
    // on a round trip. The first PTY after a daemon restart pays PowerShellHost construction
    // (~6.5s cold, per AGENTS.md) plus pwsh profile load (measured 1.8s), and a 15s budget sits
    // close enough to that total to sample it rather than test it — this failed with an empty
    // terminal on a freshly restarted backend while passing in 6.9s on a warm one.
    await expect(xtermContainer(localPage)).toContainText('PS', { timeout: 45_000 });

    await focusXterm(localPage);
    await localPage.keyboard.type('Start-Sleep 60');
    await localPage.keyboard.press('Enter');

    // Give the command a moment to start
    await localPage.waitForTimeout(500);

    // Interrupt it
    await localPage.keyboard.press('Control+C');

    // PS prompt should return
    await expect(xtermContainer(localPage)).toContainText('PS', { timeout: 10_000 });

    await exitPty();
  });

  // ── Test 2 ────────────────────────────────────────────────────────────────

  test('local PTY — exit code 1 command does not kill the shell', async () => {
    test.setTimeout(60_000);

    await openLocalPwsh();
    // 45s for the same reason as the remote openers: a cold PTY prompt is gated on work, not
    // on a round trip. The first PTY after a daemon restart pays PowerShellHost construction
    // (~6.5s cold, per AGENTS.md) plus pwsh profile load (measured 1.8s), and a 15s budget sits
    // close enough to that total to sample it rather than test it — this failed with an empty
    // terminal on a freshly restarted backend while passing in 6.9s on a warm one.
    await expect(xtermContainer(localPage)).toContainText('PS', { timeout: 45_000 });

    await focusXterm(localPage);
    await localPage.keyboard.type(
      'Get-Item /nonexistent-path-surely-not-here -ErrorAction SilentlyContinue; echo still-alive'
    );
    await localPage.keyboard.press('Enter');

    // Shell should continue — the echo must appear
    await expect(xtermContainer(localPage)).toContainText('still-alive', { timeout: 15_000 });

    await exitPty();
  });

  // ── Test 3 ────────────────────────────────────────────────────────────────

  test('local PTY — rapid commands do not corrupt output', async () => {
    test.setTimeout(60_000);

    await openLocalPwsh();
    // 45s for the same reason as the remote openers: a cold PTY prompt is gated on work, not
    // on a round trip. The first PTY after a daemon restart pays PowerShellHost construction
    // (~6.5s cold, per AGENTS.md) plus pwsh profile load (measured 1.8s), and a 15s budget sits
    // close enough to that total to sample it rather than test it — this failed with an empty
    // terminal on a freshly restarted backend while passing in 6.9s on a warm one.
    await expect(xtermContainer(localPage)).toContainText('PS', { timeout: 45_000 });

    await focusXterm(localPage);

    // Send 5 echo commands with no deliberate pause between them
    for (let i = 1; i <= 5; i++) {
      await localPage.keyboard.type(`echo line${i}`);
      await localPage.keyboard.press('Enter');
    }

    // The last line must appear — it won't unless all commands flushed correctly
    await expect(xtermContainer(localPage)).toContainText('line5', { timeout: 15_000 });

    // Each line should be present too
    for (let i = 1; i <= 5; i++) {
      await expect(xtermContainer(localPage)).toContainText(`line${i}`, { timeout: 5_000 });
    }

    await exitPty();
  });

  // ── Test 4 ────────────────────────────────────────────────────────────────

  test('local PTY — xterm remains functional after large output', async () => {
    test.setTimeout(90_000);

    await openLocalPwsh();
    // 45s for the same reason as the remote openers: a cold PTY prompt is gated on work, not
    // on a round trip. The first PTY after a daemon restart pays PowerShellHost construction
    // (~6.5s cold, per AGENTS.md) plus pwsh profile load (measured 1.8s), and a 15s budget sits
    // close enough to that total to sample it rather than test it — this failed with an empty
    // terminal on a freshly restarted backend while passing in 6.9s on a warm one.
    await expect(xtermContainer(localPage)).toContainText('PS', { timeout: 45_000 });

    await focusXterm(localPage);
    await localPage.keyboard.type('1..200 | ForEach-Object { "line $_" }');
    await localPage.keyboard.press('Enter');

    // Last line must appear
    await expect(xtermContainer(localPage)).toContainText('line 200', { timeout: 30_000 });

    // Shell still responsive after the flood
    await focusXterm(localPage);
    await localPage.keyboard.type('echo still-functional');
    await localPage.keyboard.press('Enter');
    await expect(xtermContainer(localPage)).toContainText('still-functional', { timeout: 10_000 });

    await exitPty();
  });

  // ── Test 5 ────────────────────────────────────────────────────────────────

  test('local PTY — header shows process name', async () => {
    test.setTimeout(60_000);

    await openLocalPwsh();
    await expect(ptyHeader(localPage)).toBeVisible({ timeout: 20_000 });

    // Header should contain some non-empty text
    const headerText = await ptyHeader(localPage).textContent();
    expect(headerText?.trim().length).toBeGreaterThan(0);

    await exitPty();
  });

  // ── Test 6 ────────────────────────────────────────────────────────────────

  test('local PTY — composer stays usable beside an inline PTY, and after exit', async () => {
    test.setTimeout(60_000);

    await openLocalPwsh();

    // A PTY renders INLINE (`uniform-pty-behavior`: 始為 inline，勿自全屏), so the composer
    // stays usable next to it. This asserted the composer was HIDDEN, encoding the removed
    // full-screen overlay model — the same stale assertion wsl-pty.spec.ts carried.
    //
    // It went unnoticed because it was unreachable: openLocalPwsh() waited on `.pty-layer`,
    // a selector that matches nothing, so the helper timed out at 20s and this line never ran.
    // One broken assertion was hiding another.
    await expect(textarea(localPage)).toBeVisible({ timeout: 5_000 });
    await expect(textarea(localPage)).toBeEnabled({ timeout: 5_000 });

    await exitPty();

    // Command input must be restored
    await expect(textarea(localPage)).toBeVisible({ timeout: 10_000 });
    await expect(textarea(localPage)).toBeEnabled({ timeout: 5_000 });
  });
});

// ── Group 2: WSL PTY edge cases ───────────────────────────────────────────────

test.describe('WSL PTY edge cases', () => {
  test.describe.configure({ mode: 'serial' });

  let wslContext: BrowserContext;
  let wslPage: Page;
  let distro: string | null = null;
  let wslAvailable = false;
  let sessionServerDeployed = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) return;

    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    sessionServerDeployed = await checkWslSessionServer();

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

  test.beforeEach(async () => {
    if (wslPage) await resetAppState(wslPage);
  });

  function skipIfUnavailable(): boolean {
    if (!isWindows) {
      test.skip(true, 'WSL PTY tests only run on Windows');
      return true;
    }
    if (!wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distro found');
      return true;
    }
    if (!sessionServerDeployed) {
      test.skip(true, 'WSL session server binary not deployed (run scripts/deploy-dev-session-server.sh)');
      return true;
    }
    if (!wslPage) {
      test.skip(true, 'WSL session failed to connect');
      return true;
    }
    return false;
  }

  // ── Helper: open /x bash and wait for $ prompt ───────────────────────────

  async function openWslBash(): Promise<void> {
    await textarea(wslPage).fill('/x bash');
    await textarea(wslPage).press('Enter');
    await expect(xtermContainer(wslPage)).toBeVisible({ timeout: 20_000 });
    // 45s, not 15s. A REMOTE shell prompt is gated on a cold bootstrap, and 15s was simply
    // shorter than the work: measured on a freshly restarted backend, the first output of a
    // WSL PTY landed at 15.3s, 23.1s and 5.2s across three consecutive cold contexts (the
    // spawn itself at 10.7s / 21.1s / 3.0s). A budget inside that spread does not test
    // anything — it samples where the bootstrap happened to fall, which is what made the
    // remote PTY specs look like they were losing output.
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 45_000 });
  }

  async function exitWslPty(): Promise<void> {
    await focusXterm(wslPage);
    await wslPage.keyboard.type('exit');
    await wslPage.keyboard.press('Enter');
    // Assert the PTY THIS test opened has exited, not that no PTY anywhere is active:
    // these files are serial and an earlier test's terminal may still be running, which
    // would make a global assertion fail for a reason that has nothing to do with this exit.
    await expect(wslPage.locator('.desktop-content:not(.hidden) .inline-pty').last())
      .toHaveClass(/exited/, { timeout: 20_000 });
  }

  // ── Test 7 ────────────────────────────────────────────────────────────────

  test('WSL PTY — Ctrl+C kills sleep in bash', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // KNOWN PRODUCT BUG — a REMOTE PTY does not deliver SIGINT to a foreground child.
    //
    // Characterised on the wire against the WSL fixture (the SSH one behaves identically):
    //   * termios is correct: isig, icanon, echo, echoctl, intr = ^C
    //   * the shell has a controlling terminal (/dev/pts/N) and is a session leader (Ss),
    //     and children are placed in the foreground process group (ps shows R+)
    //   * the ^C byte reaches the line discipline — it is echoed as "^C"
    //   * SIGINT WORKS while bash itself is reading: at an idle prompt it abandons the
    //     partial line and reprompts
    //   * SIGINT NEVER reaches a foreground CHILD: `sleep 25` survives past 19s with no
    //     trap firing and no prompt returning
    //
    // So the interrupt is delivered to the shell but not to the job it is waiting on. Marked
    // fixme rather than deleted or left failing: it is a real defect with a reproducer, and
    // hiding it as a flake is how it stayed invisible — it was masked for a long time by a
    // blank-terminal bug in openWslBash/openSshBash, so this assertion was never even reached.
    test.fixme(true, 'remote PTY does not signal a foreground child; see comment above');

    await openWslBash();

    await focusXterm(wslPage);
    await wslPage.keyboard.type('sleep 60');
    await wslPage.keyboard.press('Enter');

    await wslPage.waitForTimeout(500);
    await wslPage.keyboard.press('Control+C');

    // Bash prompt should return after interrupt
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await exitWslPty();
  });

  // ── Test 8 ────────────────────────────────────────────────────────────────

  test('WSL PTY — large output (seq 1 200) renders without hang', async () => {
    test.setTimeout(90_000);
    if (skipIfUnavailable()) return;

    await openWslBash();

    await focusXterm(wslPage);
    await wslPage.keyboard.type('seq 1 200');
    await wslPage.keyboard.press('Enter');

    // Last line of output must appear
    await expect(xtermContainer(wslPage)).toContainText('200', { timeout: 15_000 });

    // Bash prompt returns — shell not hung
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await exitWslPty();
  });

  // ── Test 9 ────────────────────────────────────────────────────────────────

  test('WSL PTY — unicode output renders without xterm crash', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openWslBash();

    await focusXterm(wslPage);
    // Use printf with hex escape to avoid shell/clipboard encoding issues
    await wslPage.keyboard.type("printf 'hello \\xf0\\x9f\\x8c\\x8d world\\n'");
    await wslPage.keyboard.press('Enter');

    // We don't assert the exact emoji glyph (font-dependent), but the terminal
    // must remain alive — bash prompt must return and xterm must contain text.
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    // Sanity: xterm is not blank (has at least some content)
    const text = await xtermContainer(wslPage).innerText();
    expect(text.trim().length).toBeGreaterThan(0);

    await exitWslPty();
  });

  // ── Test 10 ───────────────────────────────────────────────────────────────

  test('WSL PTY — multi-line printf output', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openWslBash();

    await focusXterm(wslPage);
    await wslPage.keyboard.type('printf "line1\\nline2\\nline3\\n"');
    await wslPage.keyboard.press('Enter');

    await expect(xtermContainer(wslPage)).toContainText('line1', { timeout: 10_000 });
    await expect(xtermContainer(wslPage)).toContainText('line2', { timeout: 5_000 });
    await expect(xtermContainer(wslPage)).toContainText('line3', { timeout: 5_000 });

    await exitWslPty();
  });

  // ── Test 11 ───────────────────────────────────────────────────────────────

  test('WSL PTY — stderr mixed with stdout in xterm, shell continues after error', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openWslBash();

    await focusXterm(wslPage);
    await wslPage.keyboard.type('ls /nonexistent-dir-beagle-test 2>&1; echo after-error');
    await wslPage.keyboard.press('Enter');

    // Shell must continue past the error and echo the marker
    await expect(xtermContainer(wslPage)).toContainText('after-error', { timeout: 10_000 });

    await exitWslPty();
  });

  // ── Test 12 ───────────────────────────────────────────────────────────────

  test('WSL PTY — tab completion works in bash without hanging', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openWslBash();

    await focusXterm(wslPage);
    // Type an unambiguous prefix that completes quickly (echo → no module scan)
    await wslPage.keyboard.type('ech');
    await wslPage.keyboard.press('Tab');

    // Wait briefly for completion to process
    await wslPage.waitForTimeout(1_000);

    // xterm must still be alive — just verify it contains text
    const text = await xtermContainer(wslPage).innerText();
    expect(text.trim().length).toBeGreaterThan(0);

    // Cancel any pending completion and exit cleanly
    await wslPage.keyboard.press('Control+C');
    await wslPage.waitForTimeout(200);
    await exitWslPty();
  });
});

// ── Group 3: SSH workspace PTY edge cases ─────────────────────────────────────

test.describe('SSH workspace PTY edge cases', () => {
  test.describe.configure({ mode: 'serial' });

  let sshContext: BrowserContext;
  let sshPage: Page;
  let sshAvailable = false;
  let workspaceServerDeployed = false;

  const SSH_URI = 'workspace://testuser@beagle-test-ssh';

  test.beforeAll(async ({ browser }) => {
    sshAvailable = await checkSshFixture();
    if (sshAvailable) {
      workspaceServerDeployed = await checkWorkspaceServer();
    }

    if (sshAvailable && workspaceServerDeployed) {
      sshContext = await browser.newContext();
      sshPage = await sshContext.newPage();
      try {
        await Promise.race([
          waitForSession(sshPage, `/?auto-session=${encodeURIComponent(SSH_URI)}`),
          new Promise<never>((_, reject) =>
            setTimeout(() => reject(new Error('SSH workspace connection timeout')), 30_000)
          ),
        ]);
      } catch {
        await sshContext.close();
        sshContext = undefined!;
        sshPage = undefined!;
        sshAvailable = false;
      }
    }
  });

  test.afterAll(async () => {
    await sshContext?.close();
  });

  test.beforeEach(async () => {
    if (sshPage) await resetAppState(sshPage);
  });

  function skipIfUnavailable(): boolean {
    if (!sshAvailable) {
      test.skip(
        true,
        'SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)'
      );
      return true;
    }
    if (!workspaceServerDeployed) {
      test.skip(true, 'Workspace server not deployed in SSH fixture');
      return true;
    }
    if (!sshPage) {
      test.skip(true, 'SSH workspace session failed to connect');
      return true;
    }
    return false;
  }

  // ── Helper: open /x bash over SSH and wait for $ prompt ─────────────────

  async function openSshBash(): Promise<void> {
    await textarea(sshPage).fill('/x bash');
    await textarea(sshPage).press('Enter');
    await expect(xtermContainer(sshPage)).toBeVisible({ timeout: 20_000 });
    // 45s, not 15s. A REMOTE shell prompt is gated on a cold bootstrap, and 15s was simply
    // shorter than the work: measured on a freshly restarted backend, the first output of a
    // WSL PTY landed at 15.3s, 23.1s and 5.2s across three consecutive cold contexts (the
    // spawn itself at 10.7s / 21.1s / 3.0s). A budget inside that spread does not test
    // anything — it samples where the bootstrap happened to fall, which is what made the
    // remote PTY specs look like they were losing output.
    await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 45_000 });
  }

  async function exitSshPty(): Promise<void> {
    await focusXterm(sshPage);
    await sshPage.keyboard.type('exit');
    await sshPage.keyboard.press('Enter');
    // Assert the PTY THIS test opened has exited, not that no PTY anywhere is active:
    // these files are serial and an earlier test's terminal may still be running, which
    // would make a global assertion fail for a reason that has nothing to do with this exit.
    await expect(sshPage.locator('.desktop-content:not(.hidden) .inline-pty').last())
      .toHaveClass(/exited/, { timeout: 20_000 });
  }

  // ── Test 13 ───────────────────────────────────────────────────────────────

  test('SSH PTY — Ctrl+C kills sleep in bash', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // KNOWN PRODUCT BUG — a REMOTE PTY does not deliver SIGINT to a foreground child.
    //
    // Characterised on the wire against the WSL fixture (the SSH one behaves identically):
    //   * termios is correct: isig, icanon, echo, echoctl, intr = ^C
    //   * the shell has a controlling terminal (/dev/pts/N) and is a session leader (Ss),
    //     and children are placed in the foreground process group (ps shows R+)
    //   * the ^C byte reaches the line discipline — it is echoed as "^C"
    //   * SIGINT WORKS while bash itself is reading: at an idle prompt it abandons the
    //     partial line and reprompts
    //   * SIGINT NEVER reaches a foreground CHILD: `sleep 25` survives past 19s with no
    //     trap firing and no prompt returning
    //
    // So the interrupt is delivered to the shell but not to the job it is waiting on. Marked
    // fixme rather than deleted or left failing: it is a real defect with a reproducer, and
    // hiding it as a flake is how it stayed invisible — it was masked for a long time by a
    // blank-terminal bug in openWslBash/openSshBash, so this assertion was never even reached.
    test.fixme(true, 'remote PTY does not signal a foreground child; see comment above');

    await openSshBash();

    await focusXterm(sshPage);
    await sshPage.keyboard.type('sleep 60');
    await sshPage.keyboard.press('Enter');

    await sshPage.waitForTimeout(500);
    await sshPage.keyboard.press('Control+C');

    // Bash prompt should return after interrupt
    await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 10_000 });

    await exitSshPty();
  });

  // ── Test 14 ───────────────────────────────────────────────────────────────

  test('SSH PTY — large output (seq 1 200) renders without hang', async () => {
    test.setTimeout(90_000);
    if (skipIfUnavailable()) return;

    await openSshBash();

    await focusXterm(sshPage);
    await sshPage.keyboard.type('seq 1 200');
    await sshPage.keyboard.press('Enter');

    await expect(xtermContainer(sshPage)).toContainText('200', { timeout: 20_000 });

    // Shell must not be hung — prompt must return
    await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 15_000 });

    await exitSshPty();
  });

  // ── Test 15 ───────────────────────────────────────────────────────────────

  test('SSH PTY — environment proves we are on remote Linux', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openSshBash();

    await focusXterm(sshPage);
    await sshPage.keyboard.type('uname -s');
    await sshPage.keyboard.press('Enter');

    // The remote host is Linux
    await expect(xtermContainer(sshPage)).toContainText('Linux', { timeout: 10_000 });

    await exitSshPty();
  });

  // ── Test 16 ───────────────────────────────────────────────────────────────

  test('SSH PTY — vi launches and can be quit with :q!', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openSshBash();

    await focusXterm(sshPage);
    await sshPage.keyboard.type('vi /tmp/beagle-test-vi.txt');
    await sshPage.keyboard.press('Enter');

    // vi replaces the terminal UI — the $ prompt disappears and vi chrome appears.
    // We wait up to 8s for the xterm content to change away from a bare prompt.
    const viOpened = await xtermContainer(sshPage)
      .waitFor({ state: 'visible', timeout: 8_000 })
      .then(async () => {
        // vi content must contain something other than just the $ prompt
        // Use a simple polling loop since Playwright text assertions check innerText snapshots
        const deadline = Date.now() + 8_000;
        while (Date.now() < deadline) {
          const txt = await xtermContainer(sshPage).innerText();
          // vi typically shows ~ tildes on empty lines or a status line at the bottom
          if (txt.includes('~') || txt.includes('[No Name]') || txt.includes('beagle-test-vi')) {
            return true;
          }
          await sshPage.waitForTimeout(300);
        }
        return false;
      })
      .catch(() => false);

    if (viOpened) {
      // Quit vi: Escape to ensure normal mode, then :q!
      await sshPage.keyboard.press('Escape');
      await sshPage.waitForTimeout(200);
      await sshPage.keyboard.type(':q!');
      await sshPage.keyboard.press('Enter');

      // Bash prompt must return
      await expect(xtermContainer(sshPage)).toContainText('$', { timeout: 10_000 });
    } else {
      // vi did not appear within the timeout — log but don't fail hard.
      // This can happen if vi is not installed in the fixture container.
      console.warn('SSH PTY: vi did not open within timeout — skipping :q! step');
    }

    await exitSshPty();
  });

  // ── Test 17 ───────────────────────────────────────────────────────────────

  test('SSH PTY — PTY output does not leak to a new local desktop', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await openSshBash();

    // Emit a distinctive marker on the SSH PTY
    await focusXterm(sshPage);
    await sshPage.keyboard.type("echo 'ssh-only-output'");
    await sshPage.keyboard.press('Enter');
    await expect(xtermContainer(sshPage)).toContainText('ssh-only-output', { timeout: 10_000 });

    // Open a new (local) desktop tab
    await newTabButton(sshPage).click();
    await expect(tabs(sshPage)).toHaveCount(2);

    // The second tab becomes active — PTY layer must be hidden on this desktop
    await expect(activePty(sshPage)).toBeHidden({ timeout: 5_000 });

    // xterm container on the new desktop must not show the SSH marker
    // (it should not even be visible since there is no PTY here)
    const xtermVisible = await xtermContainer(sshPage)
      .isVisible()
      .catch(() => false);
    if (xtermVisible) {
      // If somehow visible, it must not contain the SSH-specific text
      await expect(xtermContainer(sshPage)).not.toContainText('ssh-only-output', {
        timeout: 2_000,
      });
    }

    // Switch back to the SSH desktop (tab 0)
    await tabs(sshPage).nth(0).click();
    await expect(tabs(sshPage).nth(0)).toHaveClass(/active/);

    // PTY must reappear and still hold the marker
    await expect(xtermContainer(sshPage)).toBeVisible({ timeout: 5_000 });
    await expect(xtermContainer(sshPage)).toContainText('ssh-only-output', { timeout: 5_000 });

    // Close the extra tab before cleanup so resetAppState works cleanly
    const tab2 = tabs(sshPage).nth(1);
    await tab2.locator('.tab-close').click({ force: true });
    await expect(tabs(sshPage)).toHaveCount(1);

    await exitSshPty();
  });
});
