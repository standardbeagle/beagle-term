/**
 * New terminal (Shift+Alt+N) opens where the console is, not in the home folder (docs/features/cli.md, Decision 7).
 * The new shell itself is asked, so the check is where it runs and not only what the window sent.
 */
import { test, expect } from '../fixtures/shared';
import { mkdtempSync, rmSync } from 'node:fs';
import { basename, join } from 'node:path';
import { readXtermContent, resetAppState, runCommand, textarea } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

let folder = '';

test.beforeAll(() => { folder = mkdtempSync(join(e2eTmpdir(), 'bt-newterm-')); });
test.afterAll(async ({ localPage }) => {
  await resetAppState(localPage).catch(() => {});
  if (folder) rmSync(folder, { recursive: true, force: true });
});

test('a new terminal starts in the folder the console is in', async ({ localPage: page }) => {
  await resetAppState(page);
  await runCommand(page, `Set-Location -LiteralPath '${folder}'`);
  await textarea(page).focus();
  await page.keyboard.press('Shift+Alt+N');

  const typed = page.locator('.desktop-content:not(.hidden) .xterm-helper-textarea').last();
  await expect(typed).toBeFocused({ timeout: 30_000 });
  // `[` and `]` are added by the command, so its echo cannot match.
  await expect(async () => {
    await page.keyboard.type("'[' + (Split-Path -Leaf (Get-Location).Path) + ']'\r");
    await expect.poll(() => readXtermContent(page), { timeout: 5_000 }).toMatch(/\[[^'\s\]]+\]/);
  }).toPass({ timeout: 45_000 });
  expect(await readXtermContent(page)).toContain(`[${basename(folder)}]`);
});
