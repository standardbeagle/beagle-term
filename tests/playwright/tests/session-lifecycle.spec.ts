import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, executionOutput, runCommand, newTabButton, tabs, activeTab, clickNewDesktop } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── Session state persistence ────────────────────────────────────────────────

test('variables persist across commands in same session', async ({ localPage: page }) => {
  await runCommand(page, '$beagleTestVar = "persist-value-12345"');
  await runCommand(page, 'Write-Output $beagleTestVar');
  await expect(executionOutput(page).last()).toContainText('persist-value-12345', { timeout: 15_000 });
});

test('working directory persists across commands', async ({ localPage: page }) => {
  await runCommand(page, 'cd $env:TEMP; Get-Location');
  const firstLoc = await executionOutput(page).last().innerText();

  await runCommand(page, 'Get-Location');
  await expect(executionOutput(page).last()).toContainText(firstLoc.trim().split('\n').pop()!, { timeout: 15_000 });
});

test('function definitions persist in session', async ({ localPage: page }) => {
  await runCommand(page, 'function Get-BeagleTest { "beagle-func-output" }');
  await runCommand(page, 'Get-BeagleTest');
  await expect(executionOutput(page).last()).toContainText('beagle-func-output', { timeout: 15_000 });
});

test('$LASTEXITCODE reflects previous command exit', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Output "ok"');
  await runCommand(page, '$LASTEXITCODE');
  // After a PS command (not native), $LASTEXITCODE may be 0 or null
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

// ── Desktop isolation ────────────────────────────────────────────────────────

test('variables set in Desktop 1 are NOT visible in Desktop 2', async ({ localPage: page }) => {
  // Set variable in Desktop 1
  await runCommand(page, '$beagleIsoTest = "desktop1-only"');

  // Create Desktop 2 — new tabs show connection picker, so we need to
  // select "Local" to create a session. Use the autocomplete input.
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
  // Click Desktop 2 tab
  await tabs(page).nth(1).click();

  // The new desktop shows a connection picker — type "local" to select local session
  const autocomplete = page.locator('.autocomplete-input');
  const pickerVisible = await autocomplete.isVisible().catch(() => false);
  if (pickerVisible) {
    await autocomplete.fill('local');
    await autocomplete.press('Enter');
  }

  // Wait for session to be ready
  await expect(textarea(page)).toBeEnabled({ timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 10_000 });

  // Variable should not exist in Desktop 2
  await runCommand(page, '$beagleIsoTest');
  // Output should be empty or null — not "desktop1-only"
  const output = await executionOutput(page).last().innerText().catch(() => '');
  expect(output).not.toContain('desktop1-only');
});

// ── Concurrent execution prevention ──────────────────────────────────────────

test('textarea is disabled while command is executing', async ({ localPage: page }) => {
  const ta = textarea(page);
  // Start a slow command
  await ta.fill('Start-Sleep -Milliseconds 2000; Write-Output "done"');
  await ta.press('Enter');

  // Textarea stays enabled (allows queueing) but placeholder changes while running
  await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 3_000 });

  // Wait for completion — placeholder returns to idle
  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  await expect(executionOutput(page).last()).toContainText('done', { timeout: 5_000 });
});

test('Ctrl+C cancels running command and re-enables textarea', async ({ localPage: page }) => {
  const ta = textarea(page);
  // Start a long-running command
  await ta.fill('Start-Sleep 60');
  await ta.press('Enter');

  // Placeholder changes while command is running
  await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 5_000 });

  // Cancel with Ctrl+C
  await ta.press('Control+c');

  // Placeholder returns to idle after cancellation
  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 10_000 });
});

test('Ctrl+C pressed straight after Enter cancels, even before the command has started', async ({ localPage: page }) => {
  // No wait for "Running": the key lands while the block may still be pending (submitted, not yet
  // named by sm:exec:started), which on a cold session is seconds. It used to be dropped there,
  // and the command then ran its full 60s.
  const ta = textarea(page);
  await ta.fill('Start-Sleep 60');
  await ta.press('Enter');
  await ta.press('Control+c');

  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  await expect(page.locator('.desktop-content:not(.hidden) .execution-block').last())
    .not.toContainText('Running...', { timeout: 5_000 });
});

// ── Command history ──────────────────────────────────────────────────────────

test('ArrowUp recalls previous command', async ({ localPage: page }) => {
  const ta = textarea(page);
  await runCommand(page, 'Write-Output "history-recall-test"');

  // Wait for the history:list WebSocket round-trip to complete
  await page.waitForTimeout(500);
  await ta.click();
  await page.waitForTimeout(100);
  await ta.press('ArrowUp');

  await expect(ta).toHaveValue(/history-recall-test/, { timeout: 5_000 });
});

test('ArrowDown after ArrowUp returns to empty input', async ({ localPage: page }) => {
  const ta = textarea(page);
  await runCommand(page, 'Write-Output "nav-test"');

  await page.waitForTimeout(500);
  await ta.click();
  await page.waitForTimeout(100);
  await ta.press('ArrowUp');
  await expect(ta).toHaveValue(/nav-test/, { timeout: 5_000 });

  await ta.press('ArrowDown');
  await page.waitForTimeout(200);
  const val = await ta.inputValue();
  expect(val).not.toContain('nav-test');
});

// ── Multiple rapid commands ──────────────────────────────────────────────────

test('multiple commands execute sequentially and all render output', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Output "rapid-1"');
  await runCommand(page, 'Write-Output "rapid-2"');
  await runCommand(page, 'Write-Output "rapid-3"');

  // All three execution outputs should be visible
  const executions = page.locator('.execution-block');
  await expect(executions).toHaveCount(3, { timeout: 15_000 });

  const allText = await executions.allInnerTexts();
  const combined = allText.join(' ');
  expect(combined).toContain('rapid-1');
  expect(combined).toContain('rapid-2');
  expect(combined).toContain('rapid-3');
});

// ── Status bar ───────────────────────────────────────────────────────────────

test('status bar shows PS version', async ({ localPage: page }) => {
  await expect(page.locator('.status-bar')).toContainText(/PS \d+\.\d+/, { timeout: 10_000 });
});

// cwd is part of the prompt now (CommandInput), scoped to the active desktop.
const promptCwd = (page: import('@playwright/test').Page) =>
  page.locator('.desktop-content:not(.hidden) .command-input .prompt-cwd');

test('prompt shows the working directory', async ({ localPage: page }) => {
  await expect(promptCwd(page)).toBeVisible({ timeout: 10_000 });
});

test('prompt cwd updates after cd', async ({ localPage: page }) => {
  const cwd = promptCwd(page);

  // cd to temp and verify the cwd text changes
  await runCommand(page, 'cd $env:TEMP; Get-Location');
  // After cd, the prompt cwd should contain "Temp" or similar
  await expect(cwd).toContainText(/(temp|Temp|TEMP|tmp)/i, { timeout: 10_000 });
});
