// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import path from 'path';
import {
  gotoAppWithConnection, resetAppState,
  textarea, xtermContainer, activePty, ptyHeader, checkSshFixture,
  getDefaultWslDistro, wslCommand, checkWslFixture, checkWorkspaceServer, focusXterm,
  isWindows, readXtermContent, localBashUnavailable,
} from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/**
 * Waits until htop has drawn its function-key bar, so the `q` that follows reaches a running htop
 * rather than a terminal it has not taken over yet. (Was a 1s sleep.)
 */
async function waitForHtopReady(p: Page): Promise<void> {
  await expect.poll(() => readXtermContent(p), { timeout: 20_000, message: 'htop never drew its screen' })
    .toMatch(/Quit/);
}

/**
 * Helper to check if a command is available on the system.
 */
async function isCommandAvailable(command: string): Promise<boolean> {
  try {
    const { execSync } = await import('child_process');
    const checkCmd = process.platform === 'win32' ? 'where' : 'which';
    execSync(`${checkCmd} ${command}`, { stdio: 'ignore' });
    return true;
  } catch {
    return false;
  }
}

test.describe('htop (via /x PTY)', () => {
  test('htop exits cleanly and restores shell with history', async ({ localPage: page }) => {
    let htopCmd: string;
    let htopAvailable: boolean;

    if (process.platform === 'win32') {
      try {
        const { execSync } = await import('child_process');
        execSync('wsl which htop', { stdio: 'ignore' });
        htopAvailable = true;
        htopCmd = '/x wsl htop';
      } catch {
        htopAvailable = false;
        htopCmd = '';
      }
    } else {
      htopAvailable = await isCommandAvailable('htop');
      htopCmd = '/x htop';
    }

    test.skip(!htopAvailable, 'htop not available');

    await textarea(page).fill('Write-Output "before-htop"');
    await textarea(page).press('Enter');
    await expect(page.locator('.output-block')).toBeVisible({ timeout: 15_000 });
    await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });

    await textarea(page).fill(htopCmd);
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });
    await focusXterm(page);
    await waitForHtopReady(page);

    await page.keyboard.press('q');

    await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
    await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

    // The block gives its space back: htop drew only on the alternate screen, so what remains
    // is a line or two, not the ~300px it ran in. It kept full height while htop's cursor on
    // its function-key bar counted as content.
    const exitedBlock = page.locator('.inline-pty.exited').last();
    await expect(exitedBlock).toBeVisible({ timeout: 10_000 });
    await expect.poll(async () => (await exitedBlock.boundingBox())?.height ?? Infinity,
      { message: 'the exited htop block kept its full height', timeout: 10_000 }).toBeLessThan(80);

    // The history is back. The list folds an earlier command to one row that still shows its last line; unfolded, its
    // output is there.
    const earlier = page.locator('.execution-block', { hasText: 'Write-Output "before-htop"' }).first();
    await expect(earlier).toBeVisible({ timeout: 5_000 });
    const unfold = earlier.getByRole('button', { name: 'Expand the output' });
    if (await unfold.count() > 0) await unfold.click();
    const firstOutput = earlier.locator('.output-block').first();
    await expect(firstOutput).toBeVisible({ timeout: 5_000 });
    await expect(firstOutput).toContainText('before-htop', { timeout: 5_000 });
  });
});

test.describe('vim (via /x PTY)', () => {
  test('vim basic edit/save workflow', async ({ localPage: page }) => {
    test.skip(!(await isCommandAvailable('vim')), 'vim not installed');

    const testFile = path.join(e2eTmpdir(), `beagle-test-${Date.now()}.txt`).replace(/\\/g, '/');
    const testContent = 'Hello from BeagleTerm E2E test';

    await textarea(page).fill(`/x vim ${testFile}`);
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });

    await focusXterm(page);

    await page.keyboard.type('i');
    await page.waitForTimeout(200);
    await page.keyboard.type(testContent);
    await page.waitForTimeout(200);
    await page.keyboard.press('Escape');
    await page.waitForTimeout(200);
    await page.keyboard.type(':wq');
    await page.keyboard.press('Enter');
    await page.waitForTimeout(500);

    await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });

    await textarea(page).fill(`cat ${testFile}`);
    await textarea(page).press('Enter');
    await page.waitForTimeout(1000);

    const pageContent = await page.content();
    expect(pageContent).toContain(testContent);

    await textarea(page).fill(`rm ${testFile}`);
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 5000 });
  });

  test('nano basic edit/save workflow', async ({ localPage: page }) => {
    test.skip(!(await isCommandAvailable('nano')), 'nano not installed');

    const testFile = path.join(e2eTmpdir(), `beagle-nano-test-${Date.now()}.txt`).replace(/\\/g, '/');
    const testContent = 'Nano test content';

    await textarea(page).fill(`/x nano ${testFile}`);
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });

    await focusXterm(page);

    await page.keyboard.type(testContent);
    await page.waitForTimeout(200);
    await page.keyboard.press('Control+X');
    await page.waitForTimeout(1000);
    await page.keyboard.type('Y');
    await page.waitForTimeout(800);
    await page.keyboard.press('Enter');
    await page.waitForTimeout(1000);

    await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });

    await textarea(page).fill(`cat ${testFile}`);
    await textarea(page).press('Enter');
    await page.waitForTimeout(1000);

    const pageContent = await page.content();
    expect(pageContent).toContain(testContent);

    await textarea(page).fill(`rm ${testFile}`);
    await textarea(page).press('Enter');
    await expect(textarea(page)).toBeEnabled({ timeout: 5000 });
  });
});

// On Windows `bash` is usually WSL's bash.exe, which opens the developer's DEFAULT distro and runs
// their ~/.bashrc. One full run failed when that rc's conda crashed at startup and its "send this
// report? [y/N]" prompt swallowed the keystrokes meant for bash. These tests are about keystroke
// handling, not anyone's shell setup, so they start bash without rc files and wait for its prompt.
const CLEAN_BASH = '/x bash --norc --noprofile';

test.describe('PTY keystroke handling', () => {
  test('Arrow keys work in PTY bash', async ({ localPage: page }) => {
    const noBash = await localBashUnavailable();
    test.skip(!!noBash, noBash ?? '');

    await textarea(page).fill(CLEAN_BASH);
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(page)).toContainText('$', { timeout: 20_000 });

    await focusXterm(page);

    // Typed without its first letter, which the arrows then go back and insert: only a line the
    // arrows actually edited is a command bash can run, and only bash can print the computed
    // marker (the typed text says $((40+2)), never 42).
    const line = 'cho "arrows-$((40+2))"';
    await page.keyboard.type(line);
    await expect.poll(() => readXtermContent(page), { timeout: 10_000 }).toContain(line);
    for (let i = 0; i < line.length; i++) await page.keyboard.press('ArrowLeft');
    await page.keyboard.type('e');
    await page.keyboard.press('Enter');
    await expect(xtermContainer(page), 'the arrow-edited line did not run as `echo`')
      .toContainText('arrows-42', { timeout: 10_000 });

    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');

    await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
  });

  test('Tab completion works in PTY pwsh', async ({ localPage: page }) => {
    await textarea(page).fill('/x pwsh -NoProfile');
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });

    await focusXterm(page);
    // pwsh is at its prompt (was a 1s sleep).
    const prompts = async () => ((await readXtermContent(page)).match(/^(?:\([^)\n]*\) )?PS .*>/gm) ?? []).length;
    await expect.poll(prompts, { timeout: 30_000, message: 'pwsh never showed a prompt' }).toBeGreaterThan(0);
    const promptsBefore = await prompts();

    // Use Get-Lo (completes to Get-Location) — core cmdlet, no module scan needed.
    // Get-Com triggers heavy module scanning that can leave pwsh busy after Ctrl+C.
    await page.keyboard.type('Get-Lo');
    await expect.poll(() => readXtermContent(page), { timeout: 10_000 }).toContain('Get-Lo');
    await page.keyboard.press('Tab');
    // The completion landed: the word grew past what was typed (was a 1s sleep).
    await expect.poll(() => readXtermContent(page), { timeout: 15_000, message: 'Tab completed nothing' })
      .toMatch(/Get-Lo\w+/);
    // KEPT, deliberately: the completion is drawn before PSReadLine is reading keys again, and a
    // Ctrl+C that arrives in between is a console signal with no reader — dropped, the line stays,
    // and `exit` would be appended to it. Nothing on screen marks "reading again" (pressing the
    // instant the completion showed lost the Ctrl+C in one run of two).
    await page.waitForTimeout(1_000);
    await page.keyboard.press('Control+C');
    // pwsh abandoned the line and is back at a fresh prompt (was a 2s sleep).
    await expect.poll(prompts, { timeout: 15_000, message: 'Ctrl+C did not return pwsh to its prompt' })
      .toBeGreaterThan(promptsBefore);

    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');

    await expect(activePty(page)).toBeHidden({ timeout: 30_000 });
  });

  test('Ctrl+C interrupts command in PTY', async ({ localPage: page }) => {
    const noBash = await localBashUnavailable();
    test.skip(!!noBash, noBash ?? '');

    await textarea(page).fill(CLEAN_BASH);
    await textarea(page).press('Enter');

    await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
    await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(page)).toContainText('$', { timeout: 20_000 });

    await focusXterm(page);

    // The computed marker prints only once bash runs the line, so the Ctrl+C below reaches a
    // running sleep rather than a line still being read (was a 500ms sleep).
    await page.keyboard.type('echo "sleeping-$((40+2))"; sleep 60');
    await page.keyboard.press('Enter');
    await expect(xtermContainer(page)).toContainText('sleeping-42', { timeout: 10_000 });
    await page.keyboard.press('Control+C');

    // Proof the interrupt landed: bash runs the next line well inside sleep's 60s. The marker is
    // computed, so the terminal echoing the typed text cannot satisfy it — only bash can.
    await page.keyboard.type('echo "after-ctrl-c-$((40+2))"');
    await page.keyboard.press('Enter');
    await expect(xtermContainer(page)).toContainText('after-ctrl-c-42', { timeout: 10_000 });

    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');

    await expect(activePty(page)).toBeHidden({ timeout: 20_000 });
  });
});

// ── Workspace session htop tests (own contexts — run AFTER all local-page tests) ──
// NOTE: These must come LAST. The beforeAll calls gotoAppWithConnection which calls
// closeAllSessions(), killing the local page's session. Running them last ensures
// vim, nano, and PTY tests complete before the local session is interrupted.

/** Shared helper: launch htop without /x, verify auto-PTY, quit, check shell+history restored. */
async function runHtopAutoptyTest(p: Page) {
  await textarea(p).fill('Write-Output "before-htop"');
  await textarea(p).press('Enter');
  await expect(p.locator('.output-block')).toBeVisible({ timeout: 15_000 });
  await expect(textarea(p)).toBeEnabled({ timeout: 15_000 });

  await textarea(p).fill('htop');
  await textarea(p).press('Enter');

  await expect(xtermContainer(p)).toBeVisible({ timeout: 20_000 });
  await expect(ptyHeader(p)).toBeVisible({ timeout: 20_000 });
  await focusXterm(p);
  await waitForHtopReady(p);

  await p.keyboard.press('q');

  await expect(activePty(p)).toBeHidden({ timeout: 20_000 });
  await expect(textarea(p)).toBeEnabled({ timeout: 10_000 });

  const firstOutput = p.locator('.output-block').first();
  await expect(firstOutput).toBeVisible({ timeout: 5_000 });
  await expect(firstOutput).toContainText('before-htop', { timeout: 5_000 });
}

test.describe('htop (auto-PTY in workspace sessions)', () => {
  // These describe blocks need their own connections — each navigates once in beforeAll.

  test.describe('WSL htop', () => {
    let wslCtx: BrowserContext;
    let wslPage: Page;
    let htopInWsl = false;

    test.beforeAll(async ({ browser }) => {
      if (!isWindows) return;
      try {
        const { execSync } = await import('child_process');
        // The probe and the connect below must name the same distro (fixtures: wslCommand).
        execSync(`${wslCommand()} which htop`, { stdio: 'ignore' });
        htopInWsl = true;
      } catch { }
      if (!htopInWsl) return;

      const distro = await getDefaultWslDistro();
      if (!distro) return;

      const { waitForSession: ws } = await import('../fixtures');
      wslCtx = await browser.newContext();
      wslPage = await wslCtx.newPage();
      try {
        await ws(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      } catch {
        await wslCtx.close();
        wslCtx = undefined!;
        wslPage = undefined!;
        htopInWsl = false;
      }
    });

    test.afterAll(async () => {
      await wslCtx?.close();
    });

    test('WSL: htop auto-detects as TUI and restores shell with history', async () => {
      test.skip(process.platform !== 'win32', 'WSL only available on Windows');
      test.skip(!htopInWsl, 'htop not installed in WSL');
      await resetAppState(wslPage);
      await runHtopAutoptyTest(wslPage);
    });
  });

  test.describe('SSH workspace htop', () => {
    let sshCtx: BrowserContext;
    let sshPage: Page;
    let sshAvailable = false;
    let workspaceServerDeployed = false;

    test.beforeAll(async ({ browser }) => {
      sshAvailable = await checkSshFixture();
      if (!sshAvailable) return;

      workspaceServerDeployed = await checkWorkspaceServer();
      if (!workspaceServerDeployed) return;

      sshCtx = await browser.newContext();
      sshPage = await sshCtx.newPage();
      const { waitForSession: ws } = await import('../fixtures');
      try {
        await ws(sshPage, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`);
      } catch {
        await sshCtx.close();
        sshCtx = undefined!;
        sshPage = undefined!;
        sshAvailable = false;
      }
    });

    test.afterAll(async () => {
      await sshCtx?.close();
    });

    test('SSH workspace: htop auto-detects as TUI and restores shell with history', async () => {
      test.skip(!sshAvailable, 'SSH workspace fixture not available (cd tests/playwright/fixtures/ssh && ./setup.sh)');
      test.skip(!workspaceServerDeployed, 'Workspace server not deployed in SSH fixture (run ./scripts/build.sh first)');
      await resetAppState(sshPage);
      await runHtopAutoptyTest(sshPage);
    });
  });
});
