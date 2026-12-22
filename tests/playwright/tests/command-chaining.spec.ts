// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, executionOutput, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('queued commands run sequentially on the same session', async ({ localPage: page }) => {
  const ta = textarea(page);

  await ta.fill('Start-Sleep -Milliseconds 1200; Write-Output "queue-first"');
  await ta.press('Enter');
  await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 5_000 });

  await ta.fill('Write-Output "queue-second"');
  await ta.press('Enter');

  await expect(page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block')).toHaveCount(2, {
    timeout: 10_000,
  });
  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });

  const first = await executionOutput(page).nth(0).innerText();
  const second = await executionOutput(page).nth(1).innerText();
  expect(first).toContain('queue-first');
  expect(second).toContain('queue-second');
});

test('piped commands render expected output', async ({ localPage: page }) => {
  await runCommand(
    page,
    '@("delta", "alpha", "charlie") | Sort-Object | Select-Object -First 1'
  );

  await expect(executionOutput(page).last()).toContainText('alpha', { timeout: 15_000 });
  await expect(page.locator('.desktop-content:not(.hidden) .error-message')).toHaveCount(0);
});
