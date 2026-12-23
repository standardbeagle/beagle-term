// e2e: linux
/**
 * New terminal (Shift+Alt+N) opens where the console is, not in the home folder (docs/features/cli.md, Decision 7).
 * The new shell itself is asked, so the check is where it runs and not only what the window sent.
 */
import { test, expect } from '../fixtures/shared';
import { basename } from 'node:path';
import { readXtermContent, resetAppState, runCommand, textarea } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

let folder: TestTempDir | undefined;

test.beforeAll(() => { folder = testTempDir('newterm'); });
test.afterAll(async ({ localPage }) => {
  await resetAppState(localPage).catch(() => {});
  // The console outlives this spec: it must not be left standing in a folder that is gone.
  await runCommand(localPage, 'Set-Location $HOME').catch(() => {});
  folder?.dispose();
});

test('a new terminal starts in the folder the console is in', async ({ localPage: page }) => {
  await resetAppState(page);
  await runCommand(page, `Set-Location -LiteralPath '${folder!.path}'`);
  await textarea(page).focus();
  await page.keyboard.press('Shift+Alt+N');

  const typed = page.locator('.desktop-content:not(.hidden) .xterm-helper-textarea').last();
  await expect(typed).toBeFocused({ timeout: 30_000 });
  // `[` and `]` are added by the command, so its echo cannot match.
  await expect(async () => {
    await page.keyboard.type("'[' + (Split-Path -Leaf (Get-Location).Path) + ']'\r");
    await expect.poll(() => readXtermContent(page), { timeout: 5_000 }).toMatch(/\[[^'\s\]]+\]/);
  }).toPass({ timeout: 45_000 });
  expect(await readXtermContent(page)).toContain(`[${basename(folder!.path)}]`);
});
