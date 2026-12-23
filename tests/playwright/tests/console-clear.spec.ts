// e2e: windows: local shell or ConPTY terminal
/**
 * `clear`, `cls` and `Clear-Host` clear the console they were typed into — in bash mode and in
 * PowerShell mode — when another process rides the same session manager.
 *
 * The bug: SmHandler answers a clear with `terminal:clear { sessionId: <session-manager id> }`,
 * and the page cleared the FIRST process it found holding that manager. A session manager is not
 * one process: a PTY tile, a tmux pane, a moved or docked terminal rides the manager of the tab it
 * was born in. On a host with claude tiles listed ahead of the console, every `clear` emptied a
 * tile (which had no blocks), the daemon refused the tile's history clear (it does not own the
 * shell), and the console kept every block — the clear block itself ending green with "no output".
 *
 * The arrangement that reproduces it: a terminal block in Desktop 2's console opens a tmux pane
 * (`tmux split-window`), which becomes a tile on the console's manager, and the tile is moved to
 * Desktop 1, so iterating desktops finds the tile before the console that owns the manager.
 * `terminal:clear` now carries the clear block's execution id, which names the console exactly.
 */

import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, runCommand, textarea, addDesktop, tabs, toggleShell } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const blocks = (page: Page) => page.locator(`${active} .execution-block`);
const modeToggle = (page: Page) => page.locator(`${active} [data-testid="console-target"]`);

type StoreProcess = { id: string; type: string; sessionManagerId?: string };
type StoreDesktop = { id: string; processes: StoreProcess[]; foregroundProcessId: string | null };
type DesktopStore = {
  desktops: StoreDesktop[];
  activeDesktopId: string | null;
  moveProcess(processId: string, toDesktopId: string): boolean;
};

/**
 * Desktop 2's console plus a PTY tile riding its manager, the tile moved to Desktop 1 so it is
 * found first. Leaves Desktop 2 active with its console in front.
 */
async function consoleWithATileAheadOfIt(page: Page): Promise<{ consoleId: string; tileId: string; manager: string }> {
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
  await addDesktop(page);

  // A tmux pane opened from a terminal block in the console rides the CONSOLE's manager — what
  // Claude Code agent teams do (`tmux split-window`), and how a host's console comes to share its
  // manager with tiles. (A `/tile` gets a manager of its own.) The block runs the split and exits,
  // so it is also an ENDED block the clear has to take.
  const split = Buffer.from('tmux split-window -d pwsh -NoLogo -NoProfile -NoExit', 'utf16le').toString('base64');
  await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -EncodedCommand ${split}`);
  await textarea(page).press('Enter');

  await expect.poll(async () => page.evaluate(async () => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
    const [first, second] = desktopStore.desktops;
    if (!first || !second) return null;
    const shell = second.processes.find((p) => p.type !== 'pty');
    const tile = second.processes.find((p) => p.type === 'pty' && !!shell?.sessionManagerId && p.sessionManagerId === shell.sessionManagerId);
    return tile ? 'ready' : JSON.stringify(second.processes.map((p) => [p.type, p.sessionManagerId]));
  }), { timeout: 60_000, message: 'no tmux pane tile came up on the console\'s session manager' }).toBe('ready');

  const ids = await page.evaluate(async () => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
    const [, second] = desktopStore.desktops;
    const shell = second.processes.find((p) => p.type !== 'pty')!;
    const tile = second.processes.find((p) => p.type === 'pty' && p.sessionManagerId === shell.sessionManagerId)!;
    return { consoleId: shell.id, tileId: tile.id, manager: shell.sessionManagerId! };
  });

  // Move the tile to Desktop 1, and wait for the move rather than for the evaluate's reply. Moving a live terminal
  // tile from inside the evaluate that answers it lost that reply on the Windows boxes (#466): Playwright reported
  // "Execution context was destroyed", yet the page was the same document afterwards, the move had run to the end
  // and the tile was on Desktop 1. So the move is started in the page and its outcome read back.
  await page.evaluate((tileId) => {
    const w = window as unknown as { __consoleClearMove?: string };
    w.__consoleClearMove = 'pending';
    setTimeout(async () => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
      w.__consoleClearMove = desktopStore.moveProcess(tileId, desktopStore.desktops[0].id) ? 'moved' : 'refused';
    }, 0);
  }, ids.tileId);
  await expect.poll(() => page.evaluate(() => (window as unknown as { __consoleClearMove?: string }).__consoleClearMove),
    { timeout: 10_000, message: 'moving the tile to Desktop 1 never finished' }).not.toBe('pending');
  expect(await page.evaluate(() => (window as unknown as { __consoleClearMove?: string }).__consoleClearMove),
    'moving the tile to Desktop 1 was refused').toBe('moved');

  // Desktop 2 in front, its console the foreground: that is where the user types.
  await tabs(page).nth(1).click();
  await expect(tabs(page).nth(1)).toHaveClass(/active/, { timeout: 5_000 });
  await expect.poll(() => page.evaluate(async (consoleId) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
    const d = desktopStore.desktops.find((x) => x.id === desktopStore.activeDesktopId);
    return d?.foregroundProcessId === consoleId;
  }, ids.consoleId), { timeout: 15_000 }).toBe(true);
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

  // The split's block has ended. A clear folds the view and ends nothing (utils/console-clear.ts), so
  // a terminal block still running at a clear stays on screen — and one that ended just after a clear
  // would be back in view for the next. The old clear killed it, which hid the race.
  await expect(page.locator(`${active} .execution-block .inline-pty:not(.exited)`),
    'the tmux split block never ended').toHaveCount(0, { timeout: 30_000 });

  // The precondition of the bug: iterating desktops finds the tile before the console.
  const firstHolder = await page.evaluate(async (manager) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
    for (const d of desktopStore.desktops) {
      const p = d.processes.find((x) => x.sessionManagerId === manager);
      if (p) return p.id;
    }
    return null;
  }, ids.manager);
  expect(firstHolder, 'the tile must be the first holder of the manager for this test to mean anything').toBe(ids.tileId);
  return ids;
}

async function setMode(page: Page, mode: 'bash' | 'PS') {
  const toggle = modeToggle(page);
  await expect(toggle).toBeVisible({ timeout: 10_000 });
  if (!((await toggle.textContent()) ?? '').includes(mode === 'bash' ? 'ps-bash' : 'pwsh')) await toggleShell(page);
  await expect(toggle).toContainText(mode === 'bash' ? 'ps-bash' : 'pwsh');
}

/** Puts output on screen, clears with `command`, and asserts the console is empty and still works. */
async function clearsWith(page: Page, command: string, marker: string) {
  await runCommand(page, `Write-Output "${marker}"`);
  await expect(blocks(page).last()).toContainText(marker, { timeout: 30_000 });

  // Not runCommand(): it waits for the block count to grow, which a clear never does.
  await textarea(page).fill(command);
  await textarea(page).press('Enter');

  await expect(blocks(page), `"${command}" left the console's blocks on screen`).toHaveCount(0, { timeout: 15_000 });
  const text = (await page.locator(active).innerText()).replace(/\s+/g, ' ');
  expect(text).not.toContain(marker);
  expect(text, `"${command}" ran for real instead of clearing`).not.toMatch(/CursorPosition|does not support user interaction/i);
}

test.describe('console clear with a tile riding the same session manager', () => {
  test.setTimeout(180_000);

  test.beforeEach(async () => {
    await closeAllSessions();
  });

  for (const mode of ['bash', 'PS'] as const) {
    test(`clear, cls${mode === 'PS' ? ' and Clear-Host' : ''} clear the console in ${mode} mode`, async ({ browser }) => {
      const context = await browser.newContext();
      const page = await context.newPage();
      try {
        const { tileId } = await consoleWithATileAheadOfIt(page);
        await setMode(page, mode);

        const commands = mode === 'PS' ? ['clear', 'cls', 'Clear-Host'] : ['clear', 'cls'];
        for (const [i, command] of commands.entries()) {
          await clearsWith(page, command, `before-${command.toLowerCase()}-${mode}-${i}`);
        }

        // The console still runs commands after the clears.
        await runCommand(page, `Write-Output "after-the-clears-${mode}"`);
        await expect(blocks(page).last()).toContainText(`after-the-clears-${mode}`, { timeout: 30_000 });

        // The tile the old lookup cleared instead is untouched — still on Desktop 1.
        const tileStillThere = await page.evaluate(async (id) => {
          const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: DesktopStore };
          return desktopStore.desktops[0]?.processes.some((p) => p.id === id) ?? false;
        }, tileId);
        expect(tileStillThere).toBe(true);
      } finally {
        await context.close();
      }
    });
  }
});
