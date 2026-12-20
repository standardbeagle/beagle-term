/**
 * `clear` / Ctrl+L clear the VIEW, as a shell's clear does (utils/console-clear.ts).
 *
 * They used to remove every block, kill the inline terminal any block still ran (a reflex Ctrl+L
 * ended a running claude), and rewrite the daemon's console transcript to the running commands
 * alone, so the history was gone for good. Now ended blocks fold away behind a "cleared" fold, a
 * live inline terminal goes to the dock still running (as Ctrl+Shift+D sends it), history recall still
 * finds the old command, and after a reload the cleared blocks are still there behind the fold —
 * the daemon drew a line (`sm:mark-cleared`) and deleted nothing.
 *
 * The long-running inline program is an interactive pwsh on a terminal of its own (`/x pwsh`), which
 * runs the same on every host the suite runs on.
 */

import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, runCommand, textarea, readXtermContentIn, typeInXtermIn } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
// A docked terminal's block stays mounted, hidden in a parked slot: only what is on screen counts here.
const blocks = (page: Page) => page.locator(`${active} .exec-slot:not(.parked) .execution-block`);
const liveTerminalBlock = (page: Page) => blocks(page).filter({ has: page.locator('.inline-pty:not(.exited) .xterm') });
const clearedFold = (page: Page) => page.locator(`${active} [data-testid="cleared-fold"]`);

const dockCards = (page: Page) => page.locator('aside.dock-sidebar .dock-card');

type DesktopStore = {
  activeDesktopId: string | null;
  desktops: { id: string; foregroundProcessId: string | null }[];
  executionsForDesktop(id: string): { id: string; command: string }[];
  getLiveInlinePtySession(executionId: string): string | undefined;
};

/**
 * The live session the inline terminal's block is bound to, read from the store (what a kill would retire). By its
 * program: typed as `/x pwsh …`, the block is titled `pwsh …` once it has been to the dock and back.
 */
async function liveSessionOf(page: Page, program: string): Promise<string | null> {
  return page.evaluate(async (cmd) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
    const id = desktopStore.activeDesktopId;
    if (!id) return null;
    const exec = desktopStore.executionsForDesktop(id).filter((e) => e.command.endsWith(cmd)).find((e) => desktopStore.getLiveInlinePtySession(e.id));
    return exec ? desktopStore.getLiveInlinePtySession(exec.id) ?? null : null;
  }, program);
}

test.describe('clear keeps running work and history', () => {
  test.setTimeout(180_000);

  test.beforeEach(async () => {
    await closeAllSessions();
  });

  test('Ctrl+L folds ended blocks, docks a running inline terminal alive, and keeps history', async ({ browser }) => {
    const context = await browser.newContext();
    const page = await context.newPage();
    const kills: string[] = [];
    page.on('websocket', (ws) => ws.on('framesent', (f) => {
      const text = typeof f.payload === 'string' ? f.payload : f.payload.toString();
      if (/"type"\s*:\s*"process:kill"/.test(text)) kills.push(text);
    }));
    try {
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });

      // The marker is assembled by the command, so it appears in the OUTPUT only, never in the typed line.
      const stamp = Date.now().toString(36);
      const before = `Write-Output ("cleared-" + "${stamp}")`;
      await runCommand(page, before);
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(1, { timeout: 30_000 });

      // A long-running inline program on a terminal of its own.
      const program = 'pwsh -NoLogo -NoProfile';
      await textarea(page).fill(`/x ${program}`);
      await textarea(page).press('Enter');
      await expect(liveTerminalBlock(page)).toHaveCount(1, { timeout: 30_000 });
      const terminal = liveTerminalBlock(page).first();
      await expect.poll(() => readXtermContentIn(terminal), { timeout: 30_000, message: 'the inline pwsh never drew its prompt' })
        .toContain('PS');
      await expect.poll(() => liveSessionOf(page, program), { timeout: 15_000 }).not.toBeNull();
      const sessionBefore = await liveSessionOf(page, program);

      // Ctrl+L from the command bar, as a user would.
      await textarea(page).click();
      await page.keyboard.press('Control+l');

      // The ended block folded away; the running terminal went to the dock.
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(0, { timeout: 10_000 });
      await expect(clearedFold(page)).toBeVisible();
      await expect(clearedFold(page)).toContainText(/\d+ cleared block/);
      await expect(liveTerminalBlock(page)).toHaveCount(0);
      await expect(dockCards(page)).toHaveCount(1, { timeout: 10_000 });
      expect(kills, 'the clear sent a process:kill').toEqual([]);

      // Back from the dock it is the same live process, and it takes input and answers.
      await dockCards(page).first().focus();
      await page.keyboard.press('Enter');
      await expect(dockCards(page)).toHaveCount(0, { timeout: 10_000 });
      await expect(liveTerminalBlock(page)).toHaveCount(1, { timeout: 15_000 });
      await expect.poll(() => liveSessionOf(page, program), { timeout: 15_000 }).toBe(sessionBefore);
      await typeInXtermIn(page, liveTerminalBlock(page).first(), `Write-Output ("still-" + "alive-${stamp}")`);
      await expect.poll(() => readXtermContentIn(liveTerminalBlock(page).first()), { timeout: 20_000 })
        .toContain(`still-alive-${stamp}`);

      // History recall still finds the command typed before the clear.
      await textarea(page).click();
      await expect.poll(async () => {
        await textarea(page).press('ArrowUp');
        return textarea(page).inputValue();
      }, { timeout: 15_000, message: 'ArrowUp never recalled the command typed before the clear' }).toBe(before);
      await textarea(page).fill('');

      // The fold brings the cleared block back.
      await clearedFold(page).click();
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(1);
      await expect(clearedFold(page)).toHaveCount(0);

      // Clear again, then reload: the daemon kept the history and the line, so the block comes back
      // folded — not gone, and not unfolded.
      await textarea(page).click();
      await page.keyboard.press('Control+l');
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(0, { timeout: 10_000 });
      await expect(dockCards(page)).toHaveCount(1, { timeout: 10_000 });
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      await expect(clearedFold(page)).toBeVisible({ timeout: 45_000 });
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(0);
      await clearedFold(page).click();
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(1, { timeout: 10_000 });
      await expect(dockCards(page), 'the docked terminal did not come back').toHaveCount(1, { timeout: 30_000 });

      // Only finished output is left in the console, so Ctrl+Shift+D clears it and docks nothing.
      await textarea(page).click();
      await page.keyboard.press('Control+Shift+D');
      await expect(blocks(page).filter({ hasText: `cleared-${stamp}` })).toHaveCount(0, { timeout: 10_000 });
      await expect(clearedFold(page)).toBeVisible();
      await expect(dockCards(page)).toHaveCount(1);
      await expect(textarea(page)).toBeFocused();
      expect(kills, 'something sent a process:kill').toEqual([]);

      // One output of two, cleared by its own button, stays cleared after a reload; the other stays.
      await textarea(page).click();
      await runCommand(page, `Write-Output ("keep-" + "${stamp}")`);
      await runCommand(page, `Write-Output ("drop-" + "${stamp}")`);
      const keep = blocks(page).filter({ hasText: `keep-${stamp}` });
      const drop = blocks(page).filter({ hasText: `drop-${stamp}` });
      await expect(keep).toHaveCount(1, { timeout: 30_000 });
      await expect(drop).toHaveCount(1, { timeout: 30_000 });
      await drop.hover();
      await drop.locator('[data-testid="execution-clear"]').click();
      await expect(drop).toHaveCount(0);
      await expect(keep).toHaveCount(1);
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      await expect(keep).toHaveCount(1, { timeout: 45_000 });
      await expect(drop).toHaveCount(0);
    } finally {
      await context.close();
    }
  });
});
