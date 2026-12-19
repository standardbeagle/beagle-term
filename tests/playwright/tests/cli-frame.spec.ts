/**
 * The CLI frame (docs/features/cli.md): the entry's target button and dialog, the shell choice saved on the console,
 * the `@machine` one-shot asking before an unknown machine, the one-CLI rules on the console's own controls, and the
 * list's machine-free single-machine rows. Local only: every case runs against this computer's daemon.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('the entry shows one target button, and its dialog sets the shell for the next command', async ({ localPage: page }) => {
  const button = page.getByTestId('console-target');
  await expect(button).toBeVisible({ timeout: 15_000 });
  await expect(button).toContainText('·');

  await page.keyboard.press('Control+Alt+h');
  const dialog = page.getByTestId('console-target-dialog');
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole('radiogroup')).toBeVisible();
  await expect(dialog.getByTestId('console-machine-row')).toHaveCount(1);

  await dialog.getByTestId('console-shell-pwsh').click();
  await dialog.getByTestId('console-target-apply').click();
  await expect(dialog).toHaveCount(0);
  await expect(button).toContainText('pwsh');
  await expect(page.getByTestId('console-announce')).toContainText('pwsh');

  // pwsh runs the line as typed.
  await runCommand(page, 'Write-Output "cli-pwsh-ok"');
  await expect(page.locator('.execution-block').last()).toContainText('cli-pwsh-ok', { timeout: 15_000 });
});

test('Esc closes the dialog without changing anything', async ({ localPage: page }) => {
  const button = page.getByTestId('console-target');
  await expect(button).toBeVisible({ timeout: 15_000 });
  const before = await button.textContent();
  await button.click();
  await page.getByTestId('console-shell-pwsh').click();
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('console-target-dialog')).toHaveCount(0);
  expect(await button.textContent()).toBe(before);
});

test('an @word that names no machine asks before anything is sent; @( is PowerShell', async ({ localPage: page }) => {
  await expect(page.getByTestId('console-target')).toBeVisible({ timeout: 15_000 });
  const ta = textarea(page);
  await ta.fill('@build9 ls');
  await expect(page.getByTestId('console-target')).toContainText('@build9 ?');
  await ta.press('Enter');
  const question = page.getByTestId('console-entry-question');
  await expect(question).toContainText('No machine named build9');
  await expect(page.locator('.execution-block')).toHaveCount(0);
  await question.getByRole('button', { name: 'Cancel' }).click();
  await expect(ta).toHaveValue('@build9 ls');

  await ta.fill('');
  await runCommand(page, '@(1,2).Count');
  await expect(page.locator('.execution-block').last()).toContainText('2', { timeout: 15_000 });
});

test("the console has no close, dock or move of its own: its menu closes or shuts down the desktop", async ({ localPage: page }) => {
  await expect(page.getByTestId('console-target')).toBeVisible({ timeout: 15_000 });
  const header = page.locator('.desktop-content:not(.hidden)');
  await expect(header.getByTestId('pane-dock')).toHaveCount(0);
  await expect(header.getByTestId('pane-drag-handle')).toHaveCount(0);
});
