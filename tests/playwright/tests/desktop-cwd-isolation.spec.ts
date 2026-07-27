/**
 * CWD isolation tests: changing directory in one desktop must not affect other desktops.
 *
 * Tests cover:
 *   1. Local ↔ Local — two independent local PowerShell desktops
 *   2. Local ↔ WSL   — local desktop + WSL workspace desktop (WSL-only)
 *
 * Regression guard for the three-layer CWD-sharing bug fixed in 2026-04:
 *   - sm:complete payload used sessionManagerId but backend sends sessionId
 *   - environment:info session-scoped updates were polluting latestInfo
 *   - local SMs deduplicate (same local://localhost SM) so SM.cwd was always shared
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  tabs,
  newTabButton,
  runCommand,
  PS_TEMP_DIR,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
} from '../fixtures';
import type { Page } from '@playwright/test';

const isWindows = process.platform === 'win32';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  // localPage is worker-scoped, so a prior test's `cd` persists in Desktop 1's
  // session. Reset to a known baseline ($HOME) so each test starts comparably.
  await runCommand(localPage, 'Set-Location $HOME');
});

// ── Helpers ────────────────────────────────────────────────────────────────

async function addLocalDesktop(page: Page): Promise<void> {
  const tabsBefore = await tabs(page).count();
  await newTabButton(page).click();
  await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
  await tabs(page).nth(tabsBefore).click();
  await expect(tabs(page).nth(tabsBefore)).toHaveClass(/active/);

  const autocomplete = page.locator('.autocomplete-input');
  const pickerVisible = await autocomplete.isVisible({ timeout: 3_000 }).catch(() => false);
  if (pickerVisible) {
    await autocomplete.fill('local');
    await autocomplete.press('Enter');
  }

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
}

async function addWslDesktop(page: Page, distro: string): Promise<void> {
  const tabsBefore = await tabs(page).count();
  await newTabButton(page).click();
  await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
  await tabs(page).nth(tabsBefore).click();
  await expect(tabs(page).nth(tabsBefore)).toHaveClass(/active/);

  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill(`wsl://${distro}`);
  await autocomplete.press('Enter');

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 60_000,
  });
}

function switchTo(page: Page, index: number) {
  return tabs(page).nth(index).click();
}

function statusBarCwd(page: Page) {
  // cwd is part of the prompt now (CommandInput), scoped to the active desktop —
  // it's per-desktop context, not global status.
  return page.locator('.desktop-content:not(.hidden) .command-input .prompt-cwd');
}

// ── 1. Local ↔ Local CWD isolation ────────────────────────────────────────

test.describe('Local ↔ Local CWD isolation', () => {
  test('cd in Desktop 1 does not change CWD shown for Desktop 2', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);

    // Wait for the initial CWD to be visible
    await expect(cwd).toBeVisible({ timeout: 10_000 });
    const initialCwd = await cwd.textContent();

    // cd to TEMP in Desktop 1
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });
    const desk1Cwd = await cwd.textContent();

    // Create Desktop 2 (local)
    await addLocalDesktop(page);
    // Desktop 2 is now active; its CWD should be the default (home/user dir), not TEMP
    await expect(cwd).toBeVisible({ timeout: 5_000 });
    const desk2Cwd = await cwd.textContent();

    // Desktop 2 CWD must differ from Desktop 1's post-cd CWD
    expect(desk2Cwd).not.toBe(desk1Cwd);
    // Desktop 2 CWD should match the initial (home) dir, not TEMP
    expect(desk2Cwd).toBe(initialCwd);
  });

  test('cd in Desktop 2 does not change CWD shown for Desktop 1', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });
    const desk1InitialCwd = await cwd.textContent();

    // Create Desktop 2 and cd to TEMP there
    await addLocalDesktop(page);
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });

    // Switch back to Desktop 1 — its CWD must be unchanged
    await switchTo(page, 0);
    await expect(cwd).toBeVisible({ timeout: 5_000 });
    const desk1AfterCwd = await cwd.textContent();

    expect(desk1AfterCwd).toBe(desk1InitialCwd);
    expect(desk1AfterCwd).not.toMatch(/(temp|Temp|TEMP|tmp)/i);
  });

  test('switching desktops restores the correct CWD for each', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });

    // Desktop 1: cd to TEMP
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });
    const desk1Cwd = await cwd.textContent();

    // Desktop 2: stay in home dir
    await addLocalDesktop(page);
    const desk2Cwd = await cwd.textContent();

    // Switch back and forth — CWDs must be stable
    await switchTo(page, 0);
    expect(await cwd.textContent()).toBe(desk1Cwd);

    await switchTo(page, 1);
    expect(await cwd.textContent()).toBe(desk2Cwd);

    await switchTo(page, 0);
    expect(await cwd.textContent()).toBe(desk1Cwd);
  });
});

// ── 2. Local ↔ WSL CWD isolation ──────────────────────────────────────────

test.describe('Local ↔ WSL CWD isolation', () => {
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
      test.skip(true, 'WSL fixture not available');
    }
  });

  test('cd in local desktop does not affect WSL desktop CWD', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });

    // cd to TEMP on local Desktop 1
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });

    // Open WSL Desktop 2
    await addWslDesktop(page, distro!);
    const wslCwd = await cwd.textContent();

    // WSL desktop starts in the WSL home dir — should NOT be a Windows TEMP path
    expect(wslCwd).not.toMatch(/(temp|Temp|TEMP|tmp)/i);
    expect(wslCwd).toMatch(/^\//); // Unix-style path
  });

  test('cd in WSL desktop does not affect local desktop CWD', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });
    const localInitialCwd = await cwd.textContent();

    // Open WSL Desktop 2 and cd to /tmp there
    await addWslDesktop(page, distro!);
    await runCommand(page, 'cd /tmp');
    await expect(cwd).toContainText('/tmp', { timeout: 10_000 });

    // Switch back to local Desktop 1 — CWD must be unchanged
    await switchTo(page, 0);
    await expect(cwd).toBeVisible({ timeout: 5_000 });
    expect(await cwd.textContent()).toBe(localInitialCwd);
  });
});
