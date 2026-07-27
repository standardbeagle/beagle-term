/**
 * Multi-desktop session isolation tests across connection types.
 *
 * Verifies all six pair combinations of connection types:
 *   1. Local ↔ Local         — two local PowerShell desktops
 *   2. Local ↔ WSL           — local desktop + WSL workspace desktop
 *   3. Local ↔ Workspace     — local desktop + SSH workspace desktop
 *   4. WSL ↔ WSL             — two WSL workspace desktops
 *   5. WSL ↔ Workspace       — WSL desktop + SSH workspace desktop
 *   6. Workspace ↔ Workspace — two SSH workspace desktops
 *
 * Each test ensures command output from Desktop A never appears in Desktop B.
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  executionOutput,
  tabs,
  newTabButton,
  runCommand,
  waitForSession,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';
import type { Page } from '@playwright/test';

const isWindows = process.platform === 'win32';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── Helpers ────────────────────────────────────────────────────────────────

/**
 * Create a new desktop tab with the given connection URI.
 * Waits for the session to become ready.
 */
async function addDesktop(page: Page, connectionUri?: string): Promise<void> {
  const tabsBefore = await tabs(page).count();
  await newTabButton(page).click();
  await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
  await tabs(page).nth(tabsBefore).click();
  await expect(tabs(page).nth(tabsBefore)).toHaveClass(/active/);

  // New desktop shows connection picker
  const autocomplete = page.locator('.autocomplete-input');
  const pickerVisible = await autocomplete.isVisible({ timeout: 3_000 }).catch(() => false);
  if (pickerVisible) {
    await autocomplete.fill(connectionUri || 'local');
    await autocomplete.press('Enter');
  }

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
}

function switchTo(page: Page, index: number) {
  return tabs(page).nth(index).click();
}

async function assertHasMarker(page: Page, marker: string): Promise<void> {
  // Use Playwright's built-in retry to handle timing
  await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(marker, {
    timeout: 10_000,
  });
}

async function assertNotHasMarker(page: Page, marker: string): Promise<void> {
  // Wait briefly for any stale content to flush, then assert absence
  await new Promise(r => setTimeout(r, 500));
  const texts = await executionOutput(page).allInnerTexts().catch(() => []);
  expect(texts.some(t => t.includes(marker))).toBe(false);
}

/**
 * Core isolation test pattern:
 * 1. Run marker on Desktop A (index 0, already active)
 * 2. Create Desktop B with connection, run different marker
 * 3. Verify each desktop only sees its own output
 */
async function verifyIsolation(page: Page, markerA: string, markerB: string): Promise<void> {
  // Desktop B (currently active) — should have B, not A
  await assertHasMarker(page, markerB);
  await assertNotHasMarker(page, markerA);

  // Switch to Desktop A — should have A, not B
  await switchTo(page, 0);
  await assertHasMarker(page, markerA);
  await assertNotHasMarker(page, markerB);
}

// ── 1. Local ↔ Local ───────────────────────────────────────────────────────

test.describe('Local ↔ Local isolation', () => {
  test('output from local Desktop 1 does not appear in local Desktop 2', async ({ localPage: page }) => {
    await runCommand(page, 'Write-Output "local-local-d1"');
    await addDesktop(page, 'local');
    await runCommand(page, 'Write-Output "local-local-d2"');
    await verifyIsolation(page, 'local-local-d1', 'local-local-d2');
  });

  test('PS variables isolated between two local desktops', async ({ localPage: page }) => {
    await runCommand(page, '$localIsoVar = "d1-only"');
    await addDesktop(page, 'local');
    await runCommand(page, '$localIsoVar');
    const output = await executionOutput(page).last().innerText().catch(() => '');
    expect(output).not.toContain('d1-only');
  });
});

// ── 2. Local ↔ WSL ─────────────────────────────────────────────────────────

test.describe('Local ↔ WSL isolation', () => {
  let wslAvailable = false;
  let distro: string | null = null;

  test.beforeAll(async () => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    if (!await checkWslSessionServer()) wslAvailable = false;
  });

  test.beforeEach(async () => {
    if (!isWindows || !wslAvailable || !distro) {
      test.skip(true, 'WSL not available');
    }
  });

  test('output from local desktop does not appear in WSL desktop', async ({ localPage: page }) => {
    await runCommand(page, 'Write-Output "local-wsl-d1"');
    await addDesktop(page, `wsl://${distro}`);
    await runCommand(page, 'Write-Output "local-wsl-d2"');
    await verifyIsolation(page, 'local-wsl-d1', 'local-wsl-d2');
  });
});

// ── 3. Local ↔ Workspace ───────────────────────────────────────────────────

test.describe('Local ↔ Workspace isolation', () => {
  let available = false;

  test.beforeAll(async () => {
    const ssh = await checkSshFixture();
    if (ssh) available = await checkWorkspaceServer();
  });

  test.beforeEach(async () => {
    if (!available) test.skip(true, 'SSH workspace not available');
  });

  test('output from local desktop does not appear in workspace desktop', async ({ localPage: page }) => {
    await runCommand(page, 'Write-Output "local-ws-d1"');
    await addDesktop(page, 'workspace://testuser@beagle-test-ssh');
    await runCommand(page, 'Write-Output "local-ws-d2"');
    await verifyIsolation(page, 'local-ws-d1', 'local-ws-d2');
  });
});

// ── 4. WSL ↔ WSL ──────────────────────────────────────────────────────────

test.describe('WSL ↔ WSL isolation', () => {
  let wslAvailable = false;
  let distro: string | null = null;
  let wslPage: Page;
  let connected = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    if (!await checkWslSessionServer()) wslAvailable = false;

    if (wslAvailable && distro) {
      const ctx = await browser.newContext();
      wslPage = await ctx.newPage();
      try {
        await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
        connected = true;
      } catch {
        await ctx.close();
      }
    }
  });

  test.afterAll(async () => {
    if (connected) await wslPage?.context().close();
  });

  test.beforeEach(async () => {
    if (!isWindows || !wslAvailable || !distro || !connected) {
      test.skip(true, 'WSL not available');
      return;
    }
    await resetAppState(wslPage);
  });

  test('output from WSL Desktop 1 does not appear in WSL Desktop 2', async () => {
    await runCommand(wslPage, 'Write-Output "wsl-wsl-d1"');
    await addDesktop(wslPage, `wsl://${distro}`);
    await runCommand(wslPage, 'Write-Output "wsl-wsl-d2"');
    await verifyIsolation(wslPage, 'wsl-wsl-d1', 'wsl-wsl-d2');
  });
});

// ── 5. WSL ↔ Workspace ─────────────────────────────────────────────────────

test.describe('WSL ↔ Workspace isolation', () => {
  let available = false;
  let distro: string | null = null;
  let wslPage: Page;
  let connected = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) return;
    const wslOk = await checkWslFixture();
    const sshOk = await checkSshFixture();
    if (wslOk) distro = await getDefaultWslDistro();
    const wslServer = await checkWslSessionServer();
    let wsServer = false;
    if (sshOk) wsServer = await checkWorkspaceServer();
    available = !!(wslOk && sshOk && wslServer && wsServer && distro);

    if (available) {
      const ctx = await browser.newContext();
      wslPage = await ctx.newPage();
      try {
        await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
        connected = true;
      } catch {
        await ctx.close();
      }
    }
  });

  test.afterAll(async () => {
    if (connected) await wslPage?.context().close();
  });

  test.beforeEach(async () => {
    if (!available || !connected) {
      test.skip(true, 'WSL + SSH workspace not both available');
      return;
    }
    await resetAppState(wslPage);
  });

  test('output from WSL desktop does not appear in workspace desktop', async () => {
    await runCommand(wslPage, 'Write-Output "wsl-ws-d1"');
    await addDesktop(wslPage, 'workspace://testuser@beagle-test-ssh');
    await runCommand(wslPage, 'Write-Output "wsl-ws-d2"');
    await verifyIsolation(wslPage, 'wsl-ws-d1', 'wsl-ws-d2');
  });
});

// ── 6. Workspace ↔ Workspace ──────────────────────────────────────────────

test.describe('Workspace ↔ Workspace isolation', () => {
  let sshAvailable = false;
  let wsPage: Page;
  let connected = false;

  test.beforeAll(async ({ browser }) => {
    sshAvailable = await checkSshFixture();
    let wsDeployed = false;
    if (sshAvailable) wsDeployed = await checkWorkspaceServer();

    if (sshAvailable && wsDeployed) {
      const ctx = await browser.newContext();
      wsPage = await ctx.newPage();
      try {
        await waitForSession(wsPage, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`);
        connected = true;
      } catch {
        await ctx.close();
      }
    }
  });

  test.afterAll(async () => {
    if (connected) await wsPage?.context().close();
  });

  test.beforeEach(async () => {
    if (!sshAvailable || !connected) {
      test.skip(true, 'SSH workspace not available');
      return;
    }
    await resetAppState(wsPage);
  });

  test('output from Workspace Desktop 1 does not appear in Workspace Desktop 2', async () => {
    await runCommand(wsPage, 'Write-Output "ws-ws-d1"');
    await addDesktop(wsPage, 'workspace://testuser@beagle-test-ssh');
    await runCommand(wsPage, 'Write-Output "ws-ws-d2"');
    await verifyIsolation(wsPage, 'ws-ws-d1', 'ws-ws-d2');
  });
});
