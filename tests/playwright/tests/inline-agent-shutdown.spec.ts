// e2e: windows: not yet tried on Linux
/**
 * Shutting down an agent terminal from the window ends its process.
 *
 * From the report: a `claude` started at a shell's prompt (an inline terminal) was "shut down" from
 * the window and kept running — the daemon never received a kill, a stop or a disconnect for it. The
 * page's ends of an inline terminal (Stop, Dismiss, ×, Close, clear) all asked one thing, the live
 * binding its MOUNTED terminal fills, and a block restored by a reload or a reconnect that had not
 * been on screen since had none: every end sent nothing and the block read "Stopped".
 *
 * inline-pty-lifecycle.test.ts pins each end against an unmounted block. This proves the whole path
 * against a real daemon: the agent stand-in (fixtures/mock-tui.js, a TUI that waits on its input) is
 * started, ended from the window, and its OS process is checked gone.
 */

import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { resolve } from 'node:path';
import { closeAllSessions, runCommand, waitForSession, readXtermContent, textarea, statusMenu } from '../fixtures';

const MOCK_TUI = resolve(__dirname, '../fixtures/mock-tui.js').replace(/\\/g, '/');
const activeDesktop = (page: Page) => page.locator('.desktop-content:not(.hidden)');
const ptyBlock = (page: Page) => activeDesktop(page).locator('.inline-pty, .pty-terminal');
const processRows = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

/** Whether an OS process is alive (the backend under test runs on this machine). */
function alive(pid: number): boolean {
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    return (e as NodeJS.ErrnoException).code === 'EPERM';
  }
}

/** Every `process:spawned` the page receives, so the test knows the OS pid of what it started. */
function watchSpawns(page: Page): { command: string; args: string[]; pid: number; processId: string }[] {
  const spawned: { command: string; args: string[]; pid: number; processId: string }[] = [];
  page.on('websocket', (ws) => {
    ws.on('framereceived', ({ payload }) => {
      try {
        const msg = JSON.parse(String(payload));
        if (msg?.type === 'process:spawned' && typeof msg.payload?.pid === 'number') spawned.push(msg.payload);
      } catch { /* not JSON */ }
    });
  });
  return spawned;
}

/** Starts the agent stand-in at the prompt, as `claude …` would be, and returns its pid. */
async function startAgent(page: Page, spawned: ReturnType<typeof watchSpawns>, marker: string): Promise<number> {
  await runCommand(page, `node "${MOCK_TUI}" ${marker}`);
  await expect(ptyBlock(page).last()).toBeVisible({ timeout: 60_000 });
  await expect.poll(() => readXtermContent(page), { timeout: 60_000 }).toContain('TTY:true');
  await expect.poll(() => spawned.find((s) => (s.args ?? []).includes(marker))?.pid, {
    timeout: 15_000, message: 'the agent stand-in was never reported spawned'
  }).toBeTruthy();
  const pid = spawned.find((s) => (s.args ?? []).includes(marker))!.pid;
  expect(alive(pid)).toBe(true);
  return pid;
}

test.describe('Shutting down an inline agent terminal', () => {
  test.beforeEach(async () => {
    await closeAllSessions();
  });

  test.afterAll(async () => {
    await closeAllSessions();
  });

  test('Stop on the terminal ends its process', async ({ browser }) => {
    test.setTimeout(180_000);
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      const spawned = watchSpawns(page);
      await waitForSession(page, '/?auto-session');
      const pid = await startAgent(page, spawned, 'bt-agent-stop-7c1d');

      const block = activeDesktop(page).locator('.execution-block').filter({ has: page.locator('.inline-pty, .pty-terminal') }).last();
      await block.hover();
      await block.getByTestId('execution-stop').click();

      await expect.poll(() => alive(pid), { timeout: 30_000, message: 'Stop left the agent running' }).toBe(false);
    } finally {
      await ctx.close();
    }
  });

  test('after a reload, closing the shell it runs in from the rail ends it, while its tab is not in front', async ({ browser }) => {
    test.setTimeout(240_000);
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    try {
      const spawned = watchSpawns(page);
      await waitForSession(page, '/?auto-session');
      const pid = await startAgent(page, spawned, 'bt-agent-reload-3e9a');

      // The reload: the block comes back from the layout record, and the agent keeps running.
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      expect(alive(pid)).toBe(true);

      // Another shell in front, so the agent's block is not on screen (its terminal not mounted).
      const before = await processRows(page).count();
      await statusMenu(page, 'new');
      const autocomplete = page.locator('.autocomplete-input');
      await expect(autocomplete).toBeVisible({ timeout: 5_000 });
      await autocomplete.fill('local');
      await page.locator('.autocomplete-item').first().click();
      await expect(processRows(page)).toHaveCount(Math.max(before + 1, 2), { timeout: 30_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // Close the agent's shell from the rail: the user's end of everything it shows.
      page.on('dialog', (d) => void d.accept());
      await processRows(page).first().click({ button: 'right' });
      const menu = page.locator('.context-menu');
      await expect(menu).toBeVisible({ timeout: 3_000 });
      await menu.locator('.context-menu-item', { hasText: /^Close/ }).first().click();

      await expect.poll(() => alive(pid), { timeout: 30_000, message: 'closing the shell left its agent running' }).toBe(false);
    } finally {
      await ctx.close();
    }
  });
});
