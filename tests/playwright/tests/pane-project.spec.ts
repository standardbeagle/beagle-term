// e2e: linux
/**
 * A console pane (the CLI wrapper) says where its shell is ONCE: on the prompt line at its foot. Its header names the
 * shell and its machine and repeats no place (pane-header.ts) — and never borrows a terminal's place.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';
import { randomUUID } from 'node:crypto';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a shell\'s prompt line names the folder it is in, and its header does not repeat it', async ({ localPage: page }) => {
  const folder = `proj-${randomUUID().slice(0, 8)}`;
  const header = page.locator('.desktop-content:not(.hidden) [data-testid="lone-pane-title"]');
  const prompt = page.locator('.desktop-content:not(.hidden) [data-testid="prompt-cwd"]');
  try {
    await runCommand(page, `Set-Location (New-Item -ItemType Directory -Force (Join-Path ([IO.Path]::GetTempPath()) '${folder}')).FullName`);
    await expect(header).toBeVisible({ timeout: 10_000 });
    await expect(prompt).toContainText(folder, { timeout: 15_000 });
    // The wrapper's header: the shell's name and machine, no directory or project of its own.
    await expect(header.getByTestId('pane-name')).toBeVisible();
    await expect(header.getByTestId('pty-host')).toBeVisible();
    await expect(header.getByTestId('pane-cwd')).toHaveCount(0);
    await expect(header.getByTestId('pane-project')).toHaveCount(0);
  } finally {
    await runCommand(page, `Set-Location ~; Remove-Item -Recurse -Force (Join-Path ([IO.Path]::GetTempPath()) '${folder}') -ErrorAction SilentlyContinue`);
  }
});
