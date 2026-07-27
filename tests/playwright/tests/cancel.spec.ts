import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('Ctrl+C cancels a running command and re-enables the textarea', async ({ localPage: page }) => {
  await textarea(page).fill('Start-Sleep -Seconds 30');
  await textarea(page).press('Enter');

  // Textarea stays enabled during execution (allows command queueing) but
  // the placeholder changes to indicate a running command.
  await expect(textarea(page)).toHaveAttribute('placeholder', /Running/, {
    timeout: 10_000,
  });

  // Send Ctrl+C to cancel the running command
  await textarea(page).press('Control+c');

  // Placeholder should return to idle state after cancellation
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 8_000,
  });
});

test('Ctrl+C when idle does not crash and textarea stays enabled', async ({ localPage: page }) => {
  // Textarea is already enabled from beforeEach
  await expect(textarea(page)).toBeEnabled({ timeout: 5_000 });

  // Press Ctrl+C with nothing running — should be a no-op
  await textarea(page).press('Control+c');

  // Textarea must remain enabled
  await expect(textarea(page)).toBeEnabled({ timeout: 5_000 });
});
