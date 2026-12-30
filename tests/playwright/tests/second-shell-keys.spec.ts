// e2e: linux
/**
 * What is typed is on screen: keys typed as a terminal comes forward reach its program, and a line the program never
 * read is the console's next line.
 */
import { test, expect } from '@playwright/test';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';

const active = '.desktop-content:not(.hidden)';

test.describe('typed keys stay on screen', () => {
  test.setTimeout(150_000);
  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await waitForSession(page, '/?auto-session');
  });
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  test('keys typed as a terminal tile comes forward show in its program', async ({ page }) => {
    await textarea(page).fill('/x cat');
    await textarea(page).press('Enter');
    await page.keyboard.type('typed-ahead');
    await expect(page.locator(`${active} .xterm-rows`).last()).toContainText('typed-ahead', { timeout: 30_000 });
  });

  // What a terminal keeps for the shell: the next line, typed while a program that never reads it still runs, or
  // straight after one that is over at once (`mkfifo x`, `touch x`).
  for (const program of ['sleep 2', 'true']) {
    test(`a line typed after \`${program}\`, which never reads it, is not lost`, async ({ page }) => {
      test.skip(process.platform === 'win32', 'Windows does not say what a program left unread');
      let ended = false;
      page.on('websocket', (ws) => ws.on('framereceived', ({ payload }) => {
        if (payload.toString().includes('"process:exited"')) ended = true;
      }));
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

      await textarea(page).fill(`/x ${program}`);
      await textarea(page).press('Enter');
      await page.keyboard.type('echo next-line');
      await expect.poll(() => ended, { message: `${program} did not end`, timeout: 30_000 }).toBe(true);
      await expect(textarea(page), 'the line the program never read is gone').toHaveValue('echo next-line', { timeout: 10_000 });
      await expect(textarea(page)).toBeFocused();
    });
  }
});
