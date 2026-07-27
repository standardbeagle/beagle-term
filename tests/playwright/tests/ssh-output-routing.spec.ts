/**
 * Regression: SSH output rendered in wrong (local) desktop — FgLz19G0No8N.
 *
 * Original repro (from bug report):
 *   1. Open local PowerShell desktop (A). Leave it recent/visible.
 *   2. Add an SSH workspace (B), switch to it.
 *   3. Run `ls` in B.
 *   4. BUG: results render in desktop A (local) instead of B (SSH workspace).
 *
 * The companion spec `desktop-isolation.spec.ts` already covers local↔workspace
 * isolation, but it runs a marker on A BEFORE creating B (so by the time B
 * executes, A has an execution block already and the bug's "last-focused A"
 * context is harder to catch). This spec intentionally reproduces the exact
 * focus/ordering sequence described in the bug:
 *   - A is created and focused for a moment (with NO prior execution).
 *   - B is created and focused.
 *   - A command is issued on B while B is foreground.
 *   - The output must land in B, and A must remain empty.
 *
 * This is the regression test demanded by FgLz19G0No8N's acceptance criteria.
 * It uses the real SSH Docker fixture (port 2232, RSA key, `beagle-test-ssh`
 * container) — no mocks. If the fixture isn't up, the test is VISIBLY skipped
 * per project rule (never silent). Bring the fixture up with:
 *   bash tests/playwright/fixtures/ssh/setup.sh
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  executionOutput,
  tabs,
  newTabButton,
  runCommand,
  checkSshFixture,
  checkWorkspaceServer,
} from '../fixtures';
import type { Page } from '@playwright/test';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function addDesktop(page: Page, connectionUri: string): Promise<void> {
  const tabsBefore = await tabs(page).count();
  await newTabButton(page).click();
  await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
  await tabs(page).nth(tabsBefore).click();
  await expect(tabs(page).nth(tabsBefore)).toHaveClass(/active/);

  const autocomplete = page.locator('.autocomplete-input');
  const pickerVisible = await autocomplete.isVisible({ timeout: 3_000 }).catch(() => false);
  if (pickerVisible) {
    await autocomplete.fill(connectionUri);
    await autocomplete.press('Enter');
  }

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000,
  });
}

async function switchTo(page: Page, index: number): Promise<void> {
  await tabs(page).nth(index).click();
  await expect(tabs(page).nth(index)).toHaveClass(/active/);
}

test.describe('FgLz19G0No8N — SSH output routes by emitting session, not focused desktop', () => {
  let available = false;

  test.beforeAll(async () => {
    const ssh = await checkSshFixture();
    if (ssh) available = await checkWorkspaceServer();
  });

  test.beforeEach(async () => {
    if (!available) {
      test.skip(true, 'SSH Docker fixture not up — run tests/playwright/fixtures/ssh/setup.sh');
    }
  });

  test('ls output on SSH desktop does not leak into previously-focused local desktop', async ({ localPage: page }) => {
    // Desktop A: local PowerShell — created automatically, no command yet.
    // Dwell a moment so any "last-focused" state on desktop A is recorded.
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
    await page.waitForTimeout(500);

    // Desktop B: SSH workspace — created and switched-to automatically by addDesktop.
    await addDesktop(page, 'workspace://testuser@beagle-test-ssh');

    // Sanity: we are on desktop B (tab index 1) and no execution blocks are present yet.
    await expect(tabs(page).nth(1)).toHaveClass(/active/);
    const execBlocksOnB = await page.locator('.execution-block').count();
    expect(execBlocksOnB).toBe(0);

    // Run a uniquely-grepable command on B.
    const marker = 'SSH_OUTPUT_ROUTING_MARKER_' + Date.now();
    await runCommand(page, `Write-Output '${marker}'`);

    // Desktop B MUST show the marker.
    const bTexts = await executionOutput(page).allInnerTexts();
    expect(
      bTexts.some(t => t.includes(marker)),
      `Expected marker "${marker}" in SSH desktop output, got:\n${bTexts.join('\n')}`
    ).toBe(true);

    // Switch back to desktop A (local PowerShell). It must have zero executions
    // and zero output blocks containing the marker.
    await switchTo(page, 0);
    await page.waitForTimeout(500); // allow any stale renders to flush
    const aExecCount = await page.locator('.desktop-content:not(.hidden) .execution-block').count();
    expect(aExecCount, 'local desktop A should have no executions').toBe(0);

    const aTexts = await executionOutput(page).allInnerTexts().catch(() => []);
    expect(
      aTexts.some(t => t.includes(marker)),
      `BUG FgLz19G0No8N: marker "${marker}" leaked into local desktop A:\n${aTexts.join('\n')}`
    ).toBe(false);
  });

  test('ls on SSH desktop appears only in SSH desktop after rapid A→B switch', async ({ localPage: page }) => {
    // Tighter timing variant: no dwell, immediately create B and run.
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
    await addDesktop(page, 'workspace://testuser@beagle-test-ssh');

    const marker = 'SSH_LS_ROUTING_' + Date.now();
    // Use real `ls` to mirror the original bug report verbatim.
    await runCommand(page, `ls; Write-Output '${marker}'`);

    // Assert on B.
    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(marker, { timeout: 10_000 });

    // Assert absent on A.
    await switchTo(page, 0);
    await page.waitForTimeout(500);
    const aTexts = await executionOutput(page).allInnerTexts().catch(() => []);
    expect(aTexts.some(t => t.includes(marker))).toBe(false);
  });
});
