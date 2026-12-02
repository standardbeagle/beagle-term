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
  clickNewDesktop,
} from '../fixtures';
import type { Page } from '@playwright/test';

const isWindows = process.platform === 'win32';

function statusBarCwd(page: Page) {
  // cwd is a property of the SESSION; this reads the prompt of whichever session is in the
  // foreground of the active desktop (CommandInput), which is what a user sees.
  return page.locator('.desktop-content:not(.hidden) .command-input .prompt-cwd');
}

/**
 * The prompt's UNCOLLAPSED cwd, from its title attribute.
 *
 * Comparisons must use this, never `textContent()`. The visible text collapses $HOME to `~`
 * (CommandInput derives it from the session manager's own home), so the rendered string is an
 * alias whose meaning depends on the session's OS, shell and home — `~` on a WSL session in its
 * home and `~` on a local session in its home are equal as strings while naming different
 * directories on different machines, and the same directory renders as `~` or as a full path
 * depending only on which session is asking.
 *
 * Every ordering-dependent flake in this file traced back to comparing those aliases.
 */
async function rawCwd(page: Page): Promise<string> {
  const value = await statusBarCwd(page).getAttribute('title');
  expect(value, 'prompt must expose its uncollapsed cwd via title').toBeTruthy();
  return value!;
}

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  // localPage is worker-scoped, so a prior test's `cd` persists in Desktop 1's
  // session. Reset to a known baseline ($HOME) so each test starts comparably.
  await runCommand(localPage, 'Set-Location $HOME');

  // ...and WAIT for the prompt to show it. runCommand returns when the shell goes idle, but the
  // prompt's cwd repaints a moment later, off sm:complete. Reading the "initial" cwd inside that
  // window returned the PREVIOUS test's directory, and the test then failed at the end for
  // having moved — an ordering-dependent flake that looked like a cwd-isolation defect.
  await expect(statusBarCwd(localPage)).not.toHaveText(/(temp|Temp|TEMP|tmp)/i, {
    timeout: 10_000,
  });
});

// ── Helpers ────────────────────────────────────────────────────────────────

async function addLocalDesktop(page: Page): Promise<void> {
  const tabsBefore = await tabs(page).count();
  await clickNewDesktop(page);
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
  await clickNewDesktop(page);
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

// ── 1. Local ↔ Local CWD isolation ────────────────────────────────────────

test.describe('Local ↔ Local CWD isolation', () => {
  test('cd in Desktop 1 does not change CWD shown for Desktop 2', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);

    // Wait for the initial CWD to be visible
    await expect(cwd).toBeVisible({ timeout: 10_000 });
    const initialCwd = await rawCwd(page);

    // cd to TEMP in Desktop 1
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });
    const desk1Cwd = await rawCwd(page);

    // Create Desktop 2 (local)
    await addLocalDesktop(page);
    // Desktop 2 is now active; its CWD should be the default (home/user dir), not TEMP
    await expect(cwd).toBeVisible({ timeout: 5_000 });
    const desk2Cwd = await rawCwd(page);

    // Desktop 2 CWD must differ from Desktop 1's post-cd CWD
    expect(desk2Cwd).not.toBe(desk1Cwd);
    // Desktop 2 CWD should match the initial (home) dir, not TEMP. As a DIRECTORY: Windows paths
    // are caseless, and the two sides come from different sources — `Set-Location $HOME` (the
    // profile folder as the shell resolves it) and a new session's start directory (USERPROFILE).
    // Under the CI runner's NETWORK SERVICE account those spell the same folder
    // C:\Windows\ServiceProfiles\NetworkService and C:\WINDOWS\ServiceProfiles\NetworkService.
    expect(isWindows ? desk2Cwd.toLowerCase() : desk2Cwd).toBe(isWindows ? initialCwd.toLowerCase() : initialCwd);
  });

  test('cd in Desktop 2 does not change CWD shown for Desktop 1', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });
    const desk1InitialCwd = await rawCwd(page);

    // Create Desktop 2 and cd to TEMP there
    await addLocalDesktop(page);
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });

    // Switch back to Desktop 1 — its CWD must be unchanged
    await switchTo(page, 0);
    await expect(cwd).toBeVisible({ timeout: 5_000 });
    const desk1AfterCwd = await rawCwd(page);

    expect(desk1AfterCwd).toBe(desk1InitialCwd);
    expect(desk1AfterCwd).not.toMatch(/(temp|Temp|TEMP|tmp)/i);
  });

  test('switching desktops restores the correct CWD for each', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });

    // Desktop 1: cd to TEMP
    await runCommand(page, `cd ${PS_TEMP_DIR}`);
    await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });
    const desk1Cwd = await rawCwd(page);

    // Desktop 2: stay in home dir
    await addLocalDesktop(page);
    const desk2Cwd = await rawCwd(page);

    // Switch back and forth — CWDs must be stable
    await switchTo(page, 0);
    expect(await rawCwd(page)).toBe(desk1Cwd);

    await switchTo(page, 1);
    expect(await rawCwd(page)).toBe(desk2Cwd);

    await switchTo(page, 0);
    expect(await rawCwd(page)).toBe(desk1Cwd);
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
    const localCwd = await rawCwd(page);

    // Open WSL Desktop 2
    await addWslDesktop(page, distro!);
    const wslCwd = await rawCwd(page);

    // The isolation claim, stated directly: the local `cd` did not become the WSL desktop's cwd.
    expect(wslCwd).not.toBe(localCwd);

    // A Unix path on a different machine. NOT `not.toMatch(/temp|tmp/i)`: that conflates the
    // Windows %TEMP% this test cd'd into with Unix /tmp, which is a perfectly legitimate place
    // for a WSL session to sit — and WSL sessions persist across runs, so a previous run's
    // `cd /tmp` (the next test does exactly that) made this fail on a healthy session.
    expect(wslCwd).toMatch(/^\//);
    expect(wslCwd).not.toMatch(/^[A-Za-z]:[\\/]/);
  });

  test('cd in WSL desktop does not affect local desktop CWD', async ({ localPage: page }) => {
    const cwd = statusBarCwd(page);
    await expect(cwd).toBeVisible({ timeout: 10_000 });
    const localInitialCwd = await rawCwd(page);

    // Open WSL Desktop 2 and cd to /tmp there
    await addWslDesktop(page, distro!);
    await runCommand(page, 'cd /tmp');
    await expect(cwd).toContainText('/tmp', { timeout: 10_000 });

    // Switch back to local Desktop 1 — CWD must be unchanged
    await switchTo(page, 0);
    await expect(cwd).toBeVisible({ timeout: 5_000 });
    expect(await rawCwd(page)).toBe(localInitialCwd);
  });
});
