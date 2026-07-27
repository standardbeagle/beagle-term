import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, ptyLayer, xtermContainer, ptyHeader, focusXterm, readXtermContent } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('/x pwsh launches PTY — xterm container becomes visible and command input is hidden', async ({ localPage: page }) => {
  await textarea(page).fill('/x pwsh');
  await textarea(page).press('Enter');

  // The .pty-layer overlay should appear
  await expect(ptyLayer(page)).toBeVisible({ timeout: 20_000 });

  // xterm.js mounts inside .pty-terminal once the Terminal is opened
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });

  // The PTY overlay covers the terminal layer: command-input textarea should no longer be visible
  await expect(textarea(page)).toBeHidden({ timeout: 5_000 });
});

test('/x pwsh then exit returns to main command input', async ({ localPage: page }) => {
  await textarea(page).fill('/x pwsh');
  await textarea(page).press('Enter');

  // Wait for xterm and header
  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await expect(ptyHeader(page)).toBeVisible({ timeout: 20_000 });

  // Type 'exit' into the PTY
  await focusXterm(page);
  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');

  // After exit, .pty-layer disappears
  await expect(ptyLayer(page)).toBeHidden({ timeout: 20_000 });

  // Main command input visible and enabled again
  await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });
});

test('/x pwsh exposes xterm buffer text for assertions', async ({ localPage: page }) => {
  await textarea(page).fill('/x pwsh');
  await textarea(page).press('Enter');

  await expect(xtermContainer(page)).toBeVisible({ timeout: 20_000 });
  await focusXterm(page);
  await page.keyboard.type('Write-Output "xterm-reader-ok"');
  await page.keyboard.press('Enter');

  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('xterm-reader-ok');

  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
  await expect(ptyLayer(page)).toBeHidden({ timeout: 20_000 });
});
