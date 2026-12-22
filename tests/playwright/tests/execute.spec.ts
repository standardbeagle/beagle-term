// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, outputBlock } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('Write-Output echoes text to output', async ({ localPage: page }) => {
  await textarea(page).fill('Write-Output "beagle-test-ping"');
  await textarea(page).press('Enter');

  await expect(outputBlock(page)).toContainText('beagle-test-ping', {
    timeout: 15_000,
  });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

test('$PSVersionTable.PSVersion.Major returns a number', async ({ localPage: page }) => {
  await textarea(page).fill('$PSVersionTable.PSVersion.Major');
  await textarea(page).press('Enter');

  // May render as text (OutputBlock) or as an object (ObjectTable)
  const execution = page.locator('.execution-block').last();
  await expect(execution.locator('.content')).toContainText(/\d/, { timeout: 15_000 });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});
