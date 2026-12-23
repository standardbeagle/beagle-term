// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// The history ArrowUp walks is the foreground process's own list, appended in the page the
// moment a command is submitted (execution-actions.svelte.ts). Nothing has to "sync" first, so
// these assert the exact recalled command instead of sleeping and accepting any non-empty value
// (and skipping on an empty one, which hid a broken recall as a skip).

test('ArrowUp recalls the most recently executed command', async ({ localPage: page }) => {
  // Run a command with a unique marker
  const marker = `hist-${Date.now()}`;
  await runCommand(page, `Write-Output "${marker}"`);

  await textarea(page).fill('');
  await textarea(page).press('ArrowUp');
  await expect(textarea(page)).toHaveValue(`Write-Output "${marker}"`);
});

test('ArrowDown returns toward more recent commands', async ({ localPage: page }) => {
  await runCommand(page, 'Write-Output "down-a"');
  await runCommand(page, 'Write-Output "down-b"');

  await textarea(page).fill('');
  await textarea(page).press('ArrowUp');
  await expect(textarea(page)).toHaveValue('Write-Output "down-b"');

  await textarea(page).press('ArrowUp');
  await expect(textarea(page)).toHaveValue('Write-Output "down-a"');

  // ArrowDown should go back toward the first (more recent) command
  await textarea(page).press('ArrowDown');
  await expect(textarea(page)).toHaveValue('Write-Output "down-b"');
});
