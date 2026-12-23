// e2e: linux
/**
 * The leader key and its menu (docs/features/leader-key.md): Ctrl+' then keys walks the command tree,
 * the menu shows only after a pause, and Ctrl+B is the program's again.
 */
import fs from 'node:fs';
import path from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeAllSessions, focusXterm, textarea, waitForSession, xtermContainer } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';
import { LEADER, leaderKeys, leaderMenu, runLeader, typeLeader } from '../fixtures/leader';

const sidebar = (page: Page) => page.locator('.sidebar').first();
const collapsed = (page: Page) => sidebar(page).evaluate((el) => el.classList.contains('collapsed'));
const shot = (page: Page, name: string) => page.screenshot({ path: `test-results/pr-shots/leader-${name}.png` });
const entry = (page: Page, id: string) => leaderMenu(page).locator(`[data-testid="leader-entry"][data-id="${id}"]`);

test.describe('the leader menu', () => {
  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1280, height: 800 });
    await waitForSession(page, '/?auto-session');
    await textarea(page).focus();
  });
  const temps: TestTempDir[] = [];
  test.afterEach(async () => {
    await closeAllSessions().catch(() => {});
    // After the sessions: the program a terminal ran lives in it, or writes there.
    for (const d of temps.splice(0)) {
      try { d.dispose(); } catch { /* a program still exiting holds it on Windows; the run's root goes with the run */ }
    }
  });

  test('the leader shows the menu after a pause, and a nested key runs its command', async ({ page }) => {
    await page.keyboard.press(LEADER);
    await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
    await shot(page, 'menu-root');
    await page.keyboard.press((await entry(page, '+view').getAttribute('data-key'))!);
    await expect(page.getByTestId('leader-crumbs')).toContainText('view');
    await shot(page, 'menu-group');

    const before = await collapsed(page);
    // Its own key inside the group; a command promoted to the top keeps its place in the group too.
    await page.keyboard.press((await entry(page, 'sidebar:toggle-collapse').getAttribute('data-key'))!);
    await expect(leaderMenu(page)).toHaveCount(0);
    await expect.poll(() => collapsed(page)).toBe(!before);
    await runLeader(page, 'view', 'sidebar:toggle-collapse');
    await expect.poll(() => collapsed(page)).toBe(before);
    await expect(textarea(page), 'the keyboard stayed where it was').toBeFocused();
  });

  test('a sequence typed fast runs without the menu ever appearing', async ({ page }) => {
    const keys = await leaderKeys(page, 'view', 'sidebar:toggle-collapse');
    const before = await collapsed(page);
    await page.evaluate(() => {
      const w = window as unknown as { __menuSeen: boolean };
      w.__menuSeen = false;
      new MutationObserver(() => {
        if (document.querySelector('[data-testid="leader-menu"]')) w.__menuSeen = true;
      }).observe(document.body, { childList: true, subtree: true });
    });
    await typeLeader(page, keys);
    await expect.poll(() => collapsed(page)).toBe(!before);
    await page.waitForTimeout(700);
    expect(await page.evaluate(() => (window as unknown as { __menuSeen: boolean }).__menuSeen)).toBe(false);
    await typeLeader(page, keys);
    await expect.poll(() => collapsed(page)).toBe(before);
  });

  test('Backspace goes up a level, Esc and the leader cancel, and a key bound to nothing says so', async ({ page }) => {
    await page.keyboard.press(LEADER);
    await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
    await page.keyboard.press((await entry(page, '+pane').getAttribute('data-key'))!);
    await expect(page.getByTestId('leader-crumbs')).toContainText('pane');
    await page.keyboard.press('Backspace');
    await expect(page.getByTestId('leader-crumbs')).not.toContainText('pane');
    await page.keyboard.press('0');
    await expect(page.getByTestId('leader-missed')).toContainText('Nothing on 0');
    await page.keyboard.press('Backspace');
    await expect(leaderMenu(page)).toHaveCount(0);

    for (const cancel of ['Escape', LEADER]) {
      await page.keyboard.press(LEADER);
      await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
      await page.keyboard.press(cancel);
      await expect(leaderMenu(page)).toHaveCount(0);
    }
    await page.keyboard.press(LEADER);
    await leaderMenu(page).locator('[data-panel-close]').click();
    await expect(leaderMenu(page)).toHaveCount(0);
    await expect(textarea(page)).toHaveValue('');
  });

  test('in a terminal, Ctrl+B and a doubled leader reach the program, and the menu keys never do', async ({ page }) => {
    test.setTimeout(90_000);
    const script = path.resolve(process.cwd(), 'fixtures/mock-key-recorder.cjs').replace(/\\/g, '/');
    const tmp = testTempDir('leader');
    temps.push(tmp);
    const log = tmp.file('keys.log').replace(/\\/g, '/');
    const keys = await leaderKeys(page, 'view', 'sidebar:toggle-collapse');
    await textarea(page).fill(`/x node "${script}" "${log}"`);
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toContainText('recorder-up', { timeout: 45_000 });
    await focusXterm(page);
    // Without the terminal's own reports (focus, cursor position), which are not typing.
    const got = () => (fs.existsSync(log) ? fs.readFileSync(log, 'latin1') : '').replace(/\x1b\[[0-9;?>]*[A-Za-z~]/g, '');

    await page.keyboard.press('Control+b');
    await expect.poll(got).toBe('\x02');
    await page.keyboard.press(LEADER);
    await page.keyboard.press(LEADER);
    await expect.poll(got).toBe("\x02'");

    const before = await collapsed(page);
    await typeLeader(page, keys);
    await expect.poll(() => collapsed(page)).toBe(!before);
    await page.keyboard.press(LEADER);
    await expect(leaderMenu(page)).toBeVisible({ timeout: 5_000 });
    await shot(page, 'menu-over-terminal');
    await page.keyboard.press('0');
    await page.keyboard.press('Escape');
    await typeLeader(page, keys);
    await expect.poll(() => collapsed(page)).toBe(before);
    await page.keyboard.press('z');
    await expect.poll(got).toBe("\x02'z");
    await page.keyboard.press('Control+c');
  });

  test('the key sheet and Re-optimize open from the tree, and close without changing anything', async ({ page }) => {
    await runLeader(page, 'system', 'leader:cheatsheet');
    const sheet = page.getByTestId('leader-cheatsheet');
    await expect(sheet).toBeVisible();
    await expect(sheet).toContainText('+pane');
    await shot(page, 'cheatsheet');
    await page.emulateMedia({ media: 'print' });
    await shot(page, 'cheatsheet-print');
    await page.emulateMedia({ media: 'screen' });
    await page.keyboard.press('Escape');
    await expect(sheet).toHaveCount(0);

    await runLeader(page, 'system', 'leader:reoptimize');
    const dialog = page.getByTestId('leader-reoptimize');
    await expect(dialog).toBeVisible();
    await shot(page, 'reoptimize');
    await dialog.locator('[data-panel-close]').click();
    await expect(dialog).toHaveCount(0);
  });
});
