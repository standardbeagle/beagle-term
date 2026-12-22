// e2e: windows: branches on win32
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, executionOutput, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── Rich object table rendering ──────────────────────────────────────────────

test('Get-Process returns object table with Name and Id columns', async ({ localPage: page }) => {
  await runCommand(page, 'Get-Process | Select-Object -First 5 Name, Id');
  // Objects may render as table or fallback rows depending on type
  const objectOutput = page.locator('.object-table-wrapper, .fallback-row').first();
  await expect(objectOutput).toBeVisible({ timeout: 15_000 });
  // Should contain process data
  await expect(executionOutput(page).last()).toContainText(/\d+/, { timeout: 5_000 });
});

test('Get-ChildItem renders FileInfo/DirectoryInfo as rich objects', async ({ localPage: page }) => {
  await runCommand(page, 'Get-ChildItem $HOME | Select-Object -First 5');
  // Rich objects render as .object-table-wrapper or .fallback-row
  const objectOutput = page.locator('.object-table-wrapper, .fallback-row').first();
  await expect(objectOutput).toBeVisible({ timeout: 15_000 });
});

test('Get-Service returns objects with Status and Name columns', async ({ localPage: page }) => {
  // Get-Service is Windows-only, skip on non-Windows
  if (process.platform !== 'win32') {
    test.skip(true, 'Get-Service only available on Windows');
    return;
  }
  // Get-Service triggers module autoload which can be slow on first call
  await runCommand(page, 'Get-Service | Select-Object -First 3 Status, Name');
  const objectOutput = page.locator('.object-table-wrapper, .fallback-row').first();
  // A run launched from an SSH session (the E2E boxes) holds a network-logon token, and the
  // Service Control Manager refuses it: "Cannot open Service Control Manager on computer '.'".
  // That is the box, not the renderer — say so instead of timing out.
  const noScm = page.locator('.desktop-content:not(.hidden)').getByText(/Cannot open Service Control Manager/).last();
  await expect(objectOutput.or(noScm)).toBeVisible({ timeout: 30_000 });
  test.skip(await noScm.isVisible(), 'this logon cannot open the Service Control Manager (network logon over SSH)');
  await expect(objectOutput).toBeVisible();
});

test('hashtable output renders key-value pairs', async ({ localPage: page }) => {
  await runCommand(page, "[PSCustomObject]@{ Name = 'beagle'; Version = '1.0' }");
  // PSCustomObject renders as object with key-value pairs
  const output = executionOutput(page).last();
  await expect(output).toBeVisible({ timeout: 15_000 });
  await expect(output).toContainText('beagle', { timeout: 10_000 });
});

test('PSCustomObject renders as rich object with custom properties', async ({ localPage: page }) => {
  await runCommand(page, "[PSCustomObject]@{ Animal = 'Beagle'; Sound = 'Woof'; Count = 42 }");
  const output = executionOutput(page).last();
  await expect(output).toBeVisible({ timeout: 15_000 });
  await expect(output).toContainText('Beagle');
  await expect(output).toContainText('Woof');
  await expect(output).toContainText('42');
});

test('array of objects renders as multi-row table', async ({ localPage: page }) => {
  await runCommand(page, '1..3 | ForEach-Object { [PSCustomObject]@{ Index = $_; Squared = $_ * $_ } }');
  const table = page.locator('.object-table-wrapper, .fallback-row').last();
  await expect(table).toBeVisible({ timeout: 15_000 });
  // Should contain squared values
  await expect(executionOutput(page).last()).toContainText('9'); // 3*3
});

// ── Text output variations ───────────────────────────────────────────────────

test('Write-Output with multiple strings renders all lines', async ({ localPage: page }) => {
  await runCommand(page, "Write-Output 'line-alpha','line-beta','line-gamma'");
  const execution = page.locator('.execution-block').last();
  await expect(execution).toContainText('line-alpha', { timeout: 15_000 });
  await expect(execution).toContainText('line-beta');
  await expect(execution).toContainText('line-gamma');
});

test('pipeline output preserves order', async ({ localPage: page }) => {
  await runCommand(page, '1..5 | ForEach-Object { [PSCustomObject]@{ Index = $_; Label = "item-$_" } }');
  const execution = page.locator('.execution-block').last();
  await expect(execution).toContainText('item-1', { timeout: 15_000 });
  await expect(execution).toContainText('item-5');
});

test('Format-List renders named properties', async ({ localPage: page }) => {
  // Format-List produces text output (not rich objects) with property names
  await runCommand(page, "[PSCustomObject]@{ Animal = 'Beagle'; Sound = 'Woof' } | Format-List");
  const execution = page.locator('.execution-block').last();
  await expect(execution).toBeVisible({ timeout: 15_000 });
  // Format-List outputs property: value pairs
  await expect(execution).toContainText('Animal', { timeout: 10_000 });
});

// ── Mixed output (streams) ───────────────────────────────────────────────────

test('Write-Warning renders warning text', async ({ localPage: page }) => {
  await runCommand(page, "Write-Warning 'caution-test-msg'");
  const output = executionOutput(page).last();
  await expect(output).toContainText('caution-test-msg', { timeout: 15_000 });
});

test('Write-Verbose with -Verbose flag renders verbose text', async ({ localPage: page }) => {
  await runCommand(page, "Write-Verbose 'verbose-test-msg' -Verbose");
  const output = executionOutput(page).last();
  await expect(output).toContainText('verbose-test-msg', { timeout: 15_000 });
});

test('mixed stdout and stderr streams both render', async ({ localPage: page }) => {
  await runCommand(page, "Write-Output 'stdout-msg'; Write-Error 'stderr-msg'");
  const output = page.locator('.execution-block').last();
  await expect(output).toContainText('stdout-msg', { timeout: 15_000 });
  await expect(output).toContainText('stderr-msg');
});

// ── No output / empty results ────────────────────────────────────────────────

test('command with no output shows no-output indicator or empty state', async ({ localPage: page }) => {
  await runCommand(page, '$null');
  // Should either show .no-output or have an execution block with no content rows
  const execution = page.locator('.execution-block').last();
  await expect(execution).toBeVisible({ timeout: 15_000 });
  // The textarea should be re-enabled (command completed)
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

// ── Exit code display ────────────────────────────────────────────────────────

test('failed command shows error output', async ({ localPage: page }) => {
  await runCommand(page, 'throw "deliberate-failure"');
  const execution = page.locator('.execution-block').last();
  await expect(execution).toContainText('deliberate-failure', { timeout: 15_000 });
});
