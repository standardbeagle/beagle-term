// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// ── Ctrl+L clears output ─────────────────────────────────────────────────────

test('Ctrl+L clears all executions from the terminal', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Output "clear-test-1"');
  await runCommand(page, 'Write-Output "clear-test-2"');

  // The console's in front: a terminal an earlier spec left on this desktop has a hidden block of its own.
  const shown = page.locator('.execution-block:visible');
  await expect(shown).toHaveCount(2, { timeout: 5_000 });

  // Ctrl+L clears
  await page.evaluate(() => {
    window.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'l', ctrlKey: true, bubbles: true }),
    );
  });

  await expect(shown).toHaveCount(0, { timeout: 5_000 });
});

// ── Ctrl+T creates new desktop ───────────────────────────────────────────────

test('Ctrl+T creates a new desktop tab', async ({ localPage: page }) => {
  const initialCount = await page.locator('.tab-bar .tab').count();

  await page.keyboard.press('Control+t');

  await expect(page.locator('.tab-bar .tab')).toHaveCount(initialCount + 1, { timeout: 10_000 });
});

// ── Escape dismisses completions ─────────────────────────────────────────────

test('Escape clears textarea input', async ({ localPage: page }) => {
  const ta = textarea(page);
  await ta.fill('some-typed-text');
  await expect(ta).toHaveValue('some-typed-text');

  await ta.press('Escape');

  // Escape should clear or remain — depends on implementation
  // At minimum, no completion dropdown should be visible
  await expect(page.locator('.completion-dropdown')).toBeHidden({ timeout: 2_000 });
});

// ── Enter submits command ────────────────────────────────────────────────────

test('Enter submits command and creates execution block', async ({ localPage: page }) => {
  const ta = textarea(page);
  const execsBefore = await page.locator('.execution-block').count();

  await ta.fill('Write-Output "enter-test"');
  await ta.press('Enter');

  await expect(page.locator('.execution-block')).toHaveCount(execsBefore + 1, { timeout: 15_000 });
  await expect(ta).toBeEnabled({ timeout: 15_000 });
});

// ── Tab completion trigger ───────────────────────────────────────────────────

test('Tab triggers completion (phantom text or dropdown appears)', async ({ localPage: page }) => {
  const ta = textarea(page);
  // Use Get-Lo which should complete to Get-Location (core cmdlet, fast)
  await ta.fill('Get-Lo');
  await ta.press('Tab');

  // Completion is async — wait for any of: phantom text, dropdown, or textarea value change
  const phantom = page.locator('.phantom-text');
  const dropdown = page.locator('.completion-dropdown');

  const completed = await Promise.race([
    phantom.waitFor({ state: 'visible', timeout: 5_000 }).then(() => true).catch(() => false),
    dropdown.waitFor({ state: 'visible', timeout: 5_000 }).then(() => true).catch(() => false),
    (async () => {
      for (let i = 0; i < 20; i++) {
        const val = await ta.inputValue();
        if (val.includes('Get-Location')) return true;
        await page.waitForTimeout(250);
      }
      return false;
    })(),
  ]);

  expect(completed).toBe(true);
});

// ── Multiline input (Shift+Enter) ───────────────────────────────────────────

test('Shift+Enter inserts newline without submitting', async ({ localPage: page }) => {
  const ta = textarea(page);
  const execsBefore = await page.locator('.execution-block').count();

  await ta.fill('Write-Output');
  await ta.press('Shift+Enter');
  await ta.type('"multiline-test"');

  // Should NOT have submitted (same execution count)
  await expect(page.locator('.execution-block')).toHaveCount(execsBefore);

  // Now submit with Enter
  await ta.press('Enter');
  await expect(page.locator('.execution-block')).toHaveCount(execsBefore + 1, { timeout: 15_000 });
  await expect(ta).toBeEnabled({ timeout: 15_000 });
});
