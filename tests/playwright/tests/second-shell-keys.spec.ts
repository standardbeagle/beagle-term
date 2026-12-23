// e2e: linux
/**
 * What is typed is on screen: within a few seconds of a command, another shell brought to the front takes its own
 * keys. They used to be moved into the previous shell's prompt (the hand-over meant for a submit's own program), so
 * the field stayed empty, Enter did nothing and nothing ran. Each way a shell comes forward is tried, and a
 * terminal tile's typing ahead still reaches its program.
 */
import { test, expect, type Page } from '@playwright/test';
import { addShellProcess, closeAllSessions, runCommand, textarea, unfoldActiveDesktop, waitForSession } from '../fixtures';

const active = '.desktop-content:not(.hidden)';

const front = (page: Page) => page.evaluate(async () => {
  const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as
    { desktopStore: { activeForegroundProcess: { id: string } | null } };
  return desktopStore.activeForegroundProcess?.id ?? '';
});

/** Runs `command` in the shell now in front (not `was`) and sees its block there, inside the old hand-over window. */
async function runsIn(page: Page, was: string, command: string) {
  await expect.poll(() => front(page), { message: 'another shell did not come to the front' }).not.toBe(was);
  await runCommand(page, `"${command}"`);
  await expect(page.locator(`${active} .execution-block`).filter({ hasText: command }).last()).toBeVisible();
  return front(page);
}

test.describe('typed keys stay on screen', () => {
  test.setTimeout(150_000);
  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1400, height: 820 });
    await waitForSession(page, '/?auto-session');
  });
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  test('a shell brought forward by the store, the sidebar, Go to or New session takes its own keys', async ({ page }) => {
    await runCommand(page, '"first"');
    let was = await front(page);

    // Nothing the user asked for: the case that lost the command.
    await addShellProcess(page);
    was = await runsIn(page, was, 'by-store');

    await unfoldActiveDesktop(page);
    await page.locator('[data-testid="process-row"][aria-selected="false"]').first().click();
    was = await runsIn(page, was, 'by-sidebar');

    await page.keyboard.press('Control+Alt+g');
    await expect(page.getByRole('dialog', { name: /go to/i })).toBeVisible();
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    was = await runsIn(page, was, 'by-go-to');

    await page.getByTestId('status-more').click();
    await page.getByTestId('status-menu-new').click();
    await page.getByRole('dialog', { name: 'Connection picker' }).getByRole('button', { name: /Local PowerShell/ }).first().click();
    await runsIn(page, was, 'by-new-session');
  });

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
