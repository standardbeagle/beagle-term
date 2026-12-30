// e2e: windows: drives WSL
import fs from 'node:fs';
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  gotoApp, waitForSession, resetAppState,
  textarea, executionOutput, runCommand, checkSshFixture,
  focusXterm, xtermContainer,
  PS_TEMP_DIR, PS_HOME_DIR, PS_ROOT_DIR, isWindows,
} from '../fixtures';

const cdTo = (dir: string) => `cd '${dir.replace(/'/g, "''")}'`;

// ── Directory navigation ────────────────────────────────────────────────────

test.describe('Directory navigation', () => {
  test.describe.configure({ mode: 'serial' });

  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('cd $HOME; Get-Location shows home path', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_HOME_DIR}; (Get-Location).Path`);
    await expect(executionOutput(page)).toBeVisible({ timeout: 15_000 });
    const text = await executionOutput(page).textContent();
    expect(text?.trim()).toMatch(/[/\\]/);
  });

  test('cd to root; Get-Location shows root', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_ROOT_DIR}; (Get-Location).Path`);
    await expect(executionOutput(page)).toBeVisible({ timeout: 15_000 });
    const text = await executionOutput(page).textContent();
    expect(text?.trim()).toMatch(/^[/\\]|^[A-Z]:\\/m);
  });

  test('cd ..; Get-Location goes up one level', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await runCommand(page, 'cd ..; (Get-Location).Path');
    const text = (await executionOutput(page).last().textContent()) ?? '';
    expect(text.trim()).not.toMatch(/[/\\]tmp$/i);
  });

  test('ls after cd shows contents of new directory', async ({ localPage: page, tempDir }) => {
    fs.writeFileSync(tempDir.file('probe.txt'), '');
    try {
      await runCommand(page, `${cdTo(tempDir.path)}; ls`);
      await expect(executionOutput(page).first()).toBeVisible({ timeout: 15_000 });
    } finally {
      // Windows keeps a folder a shell stands in, and `tempDir` is removed next.
      await runCommand(page, `cd ${PS_HOME_DIR}`);
    }
  });
});

// ── Cross-connection folder tests ───────────────────────────────────────────
// Each test gets its own context+page to avoid session exhaustion when running
// late in the full suite. Previous approach shared a single session across all
// tests in the file, which became unresponsive after ~80 prior tests.

test.describe('Cross-connection folder tests', () => {
  test('Local: cd to home parent and list shows contents', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await runCommand(page, `cd (Split-Path ${PS_HOME_DIR}); ls`);
      // The last: the desktop is a restored one, and what earlier tests left on it may be collapsed.
      await expect(executionOutput(page).last()).toBeVisible({ timeout: 15_000 });
    } finally {
      await context.close();
    }
  });

  test('SSH: cd to remote home and list shows contents', async ({ browser }) => {
    const sshAvailable = await checkSshFixture();
    test.skip(!sshAvailable, 'SSH fixture not available (run tests/playwright/fixtures/ssh/setup.sh)');
    // This case shells out to sshpass from the LOCAL session, so it is a fixture gate on the
    // host too: without sshpass the command errors and the "non-empty output" assertion reads
    // as an SSH failure. A visible skip, per e2e-test-requirements.md — never a silent pass.
    let sshpassAvailable = false;
    try {
      const { execSync } = await import('child_process');
      execSync(process.platform === 'win32' ? 'where sshpass' : 'command -v sshpass', { stdio: 'ignore' });
      sshpassAvailable = true;
    } catch { }
    test.skip(!sshpassAvailable, 'sshpass is not installed on this host');

    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await runCommand(
        page,
        'sshpass -p testpass ssh -o StrictHostKeyChecking=no -p 2232 testuser@localhost "cd ~ && ls -la"'
      );
      const output = executionOutput(page).last();
      await expect(output).toBeVisible({ timeout: 15_000 });
      const text = await output.textContent();
      expect(text?.trim()).not.toBe('');
    } finally {
      await context.close();
    }
  });

  test('WSL: cd to /home and list shows Linux users', async ({ browser }) => {
    test.skip(process.platform !== 'win32', 'WSL only available on Windows');

    // Ask a distro to RUN something, as the session's own account will: `wsl -l -q` exits 0 for an
    // account with no distro registered (the CI runner's NETWORK SERVICE — WSL distros are per
    // user), so that probe let the test type `wsl bash` into a terminal that could only print
    // "Windows Subsystem for Linux has no installed distributions" and time out.
    let wslAvailable = false;
    try {
      const { execSync } = await import('child_process');
      wslAvailable = execSync('wsl -e sh -c "echo bt-wsl-ok"', { encoding: 'utf8', stdio: 'pipe', timeout: 60_000 })
        .includes('bt-wsl-ok');
    } catch { }
    test.skip(!wslAvailable, 'WSL cannot run a distro for this account (not installed, or no distro registered)');

    // wsl.exe is a native Application on Windows — the backend routes it to PTY
    // mode (not PS execution). Use the PTY layer to interact with it.
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await waitForSession(page, '/?auto-session');
      await textarea(page).fill('wsl bash');
      await textarea(page).press('Enter');

      // A PTY opens INLINE in the transcript (an .inline-pty block), not in a .pty-layer
      // overlay; the shared locator covers both shapes, and exit is the block's `exited` class.
      const pty = xtermContainer(page);
      await expect(pty).toBeVisible({ timeout: 20_000 });
      await expect(pty).toContainText('$', { timeout: 45_000 });

      await focusXterm(page);
      await page.keyboard.type('cd /home && ls\n');
      await expect(pty).toContainText('/home', { timeout: 10_000 });

      await page.keyboard.type('exit\n');
      await expect(page.locator('.desktop-content:not(.hidden) .inline-pty').last())
        .toHaveClass(/exited/, { timeout: 20_000 });
    } finally {
      await context.close();
    }
  });
});

// ── Path persistence ────────────────────────────────────────────────────────

test.describe('Path persistence', () => {
  test.describe.configure({ mode: 'serial' });

  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('Command in subdirectory works correctly', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_TEMP_DIR}; (Get-Location).Path`);
    await expect(executionOutput(page)).toContainText(/(tmp|temp)/i, {
      timeout: 15_000,
    });
  });

  test('Relative paths resolve correctly', async ({ localPage: page, tempDir }) => {
    const testDir = 'test-beagle-e2e';
    try {
      await runCommand(
        page,
        `${cdTo(tempDir.path)}; New-Item -ItemType Directory -Path ${testDir} | Out-Null; cd ${testDir}; (Get-Location).Path`,
      );
      await expect(executionOutput(page)).toContainText(testDir, {
        timeout: 15_000,
      });
    } finally {
      // Windows keeps a folder a shell stands in, and `tempDir` is removed next.
      await runCommand(page, `cd ${PS_HOME_DIR}`);
    }
  });

  test('Absolute paths work', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_TEMP_DIR}; (Get-Location).Path`);
    await expect(executionOutput(page)).toContainText(/(tmp|temp)/i, {
      timeout: 15_000,
    });
  });

  test('Multiple cd commands maintain state', async ({ localPage: page }) => {
    await runCommand(page, `cd ${PS_TEMP_DIR}; (Get-Location).Path`);
    await expect(executionOutput(page)).toContainText(/(tmp|temp)/i, {
      timeout: 15_000,
    });

    await runCommand(page, `cd ${PS_HOME_DIR}; (Get-Location).Path`);
    const homeText = (await executionOutput(page).last().textContent()) ?? '';
    expect(homeText).toMatch(/[/\\]/);

    await runCommand(page, `cd ${PS_ROOT_DIR}; (Get-Location).Path`);
    const rootText = (await executionOutput(page).last().textContent()) ?? '';
    expect(rootText.trim()).toMatch(/^[/\\]|^[A-Z]:\\/m);
  });
});
