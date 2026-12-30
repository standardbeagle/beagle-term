// e2e: windows: drives WSL
/**
 * Persistent multi-desktop across remote transports (WSL + SSH workspace).
 *
 * `remote-session-persistence.spec.ts` proves ONE WSL desktop reconnects after a
 * reload. This file covers what a real user actually keeps open: several desktops
 * on DIFFERENT hosts at once, each holding both a PowerShell session and a PTY,
 * all of which must come back attached — not merely re-dialled.
 *
 * The session server owns these sessions (tmux model), so after a GUI reload the
 * survivors are still there to reattach to. Anything this file finds missing is a
 * client-side restore gap, not a lost session.
 *
 * Fixtures: WSL (default distro) and the `beagle-test-ssh` Docker container
 * (port 2232, FD deployment). Skips visibly when either is unavailable, per the
 * project's "remoting must never silently skip" rule.
 */

import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import {
  closeAllSessions,
  runCommand,
  textarea,
  tabs,
  newTabButton,
  addDesktop as addDesktopFixture,
  waitForSession,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
  foregroundHostLabel,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, countAttachments } from '../fixtures/layout-signals';

const isWindows = process.platform === 'win32';
const SSH_URI = 'workspace://testuser@beagle-test-ssh';

// The foreground's machine, as its pane header names it: the status bar stopped naming the foreground's host (b27f1beb).
const connLabel = (page: Page) => foregroundHostLabel(page);
const activeDesktop = (page: Page) => page.locator('.desktop-content:not(.hidden)');

/** Add a desktop bound to `connectionUri` and wait for its prompt. */
// See the shared fixture: it also handles the connection-picker popover the "+" button opens
// once any profile exists, which this file's own copy did not.
async function addDesktop(page: Page, connectionUri: string): Promise<void> {
  await addDesktopFixture(page, connectionUri, 120_000);
}

/** Reload through the restore path (no ?auto-session) and wait for a usable app. */
async function reloadIntoRestore(page: Page): Promise<void> {
  await page.goto('/');
  await expect(tabs(page).first()).toBeVisible({ timeout: 30_000 });
}

test.describe('Persistent multi-desktop across WSL + SSH', () => {
  let distro: string | null = null;
  let wslReady = false;
  let sshReady = false;

  test.beforeAll(async () => {
    if (isWindows && (await checkWslFixture()) && (await checkWslSessionServer())) {
      distro = await getDefaultWslDistro();
      wslReady = distro != null;
    }
    sshReady = (await checkSshFixture()) && (await checkWorkspaceServer());
  });

  test.beforeEach(async () => {
    await closeAllSessions();
  });

  test('two desktops on different remote hosts both restore to their own host', async ({
    browser,
  }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(300_000);

    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);
    try {
      // Desktop 1 → WSL, Desktop 2 → SSH workspace.
      await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      await expect(connLabel(page)).toContainText(distro!, { timeout: 30_000 });
      await runCommand(page, 'Write-Output "wsl-desktop-marker"');

      await addDesktop(page, SSH_URI);
      await expect(connLabel(page)).toContainText('beagle-test-ssh', { timeout: 30_000 });
      await runCommand(page, 'Write-Output "ssh-desktop-marker"');

      await expect(tabs(page)).toHaveCount(2);
      // Both desktops are in the backend's layout (was a 1s "debounced save" sleep). The SSH desktop is its host's
      // (addDesktop makes it there): it is listed when the SSH host is named.
      await waitForLayoutPersisted(page, (desktops) => desktops.filter((d) => !d.detachedAt).length >= 2, undefined, [SSH_URI]);

      await reloadIntoRestore(page);
      await expect(tabs(page)).toHaveCount(2, { timeout: 60_000 });

      // Desktop 1 is WSL again and live.
      await tabs(page).nth(0).click();
      await expect(connLabel(page)).toContainText(distro!, { timeout: 120_000 });
      await runCommand(page, 'Write-Output "wsl-after-reload"');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText(
        'wsl-after-reload',
        { timeout: 30_000 }
      );

      // Desktop 2 is SSH again and live — NOT collapsed onto the WSL connection
      // and NOT silently downgraded to local.
      await tabs(page).nth(1).click();
      await expect(connLabel(page)).toContainText('beagle-test-ssh', { timeout: 120_000 });
      await expect(connLabel(page)).not.toHaveText('local');
      await runCommand(page, 'Write-Output "ssh-after-reload"');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText(
        'ssh-after-reload',
        { timeout: 30_000 }
      );
    } finally {
      await ctx.close();
    }
  });

  test('WSL desktop keeps its shell, variables and cwd, across a reload', async ({ browser }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(240_000);

    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      await expect(connLabel(page)).toContainText(distro!, { timeout: 30_000 });

      // A variable lives only in the runspace: a fresh one started in the same directory has not got it.
      const marker = `kept-${Math.random().toString(36).slice(2, 10)}`;
      await runCommand(page, `Set-Location /tmp; $global:beagleRestoreMarker = '${marker}'`);
      await runCommand(page, 'Get-Location | Select-Object -ExpandProperty Path');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText('/tmp', {
        timeout: 30_000,
      });

      // Every layout command the page sent is applied (was a 1s sleep).
      await waitForLayoutPersisted(page);
      await reloadIntoRestore(page);
      await expect(connLabel(page)).toContainText(distro!, { timeout: 120_000 });

      // The transcript comes back with the session. Wait for it: a command typed before the
      // history reply lands is counted against an empty desktop and then outnumbered by it.
      await expect(activeDesktop(page).locator('.execution-block')).toHaveCount(2, { timeout: 30_000 });

      // Reattach (not a fresh session) means the runspace still sits in /tmp and has the variable.
      await runCommand(page, 'Write-Output "restored=$global:beagleRestoreMarker cwd=$((Get-Location).Path)"');
      const restored = activeDesktop(page).locator('.execution-block').last();
      await expect(restored, 'the reload connected a fresh runspace').toContainText(`restored=${marker}`, { timeout: 30_000 });
      await expect(restored).toContainText('cwd=/tmp');
    } finally {
      await ctx.close();
    }
  });

  test('SSH desktop keeps its cwd across a reload', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(240_000);

    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
      await expect(connLabel(page)).toContainText('beagle-test-ssh', { timeout: 30_000 });

      await runCommand(page, 'Set-Location /tmp');
      await runCommand(page, 'Get-Location | Select-Object -ExpandProperty Path');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText('/tmp', {
        timeout: 30_000,
      });

      await waitForLayoutPersisted(page);
      await reloadIntoRestore(page);
      await expect(connLabel(page)).toContainText('beagle-test-ssh', { timeout: 120_000 });

      // As above: the restored transcript first, then the command.
      await expect(activeDesktop(page).locator('.execution-block')).toHaveCount(2, { timeout: 30_000 });

      await runCommand(page, 'Get-Location | Select-Object -ExpandProperty Path');
      await expect(activeDesktop(page).locator('.execution-block').last()).toContainText('/tmp', {
        timeout: 30_000,
      });
    } finally {
      await ctx.close();
    }
  });

  test('a remote PTY survives a reload and comes back attached (WSL)', async ({ browser }) => {
    test.skip(!wslReady, 'WSL fixture/session-server not available');
    test.setTimeout(240_000);

    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
      await expect(connLabel(page)).toContainText(distro!, { timeout: 30_000 });

      // A TUI command is routed to a PTY by the backend resolver.
      await runCommand(page, 'top -d 5');
      await expect(activeDesktop(page).locator('.inline-pty, .pty-terminal')).toBeVisible({
        timeout: 60_000,
      });

      // The PTY's desktop record, which restore reattaches from, is persisted (was a 1s sleep).
      await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'pty') > 0);
      await reloadIntoRestore(page);
      await expect(connLabel(page)).toContainText(distro!, { timeout: 120_000 });

      // The session server still owns that PTY, so the desktop must come back
      // holding it rather than dropping the tile.
      await expect(activeDesktop(page).locator('.inline-pty, .pty-terminal')).toBeVisible({
        timeout: 60_000,
      });
    } finally {
      await ctx.close();
    }
  });

  test('a remote PTY survives a reload and comes back attached (SSH)', async ({ browser }) => {
    test.skip(!sshReady, 'SSH fixture/workspace-server not available');
    test.setTimeout(240_000);

    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    await installBackendSocketSeam(page);
    try {
      await waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
      await expect(connLabel(page)).toContainText('beagle-test-ssh', { timeout: 30_000 });

      await runCommand(page, 'top -d 5');
      await expect(activeDesktop(page).locator('.inline-pty, .pty-terminal')).toBeVisible({
        timeout: 60_000,
      });

      await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'pty') > 0);
      await reloadIntoRestore(page);
      await expect(connLabel(page)).toContainText('beagle-test-ssh', { timeout: 120_000 });

      await expect(activeDesktop(page).locator('.inline-pty, .pty-terminal')).toBeVisible({
        timeout: 60_000,
      });
    } finally {
      await ctx.close();
    }
  });
});
