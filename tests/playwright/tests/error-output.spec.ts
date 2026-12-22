// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, executionOutput } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('Write-Error renders error message in output block', async ({ localPage: page }) => {
  await textarea(page).fill('Write-Error "fail-message"');
  await textarea(page).press('Enter');

  await expect(executionOutput(page)).toContainText('fail-message', {
    timeout: 15_000,
  });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

test('throw unhandled exception renders error text in output', async ({ localPage: page }) => {
  await textarea(page).fill('throw "boom"');
  await textarea(page).press('Enter');

  await expect(executionOutput(page)).toContainText('boom', {
    timeout: 15_000,
  });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

test('Get-NonExistentCommand12345 renders error text in output', async ({ localPage: page }) => {
  await textarea(page).fill('Get-NonExistentCommand12345');
  await textarea(page).press('Enter');

  await expect(executionOutput(page)).toContainText('Get-NonExistentCommand12345', {
    timeout: 15_000,
  });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});
