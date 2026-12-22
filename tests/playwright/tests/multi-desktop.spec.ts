// e2e: linux
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  executionOutput,
  runCommand,
  newTabButton,
  tabs,
  clickNewDesktop,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/**
 * Start a local session on a newly created desktop tab.
 * New tabs show the connection picker; type "local" and press Enter to connect.
 * Waits for the textarea to become ready with the idle placeholder.
 */
async function startSessionOnNewDesktop(page: import('@playwright/test').Page): Promise<void> {
  await clickNewDesktop(page);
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

test.describe('Multi-desktop output isolation', () => {
  test('output from Desktop 1 does not appear on Desktop 2', async ({ localPage: page }) => {
    const marker1 = 'iso-desktop1-alpha';
    const marker2 = 'iso-desktop2-beta';

    // Run a command on Desktop 1
    await runCommand(page, `Write-Output "${marker1}"`);
    await expect(executionOutput(page).last()).toContainText(marker1, { timeout: 15_000 });

    // Create Desktop 2 with its own session
    await startSessionOnNewDesktop(page);

    // Desktop 2 should have no execution output
    const activeExecs = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
    await expect(activeExecs).toHaveCount(0);

    // Run a different command on Desktop 2
    await runCommand(page, `Write-Output "${marker2}"`);
    await expect(executionOutput(page).last()).toContainText(marker2, { timeout: 15_000 });

    // Desktop 2 output should NOT contain Desktop 1's marker
    const d2Text = await page.locator('.desktop-content:not(.hidden)').innerText();
    expect(d2Text).not.toContain(marker1);

    // Switch back to Desktop 1 and verify its output is intact
    await tabs(page).nth(0).click();
    await expect(tabs(page).nth(0)).toHaveClass(/active/);

    const d1Text = await page.locator('.desktop-content:not(.hidden)').innerText();
    expect(d1Text).toContain(marker1);
    expect(d1Text).not.toContain(marker2);
  });

  test('desktop switch during active command keeps output on correct desktop', async ({ localPage: page }) => {
    // Create Desktop 2 with its own session first
    await startSessionOnNewDesktop(page);

    // Switch back to Desktop 1
    await tabs(page).nth(0).click();

    // Start a slow command on Desktop 1
    const ta = textarea(page);
    await ta.fill('Start-Sleep -Milliseconds 2000; Write-Output "slow-cmd-result"');
    await ta.press('Enter');

    // Wait for the command to start executing
    await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 5_000 });

    // Switch to Desktop 2 while Desktop 1's command is still running
    await tabs(page).nth(1).click();
    await expect(tabs(page).nth(1)).toHaveClass(/active/);

    // Desktop 2 should have no execution output from Desktop 1's command
    const d2Execs = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block');
    await expect(d2Execs).toHaveCount(0);

    // Switch back to Desktop 1 after the command completes
    await tabs(page).nth(0).click();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 15_000,
    });

    // The output should have landed on Desktop 1
    await expect(executionOutput(page).last()).toContainText('slow-cmd-result', {
      timeout: 10_000,
    });
  });

  test('rapid desktop switching preserves output on both desktops', async ({ localPage: page }) => {
    const marker1 = 'rapid-switch-d1';
    const marker2 = 'rapid-switch-d2';

    // Run command on Desktop 1
    await runCommand(page, `Write-Output "${marker1}"`);
    await expect(executionOutput(page).last()).toContainText(marker1, { timeout: 15_000 });

    // Create Desktop 2 with session and run a command
    await startSessionOnNewDesktop(page);
    await runCommand(page, `Write-Output "${marker2}"`);
    await expect(executionOutput(page).last()).toContainText(marker2, { timeout: 15_000 });

    // Rapidly switch between desktops
    for (let i = 0; i < 5; i++) {
      await tabs(page).nth(0).click();
      await tabs(page).nth(1).click();
    }

    // Verify Desktop 2 output is still correct
    await expect(tabs(page).nth(1)).toHaveClass(/active/);
    const d2Text = await page.locator('.desktop-content:not(.hidden)').innerText();
    expect(d2Text).toContain(marker2);
    expect(d2Text).not.toContain(marker1);

    // Verify Desktop 1 output is still correct
    await tabs(page).nth(0).click();
    const d1Text = await page.locator('.desktop-content:not(.hidden)').innerText();
    expect(d1Text).toContain(marker1);
    expect(d1Text).not.toContain(marker2);
  });

  test('concurrent commands on both desktops produce isolated output', async ({ localPage: page }) => {
    // Create Desktop 2 with session
    await startSessionOnNewDesktop(page);

    // Start a command on Desktop 2
    const ta2 = textarea(page);
    await ta2.fill('Start-Sleep -Milliseconds 1500; Write-Output "concurrent-d2"');
    await ta2.press('Enter');
    await expect(ta2).toHaveAttribute('placeholder', /Running/, { timeout: 5_000 });

    // Switch to Desktop 1 and start a command there too
    await tabs(page).nth(0).click();
    await runCommand(page, 'Write-Output "concurrent-d1"');

    // Desktop 1 output should only contain its own marker
    await expect(executionOutput(page).last()).toContainText('concurrent-d1', {
      timeout: 15_000,
    });
    const d1Text = await page.locator('.desktop-content:not(.hidden)').innerText();
    expect(d1Text).not.toContain('concurrent-d2');

    // Switch to Desktop 2 and wait for its command to finish
    await tabs(page).nth(1).click();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 15_000,
    });

    // Desktop 2 output should only contain its own marker
    await expect(executionOutput(page).last()).toContainText('concurrent-d2', {
      timeout: 15_000,
    });
    const d2Text = await page.locator('.desktop-content:not(.hidden)').innerText();
    expect(d2Text).not.toContain('concurrent-d1');
  });
});
