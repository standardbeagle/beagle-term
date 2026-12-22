// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  resetAppState,
  textarea,
  closeAllSessions,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  destructiveWslAllowed,
  DESTRUCTIVE_WSL_SKIP_REASON,
  xtermContainer,
  activePty,
  ptyHeader,
  focusXterm,
  clickNewDesktop,
  tabs,
  isWindows,
} from '../fixtures';

/**
 * Comprehensive WSL PTY/xterm lifecycle tests.
 *
 * Covers: xterm overlay open/close, bash interactions, environment checks,
 * Ctrl+C interrupt, shell state persistence, desktop switch resilience,
 * stderr rendering, long output, and daemon restart recovery.
 *
 * Prerequisite: WSL must be installed with pwsh, and the session server must
 * be deployed (scripts/deploy-dev-session-server.sh).
 */

// All tests run serially — they share a single WSL context and a live bash PTY.
test.describe.configure({ mode: 'serial' });

test.describe('WSL PTY xterm lifecycle', () => {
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

  function skipIfUnavailable(): boolean {
    if (!isWindows) {
      test.skip(true, 'WSL PTY tests only run on Windows');
      return true;
    }
    if (!wslAvailable || !distro) {
      test.skip(true, 'WSL not available or no distro with pwsh installed');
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

  /** Run a shell command inside WSL and return trimmed stdout. */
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
   * Open a /x bash PTY on the WSL page and wait for the xterm overlay and the
   * bash prompt to appear. Returns after the '$' prompt is visible.
   */
  async function openBashPty(p: Page): Promise<void> {
    await textarea(p).fill('/x bash');
    await textarea(p).press('Enter');
    await expect(xtermContainer(p)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(p)).toBeVisible({ timeout: 10_000 });
    // Wait for the bash prompt — use toContainText (innerText), not textContent
    // which includes xterm's injected CSS.
    // 45s, not 15s. A REMOTE shell prompt is gated on a cold bootstrap, and 15s was simply
    // shorter than the work: measured on a freshly restarted backend, the first output of a
    // WSL PTY landed at 15.3s, 23.1s and 5.2s across three consecutive cold contexts (the
    // spawn itself at 10.7s / 21.1s / 3.0s). A budget inside that spread does not test
    // anything — it samples where the bootstrap happened to fall, which is what made the
    // remote PTY specs look like they were losing output.
    await expect(xtermContainer(p)).toContainText('$', { timeout: 45_000 });
  }

  /** Focus xterm and type a command, pressing Enter afterward. */
  async function xtermType(p: Page, text: string): Promise<void> {
    await focusXterm(p);
    await p.keyboard.type(text);
    await p.keyboard.press('Enter');
  }

  /** Exit the PTY and wait for the overlay to disappear. */
  async function exitPty(p: Page): Promise<void> {
    await focusXterm(p);
    await p.keyboard.type('exit\n');
    // Assert the PTY THIS test opened has exited, not that no PTY anywhere is active:
    // these files are serial and an earlier test's terminal may still be running, which
    // would make a global assertion fail for a reason that has nothing to do with this exit.
    await expect(p.locator('.desktop-content:not(.hidden) .inline-pty').last())
      .toHaveClass(/exited/, { timeout: 20_000 });
    await expect(textarea(p)).toBeEnabled({ timeout: 10_000 });
  }

  // ── Test 1 ────────────────────────────────────────────────────────────────────

  test('/x bash opens xterm overlay and shows bash prompt', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);

    // A PTY renders INLINE (`uniform-pty-behavior`: 始為 inline，勿自全屏), so the composer
    // stays usable beside it — you can keep running commands while a shell is open. This
    // previously asserted the composer was HIDDEN, which encoded the removed full-screen
    // overlay model and is why it failed once /x stopped taking over the desktop.
    await expect(textarea(wslPage)).toBeVisible();
    await expect(textarea(wslPage)).toBeEnabled();

    await exitPty(wslPage);
  });

  // ── Test 1b ───────────────────────────────────────────────────────────────────

  test('a bare `bash` (no /x) opens a terminal running the host\'s bash', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    // ps-bash shadows `bash` with a nested, non-interactive transpile, so this line used to run
    // in the session and fail: "bash: ps-bash executable not found". An interactive shell is a
    // request for a terminal and gets the host's real one.
    await textarea(wslPage).fill('bash');
    await textarea(wslPage).press('Enter');
    await expect(xtermContainer(wslPage)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 45_000 });
    // A marker only the real shell computes: proves it is bash on the host, not the session.
    await xtermType(wslPage, 'echo "bare-bash-$((6*7))-$(uname -s)"');
    await expect(xtermContainer(wslPage)).toContainText('bare-bash-42-Linux', { timeout: 10_000 });
    await expect(wslPage.getByText('ps-bash executable not found')).toHaveCount(0);

    await exitPty(wslPage);
  });

  // ── Test 2 ────────────────────────────────────────────────────────────────────

  test('/x bash — echo command produces output in xterm', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);
    await xtermType(wslPage, 'echo wsl-pty-echo-marker');
    await expect(xtermContainer(wslPage)).toContainText('wsl-pty-echo-marker', {
      timeout: 10_000,
    });

    await exitPty(wslPage);
  });

  // ── Test 3 ────────────────────────────────────────────────────────────────────

  test('/x bash — environment is WSL Linux (uname returns Linux)', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);
    await xtermType(wslPage, 'uname -s');
    await expect(xtermContainer(wslPage)).toContainText('Linux', { timeout: 10_000 });

    await exitPty(wslPage);
  });

  // ── Test 4 ────────────────────────────────────────────────────────────────────

  test('/x bash — Ctrl+C interrupts a running sleep command', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    // Ctrl+C in a REMOTE terminal was broken for a long time, and not for the reason it looked
    // like. The daemon is started as a background job, so it inherited SIG_IGN for SIGINT — and
    // an ignored disposition survives exec, unlike a handler. Every PTY child inherited it, so
    // `sleep` ignored the signal while bash (which re-enables SIGINT for itself) still reacted
    // at an idle prompt. NativeSignals.ClearInheritedSignalIgnores now clears it at startup.
    await resetAppState(wslPage);

    await openBashPty(wslPage);
    // Start a long-running sleep — this should block the prompt.
    await xtermType(wslPage, 'sleep 60');
    await wslPage.waitForTimeout(500);

    // Ctrl+C should interrupt it and return the prompt.
    await focusXterm(wslPage);
    await wslPage.keyboard.press('Control+C');
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await exitPty(wslPage);
  });

  // ── Test 5 ────────────────────────────────────────────────────────────────────

  test('/x bash — output of pwd is a Linux path', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);
    await xtermType(wslPage, 'pwd');
    // A Linux path starts with '/'. Assert it does NOT look like a Windows path.
    await expect(xtermContainer(wslPage)).toContainText('/', { timeout: 10_000 });

    // Verify it's not a Windows-style path by checking for the absence of a drive
    // letter pattern. We can't do negative assertions directly with toContainText,
    // so read innerText and assert programmatically.
    const termText = await xtermContainer(wslPage).innerText();
    expect(termText).not.toMatch(/[A-Za-z]:\\/);

    await exitPty(wslPage);
  });

  // ── Test 6 ────────────────────────────────────────────────────────────────────

  test('/x bash — special chars and ANSI color output', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);

    // Tab character in printf — both words should appear.
    await xtermType(wslPage, 'printf "hello\\tworld\\n"');
    await expect(xtermContainer(wslPage)).toContainText('hello', { timeout: 10_000 });
    await expect(xtermContainer(wslPage)).toContainText('world', { timeout: 5_000 });

    // ANSI colored ls — just verify no crash; wait for the next prompt.
    await xtermType(wslPage, 'ls --color=always /etc 2>/dev/null | head -5');
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await exitPty(wslPage);
  });

  // ── Test 7 ────────────────────────────────────────────────────────────────────

  test('/x bash — sequential commands preserve shell state (env var)', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);

    // Set an env var, then echo it — state must persist across commands.
    await xtermType(wslPage, 'export BEAGLE_TEST_VAR=wsl-state-persists');
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await xtermType(wslPage, 'echo $BEAGLE_TEST_VAR');
    await expect(xtermContainer(wslPage)).toContainText('wsl-state-persists', {
      timeout: 10_000,
    });

    await exitPty(wslPage);
  });

  // ── Test 8 ────────────────────────────────────────────────────────────────────

  test('/x bash — cwd change persists within PTY session', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);

    await xtermType(wslPage, 'cd /tmp');
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await xtermType(wslPage, 'pwd');
    await expect(xtermContainer(wslPage)).toContainText('/tmp', { timeout: 10_000 });

    await exitPty(wslPage);
  });

  // ── Test 9 ────────────────────────────────────────────────────────────────────

  test('/x bash — PTY survives desktop switch and back', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);
    await xtermType(wslPage, 'echo before-switch');
    await expect(xtermContainer(wslPage)).toContainText('before-switch', {
      timeout: 10_000,
    });

    // Create a new desktop tab — PTY should hide on the new (empty) desktop.
    await clickNewDesktop(wslPage);
    await expect(tabs(wslPage)).toHaveCount(2);
    await tabs(wslPage).nth(1).click();
    await wslPage.waitForTimeout(1_000);
    await expect(activePty(wslPage)).toBeHidden({ timeout: 5_000 });

    // Switch back to Desktop 1 — PTY and its content must reappear.
    await tabs(wslPage).nth(0).click();
    await expect(xtermContainer(wslPage)).toBeVisible({ timeout: 5_000 });
    await expect(xtermContainer(wslPage)).toContainText('before-switch', {
      timeout: 5_000,
    });

    // Close the extra tab before exiting so resetAppState doesn't have to.
    await tabs(wslPage).nth(1).locator('.tab-close').click({ force: true });
    await expect(tabs(wslPage)).toHaveCount(1);

    await exitPty(wslPage);
  });

  // ── Test 10 ───────────────────────────────────────────────────────────────────

  test('/x bash — stderr output appears in xterm', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);
    await xtermType(wslPage, 'ls /nonexistent-path-that-does-not-exist 2>&1');
    // bash writes something like "No such file or directory" or "cannot access"
    await expect(xtermContainer(wslPage)).toContainText(/[Nn]o such file|cannot access/, {
      timeout: 10_000,
    });

    await exitPty(wslPage);
  });

  // ── Test 11 ───────────────────────────────────────────────────────────────────

  test('/x bash — long output renders without hang', async () => {
    test.setTimeout(60_000);
    if (skipIfUnavailable()) return;

    await resetAppState(wslPage);

    await openBashPty(wslPage);
    await xtermType(wslPage, 'seq 1 100');
    // The last line of the sequence must appear within a reasonable timeout.
    await expect(xtermContainer(wslPage)).toContainText('100', { timeout: 10_000 });
    // And the prompt must return (command finished).
    await expect(xtermContainer(wslPage)).toContainText('$', { timeout: 10_000 });

    await exitPty(wslPage);
  });

  // ── Test 12 ───────────────────────────────────────────────────────────────────

  test('/x bash — PTY works after daemon restart (fresh bootstrap)', { tag: '@destructive' }, async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;
    test.skip(!destructiveWslAllowed(), DESTRUCTIVE_WSL_SKIP_REASON);

    // Kill the session server daemon to force a full re-bootstrap on the next connect.
    await wslExec('pkill -f BeagleTerm.SessionServer 2>/dev/null || true');
    await wslPage.waitForTimeout(500);

    // Drop all backend sessions so the next navigation triggers a fresh bootstrap.
    await closeAllSessions();

    // Open a brand-new browser context — no cached state.
    const freshContext = await wslPage.context().browser()!.newContext();
    const freshPage = await freshContext.newPage();
    try {
      // waitForSession exercises the full bootstrap path:
      //   1. Backend detects the daemon is dead → redeploys + restarts it.
      //   2. sm:connect RPC succeeds.
      //   3. Frontend textarea becomes "Enter command" ready.
      await waitForSession(
        freshPage,
        `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`
      );

      // Open /x bash and verify the PTY is fully functional post-restart.
      await openBashPty(freshPage);
      await xtermType(freshPage, 'echo daemon-restart-pty-ok');
      await expect(xtermContainer(freshPage)).toContainText('daemon-restart-pty-ok', {
        timeout: 10_000,
      });

      await focusXterm(freshPage);
      await freshPage.keyboard.type('exit\n');
      await expect(activePty(freshPage)).toBeHidden({ timeout: 20_000 });
      await expect(textarea(freshPage)).toBeEnabled({ timeout: 10_000 });
    } finally {
      await freshContext.close();
    }
  });
});
