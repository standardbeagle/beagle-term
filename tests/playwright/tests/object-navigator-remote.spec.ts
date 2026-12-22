// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState, textarea, runCommand,
  checkWslFixture, getDefaultWslDistro, waitForSession, isWindows,
} from '../fixtures';

/**
 * Remote object-navigator (Get-ChildItem / ls rich output) interactivity.
 *
 * Regression coverage for the sessionId-vs-sessionManagerId routing bug: the
 * ObjectTable directory-expand (sm:children) and tab completion (sm:completions)
 * must route on the foreground process's sessionManagerId — the same id sm:exec
 * uses — NOT activeSessionId (the process .sessionId). On remote channels those
 * id spaces diverge, so keying on .sessionId missed the bridge registry, fell
 * back to the local bridge, and returned empty children / no completions.
 *
 * These run in their own browser contexts (own WSL connection) and are skipped
 * visibly when the WSL fixture is unavailable.
 */

test.describe.configure({ mode: 'serial' });

test.describe('WSL object navigator', () => {
  let ctx: BrowserContext | undefined;
  let page: Page;
  let fixturePresent = false;

  test.beforeAll(async ({ browser }) => {
    const wslAvailable = await checkWslFixture();
    const distro = wslAvailable ? await getDefaultWslDistro() : null;
    fixturePresent = !!distro;
    if (!fixturePresent) return;

    ctx = await browser.newContext();
    page = await ctx.newPage();
    await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
  });

  test.afterAll(async () => {
    await ctx?.close();
  });

  test('WSL: expanding a directory loads its children (sm:children routing)', async () => {
    test.skip(!isWindows, 'WSL only available on Windows');
    test.skip(
      !fixturePresent,
      'WSL fixture absent (WSL unavailable, no distro installed, or pwsh missing in the default distro)'
    );

    await resetAppState(page);

    // Get-ChildItem of / yields DirectoryInfo rows (isExpandable) on the remote host.
    await runCommand(page, 'Get-ChildItem / -Directory | Select-Object -First 6');

    const table = page.locator('.object-table-wrapper').last();
    await expect(table).toBeVisible({ timeout: 20_000 });

    // Each directory row carries a tree-expand button.
    const expandBtn = table.locator('.tree-btn').first();
    await expect(expandBtn).toBeVisible({ timeout: 10_000 });

    // Before expansion: no nested child rows.
    await expect(table.locator('.row.nested')).toHaveCount(0);

    await expandBtn.click();

    // After expansion the bridge must return non-empty children, which render
    // as nested rows. With the bug this stayed at 0 (empty children:result).
    await expect(table.locator('.row.nested').first()).toBeVisible({ timeout: 15_000 });
    expect(await table.locator('.row.nested').count()).toBeGreaterThan(0);
  });
});
