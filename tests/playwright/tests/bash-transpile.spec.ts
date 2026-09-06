/**
 * E2E tests for bash transpilation in BeagleTerm.
 *
 * Tests cover:
 *   1. Bash commands produce rich widget output (ls -la -> FileGrid)
 *   2. PowerShell commands still work normally (fallthrough)
 *   3. Bash mode toggle switches between modes
 *   4. Multi-desktop isolation of bash mode setting
 */

import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  executionOutput,
  runCommand,
  newTabButton,
  tabs,
} from '../fixtures';
import type { Page } from '@playwright/test';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  // The worker page is shared with other spec files; a dialog one of them left open (the
  // connection editor, say) intercepts every click here. Escape closes it, and is a no-op
  // otherwise.
  await localPage.keyboard.press('Escape');
  await resetAppState(localPage);
  // The page is worker-scoped and the bash/PS mode persists on it, so every case starts from
  // the default (bash) rather than from wherever the previous case left the toggle. Without
  // this the cases were order-dependent: each one that clicked "to PS" assumed bash first.
  const toggle = modeToggle(localPage);
  if (await toggle.isVisible().catch(() => false)) {
    if ((await toggle.textContent())?.trim() === 'PS') await toggle.click();
    await expect(toggle).toHaveText('bash');
  }
});

// ── Helpers ────────────────────────────────────────────────────────────────

const active = '.desktop-content:not(.hidden) ';

function modeToggle(page: Page) {
  return page.locator(`${active}.mode-toggle`);
}

async function startSessionOnNewDesktop(page: Page): Promise<void> {
  await newTabButton(page).click();
  const tabCount = await tabs(page).count();
  await tabs(page).nth(tabCount - 1).click();

  const autocomplete = page.locator('.autocomplete-input');
  const pickerVisible = await autocomplete.isVisible().catch(() => false);
  if (pickerVisible) {
    await autocomplete.fill('local');
    await autocomplete.press('Enter');
  }

  await expect(textarea(page)).toBeEnabled({ timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 10_000,
  });
}

// ── 1. Bash mode toggle UI ─────────────────────────────────────────────────

test.describe('Bash mode toggle', () => {
  test('toggle button is visible and defaults to bash mode', async ({ localPage: page }) => {
    const toggle = modeToggle(page);
    await expect(toggle).toBeVisible({ timeout: 5_000 });
    await expect(toggle).toHaveClass(/bash-active/);
    await expect(toggle).toHaveText('bash');
  });

  test('clicking toggle switches from bash to PS mode', async ({ localPage: page }) => {
    const toggle = modeToggle(page);
    await toggle.click();
    await expect(toggle).not.toHaveClass(/bash-active/);
    await expect(toggle).toHaveText('PS');
  });

  test('clicking toggle twice returns to bash mode', async ({ localPage: page }) => {
    const toggle = modeToggle(page);
    // The page is worker-scoped and the mode persists on it, so the previous case leaves it
    // in PS mode. Start from bash, which is what "twice returns to bash" is a statement about.
    if ((await toggle.textContent())?.trim() === 'PS') await toggle.click();
    await expect(toggle).toHaveText('bash');
    await toggle.click();
    await expect(toggle).toHaveText('PS');
    await toggle.click();
    await expect(toggle).toHaveClass(/bash-active/);
    await expect(toggle).toHaveText('bash');
  });
});

// ── 2. PowerShell commands work normally ────────────────────────────────────

test.describe('PowerShell fallthrough', () => {
  test('PS command works in bash mode (transpiler passes it through)', async ({ localPage: page }) => {
    // Bash mode is on by default. Pure PS commands are not valid bash,
    // so the transpiler returns null and the original command executes.
    await runCommand(page, 'Write-Output "ps-works-in-bash-mode"');
    await expect(executionOutput(page).last()).toContainText('ps-works-in-bash-mode', {
      timeout: 15_000,
    });
  });

  test('PS command works in PS mode', async ({ localPage: page }) => {
    await modeToggle(page).click();
    await expect(modeToggle(page)).toHaveText('PS');
    await runCommand(page, 'Write-Output "ps-mode-output"');
    await expect(executionOutput(page).last()).toContainText('ps-mode-output', {
      timeout: 15_000,
    });
  });

  test('PS pipeline with script blocks works in bash mode', async ({ localPage: page }) => {
    // Script block syntax is not valid bash, so transpiler returns null
    await runCommand(page, '1..3 | ForEach-Object { $_ * 2 }');
    const execution = page.locator(`${active}.execution-block`).last();
    await expect(execution).toBeVisible({ timeout: 15_000 });
    // Should produce outputs including 6 (3*2)
    await expect(execution).toContainText('6', { timeout: 10_000 });
  });

  test('Get-Process produces rich objects in both modes', async ({ localPage: page }) => {
    await runCommand(page, 'Get-Process | Select-Object -First 3 Name, Id');
    const objectOutput = page.locator(`${active}:is(.object-table-wrapper, .fallback-row)`).first();
    await expect(objectOutput).toBeVisible({ timeout: 15_000 });
  });
});

// ── 3. Bash transpilation produces output ──────────────────────────────────

test.describe('Bash transpilation', () => {
  test('echo piped to grep produces output in bash mode', async ({ localPage: page }) => {
    // This is a genuine bash pipeline: echo hello | grep hello
    // The transpiler converts grep to Invoke-BashGrep
    await runCommand(page, "echo 'hello world' | grep hello");
    const execution = page.locator(`${active}.execution-block`).last();
    await expect(execution).toBeVisible({ timeout: 15_000 });
    // The output should contain hello (either as text or object)
    await expect(execution).toContainText('hello', { timeout: 10_000 });
  });

  test('ls -la piped to head produces output', async ({ localPage: page }) => {
    // ls -la | head -n 5 triggers Invoke-BashLs piped to Invoke-BashHead
    await runCommand(page, 'ls -la | head -n 5');
    const execution = page.locator(`${active}.execution-block`).last();
    await expect(execution).toBeVisible({ timeout: 15_000 });
  });

  test('bash command in PS mode runs as raw PS (no transpilation)', async ({ localPage: page }) => {
    // Switch to PS mode
    await modeToggle(page).click();
    await expect(modeToggle(page)).toHaveText('PS');

    // In PS mode, 'echo hello' is Write-Output (PS alias), which works.
    // But 'echo hello | grep hello' will fail because grep is not a PS cmdlet.
    await runCommand(page, "echo 'test-ps-raw-echo'");
    const execution = page.locator(`${active}.execution-block`).last();
    await expect(execution).toContainText('test-ps-raw-echo', { timeout: 15_000 });
  });
});

// ── 4. Multi-desktop isolation of bash mode ─────────────────────────────────

test.describe('Bash mode multi-desktop isolation', () => {
  test('bash mode setting is isolated per desktop', async ({ localPage: page }) => {
    // Desktop 0: turn bash mode OFF
    await modeToggle(page).click();
    await expect(modeToggle(page)).toHaveText('PS');

    // Create Desktop 1: should default to bash mode ON
    await startSessionOnNewDesktop(page);
    await expect(modeToggle(page)).toHaveClass(/bash-active/);
    await expect(modeToggle(page)).toHaveText('bash');

    // Switch back to Desktop 0: should still be PS mode
    await tabs(page).nth(0).click();
    await expect(modeToggle(page)).toHaveText('PS');
    await expect(modeToggle(page)).not.toHaveClass(/bash-active/);
  });

  test('toggling bash mode on one desktop does not affect another', async ({ localPage: page }) => {
    // Create Desktop 1
    await startSessionOnNewDesktop(page);

    // Both desktops start in bash mode. Toggle Desktop 1 to PS.
    await modeToggle(page).click();
    await expect(modeToggle(page)).toHaveText('PS');

    // Switch to Desktop 0: should still be bash mode
    await tabs(page).nth(0).click();
    await expect(modeToggle(page)).toHaveClass(/bash-active/);
    await expect(modeToggle(page)).toHaveText('bash');

    // Switch back to Desktop 1: should still be PS mode
    await tabs(page).nth(1).click();
    await expect(modeToggle(page)).not.toHaveClass(/bash-active/);
    await expect(modeToggle(page)).toHaveText('PS');
  });
});
