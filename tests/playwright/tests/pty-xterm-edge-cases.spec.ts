// e2e: windows: drives WSL
/**
 * PTY edge cases in the real xterm, on three transports: local pwsh, WSL bash, SSH bash.
 *
 * Dense by design: opening a PTY is the expensive part (a cold remote prompt is gated on a
 * bootstrap, budgeted at 45s), so each transport opens ONE and walks every scenario in it. Checks
 * that do not gate the next step are `expect.soft`; what a later step depends on (the sleep
 * running before Ctrl+C, the prompt back before typing) stays a hard wait.
 *
 * Markers are COMPUTED (`$((40+2))` -> `42`): the typed command line is echoed back by the
 * terminal, so a marker that is spelled out in the command passes without the command running.
 *
 * Order matters: the terminal is a viewport, so anything that must be read back comes BEFORE the
 * 200-line flood scrolls it away.
 */
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  waitForSession,
  resetAppState,
  closeAllSessions,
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
  clickNewDesktop,
  tabs,
  isWindows,
  readXtermContent,
} from '../fixtures';

/** Type a line into the focused terminal. */
async function send(page: Page, line: string): Promise<void> {
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** Type a line, then check (softly) that the terminal shows `marker`. */
async function sendExpect(
  page: Page,
  line: string,
  marker: string | RegExp,
  label: string,
  timeout = 10_000
): Promise<void> {
  await send(page, line);
  await expect.soft(xtermContainer(page), label).toContainText(marker, { timeout });
}

/**
 * Assert the PTY THIS test opened has exited, not that no PTY anywhere is active: an earlier
 * terminal may still be running.
 */
async function exitPty(page: Page): Promise<void> {
  await focusXterm(page);
  await send(page, 'exit');
  await expect(page.locator('.desktop-content:not(.hidden) .inline-pty').last())
    .toHaveClass(/exited/, { timeout: 20_000 });
}

async function openPty(page: Page, command: string, promptText: string): Promise<void> {
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  // 45s: a cold PTY prompt is gated on work, not on a round trip. The first PTY after a daemon
  // restart pays PowerShellHost construction (~6.5s cold) plus profile load; a REMOTE one pays a
  // bootstrap (first output measured at 15.3s, 23.1s and 5.2s across three cold contexts). A
  // budget inside that spread samples where the work happened to fall rather than testing.
  await expect(xtermContainer(page)).toContainText(promptText, { timeout: 45_000 });
  await focusXterm(page);
}

// ── Group 1: local pwsh ────────────────────────────────────────────────────────

test.describe('Local PTY edge cases', () => {
  let localContext: BrowserContext;
  let localPage: Page;

  test.beforeAll(async ({ browser }) => {
    // A fresh page restores every desktop the E2E daemons still hold, and resetAppState keeps
    // the FIRST of them. An earlier spec's leftover (pty-draw-once's SSH desktop, with its
    // never-ending fake still drawing in a hidden tile) then became this page's Desktop 1, and
    // `xtermContainer` matched that tile beside the one opened here. Start from none.
    await closeAllSessions();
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

  test('local pwsh: header, composer, rapid input, errors, flood, Ctrl+C, exit', async () => {
    test.setTimeout(120_000);
    const page = localPage;

    await openPty(page, '/x pwsh -NoProfile', 'PS');

    // A PTY renders INLINE (`uniform-pty-behavior`), so the composer stays usable beside it.
    await expect.soft(ptyHeader(page), 'PTY header visible').toBeVisible({ timeout: 20_000 });
    expect.soft(((await ptyHeader(page).textContent()) ?? '').trim().length, 'PTY header has a name').toBeGreaterThan(0);
    await expect.soft(textarea(page), 'composer visible beside the PTY').toBeVisible({ timeout: 5_000 });
    await expect.soft(textarea(page), 'composer enabled beside the PTY').toBeEnabled({ timeout: 5_000 });

    // A failing command does not kill the shell.
    await sendExpect(
      page,
      'Get-Item /nonexistent-path-surely-not-here -ErrorAction SilentlyContinue; Write-Output "alive-$(40+2)"',
      'alive-42',
      'shell continues after a failing command'
    );

    // Rapid input: five lines with no deliberate pause must all be processed, in order.
    for (let i = 1; i <= 5; i++) await send(page, `Write-Output "rapid${i}-$(${i}*10)"`);
    for (let i = 1; i <= 5; i++) {
      await expect.soft(xtermContainer(page), `rapid command ${i} ran`).toContainText(`rapid${i}-${i * 10}`, { timeout: 15_000 });
    }

    // Ctrl+C interrupts a long-running command. The first marker proves the sleep is RUNNING
    // before the interrupt; the prompt count proves pwsh came back (it discards console input
    // that arrives while it is still handling the interrupt, so wait for the prompt).
    await send(page, 'Write-Output "sleeping-$(40+2)"; Start-Sleep 60');
    await expect(xtermContainer(page)).toContainText('sleeping-42', { timeout: 10_000 });
    const prompts = async () => ((await readXtermContent(page)).match(/^(?:\([^)\n]*\) )?PS .*>/gm) ?? []).length;
    const promptsBefore = await prompts();
    await page.keyboard.press('Control+C');
    await expect
      .poll(prompts, { timeout: 10_000, message: 'Ctrl+C did not return pwsh to its prompt' })
      .toBeGreaterThan(promptsBefore);
    await sendExpect(page, 'Write-Output "after-ctrl-c-$(40+2)"', 'after-ctrl-c-42', 'commands run after Ctrl+C');

    // Large output last: it scrolls everything above out of the viewport.
    await send(page, '1..200 | ForEach-Object { "flood $_" }');
    await expect.soft(xtermContainer(page), 'last line of a 200-line flood').toContainText('flood 200', { timeout: 30_000 });
    await focusXterm(page);
    await sendExpect(page, 'Write-Output "after-flood-$(40+2)"', 'after-flood-42', 'responsive after the flood');

    await exitPty(page);
    await expect.soft(textarea(page), 'composer visible after exit').toBeVisible({ timeout: 10_000 });
    await expect.soft(textarea(page), 'composer enabled after exit').toBeEnabled({ timeout: 5_000 });
  });
});

// ── Group 2: WSL bash ──────────────────────────────────────────────────────────

test.describe('WSL PTY edge cases', () => {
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
      // Start from no desktops: see the local group. Here it is also the previous group's.
      await closeAllSessions();
      wslContext = await browser.newContext();
      wslPage = await wslContext.newPage();
      try {
        await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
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

  test('WSL bash: completion, stderr, printf, unicode, Ctrl+C, flood, exit', async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;
    const page = wslPage;

    await openPty(page, '/x bash', '$');

    // Tab completion: `ech` alone is not a command, so only a Tab that completed it to `echo `
    // gets the computed marker printed — a shell that hung on the completion prints nothing.
    await page.keyboard.type('ech');
    await page.keyboard.press('Tab');
    await sendExpect(page, ' "tab-$((40+2))"', 'tab-42', 'Tab completed `ech` to a runnable command');

    // stderr merged into stdout, and the shell continues past the error.
    await sendExpect(page, 'ls /nonexistent-dir-beagle-test 2>&1; echo "after-error-$((40+2))"', 'after-error-42', 'shell continues past an error');
    await expect.soft(xtermContainer(page), 'stderr reached the terminal').toContainText('No such file', { timeout: 5_000 });

    // Multi-line output: the %s conversions only appear in the OUTPUT, not in the typed line.
    await send(page, 'printf "row-%s\\n" $((1+0)) $((1+1)) $((1+2))');
    for (const n of [1, 2, 3]) {
      await expect.soft(xtermContainer(page), `printf row ${n}`).toContainText(`row-${n}`, { timeout: 10_000 });
    }

    // Unicode: the glyph is font-dependent, so assert the terminal stays alive and non-blank.
    await sendExpect(page, "printf 'hello \\xf0\\x9f\\x8c\\x8d world\\n'; echo \"uni-$((40+2))\"", 'uni-42', 'terminal alive after unicode output');
    expect.soft((await xtermContainer(page).innerText()).trim().length, 'xterm not blank').toBeGreaterThan(0);

    // Ctrl+C in a REMOTE terminal was broken for a long time: the daemon is a background job, so
    // it inherited SIG_IGN for SIGINT, which survives exec. NativeSignals.ClearInheritedSignalIgnores
    // clears it at startup. The first marker proves the sleep is running before the interrupt.
    await send(page, 'echo "sleeping-$((40+2))"; sleep 60');
    await expect(xtermContainer(page)).toContainText('sleeping-42', { timeout: 10_000 });
    await page.keyboard.press('Control+C');
    await sendExpect(page, 'echo "after-ctrl-c-$((40+2))"', 'after-ctrl-c-42', 'sleep was interrupted');

    // Large output last. The marker proves the prompt came back (shell not hung).
    await sendExpect(page, 'seq 1 200; echo "seq-done-$((40+2))"', 'seq-done-42', 'shell returns after 200 lines', 20_000);
    await expect.soft(xtermContainer(page), 'tail of the flood rendered').toContainText('199', { timeout: 5_000 });

    await exitPty(page);
  });
});

// ── Group 3: SSH bash ──────────────────────────────────────────────────────────

test.describe('SSH workspace PTY edge cases', () => {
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
      // Start from no desktops: see the local group.
      await closeAllSessions();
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
      test.skip(true, 'SSH fixture not running (cd tests/playwright/fixtures/ssh && ./setup.sh)');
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

  test('SSH bash: remote Linux, Ctrl+C, no leak to another desktop, vi, flood, exit', async () => {
    test.setTimeout(120_000);
    if (skipIfUnavailable()) return;
    const page = sshPage;

    await openPty(page, '/x bash', '$');

    await sendExpect(page, 'uname -s', 'Linux', 'the remote host is Linux');

    // Ctrl+C reaches the foreground process (see the WSL case for the SIGINT history).
    await send(page, 'echo "sleeping-$((40+2))"; sleep 60');
    await expect(xtermContainer(page)).toContainText('sleeping-42', { timeout: 10_000 });
    await page.keyboard.press('Control+C');
    await sendExpect(page, 'echo "after-ctrl-c-$((40+2))"', 'after-ctrl-c-42', 'sleep was interrupted');

    // PTY output does not leak to a new local desktop, and survives switching away and back.
    await sendExpect(page, 'echo "ssh-only-$((40+2))"', 'ssh-only-42', 'marker printed on the SSH PTY');
    await clickNewDesktop(page);
    await expect(tabs(page)).toHaveCount(2);
    await expect.soft(activePty(page), 'no PTY on the new desktop').toBeHidden({ timeout: 5_000 });
    if (await xtermContainer(page).isVisible().catch(() => false)) {
      await expect.soft(xtermContainer(page), 'marker leaked to the new desktop').not.toContainText('ssh-only-42', { timeout: 2_000 });
    }
    await tabs(page).nth(0).click();
    await expect(tabs(page).nth(0)).toHaveClass(/active/);
    await expect.soft(xtermContainer(page), 'PTY reappears').toBeVisible({ timeout: 5_000 });
    await expect.soft(xtermContainer(page), 'PTY still holds the marker').toContainText('ssh-only-42', { timeout: 5_000 });
    // Close the extra tab so the terminal below is the only one.
    await tabs(page).nth(1).locator('.tab-close').click({ force: true });
    await expect(tabs(page)).toHaveCount(1);
    await focusXterm(page);

    // vi takes over the screen and :q! gives it back. vi may be absent from the fixture image,
    // which is recorded as an annotation rather than failing the whole PTY walk.
    // Probe first: the old "vi opened" test looked for `~`, which the bash prompt itself contains
    // (`testuser@host:~$`), so it passed when vi was missing and then typed `:q!` at the prompt.
    await send(page, 'command -v vi >/dev/null && echo "has-$((40+2))" || echo "no-$((40+2))"');
    await expect(xtermContainer(page)).toContainText(/has-42|no-42/, { timeout: 10_000 });
    if ((await xtermContainer(page).innerText()).includes('has-42')) {
      await send(page, 'vi /tmp/beagle-test-vi.txt');
      // Past the prompt: vi's empty buffer is a column of `~` and its status line names the file.
      await expect.soft(xtermContainer(page), 'vi took over the screen').toContainText('beagle-test-vi.txt', { timeout: 8_000 });
      await page.keyboard.press('Escape');
      // KEPT: vi holds a lone ESC for its escape-sequence timeout, and a ':' inside that window
      // reads as Alt+':'.
      await page.waitForTimeout(200);
      await send(page, ':q!');
      await sendExpect(page, 'echo "vi-back-$((40+2))"', 'vi-back-42', 'bash prompt returns after :q!');
    } else {
      // Visible in the report; not a silent pass. The fixture image has no vi, so this branch is
      // the one that runs today.
      test.info().annotations.push({ type: 'not-covered', description: 'vi is not installed in the SSH fixture; full-screen program step not run' });
    }

    // Large output last.
    await sendExpect(page, 'seq 1 200; echo "seq-done-$((40+2))"', 'seq-done-42', 'shell returns after 200 lines', 20_000);
    await expect.soft(xtermContainer(page), 'tail of the flood rendered').toContainText('199', { timeout: 5_000 });

    await exitPty(page);
  });
});
