import { test, expect } from '../fixtures/shared';
import type { BrowserContext, Page } from '@playwright/test';
import {
  leaveOneShell, resetAppState, textarea, runCommand, waitForSession, checkWslFixture, checkWslSessionServer,
  getDefaultWslDistro, xtermContainer, focusXterm, isWindows, statusMenu, closeDockedProcesses,
  hostLabelPattern
} from '../fixtures/index';

/**
 * Docking a started process to the right rail.
 *
 * Docking is a DISPLAY decision, never a lifetime one — the same split the app draws for
 * closing a desktop, disconnecting a widget panel, and detaching an agent session. So the
 * load-bearing assertions here are that a docked process keeps running and comes back whole,
 * not merely that a card appears.
 */

const dockSidebar = (page: Page) => page.locator('aside.dock-sidebar');
const dockCards = (page: Page) => page.locator('aside.dock-sidebar .dock-card');

/**
 * Add a second process to the ACTIVE desktop (not a second desktop). The process taskbar only
 * renders once a desktop has more than one process, and the taskbar is where docking is
 * reached — so every test here needs two.
 */
async function addSecondProcess(page: Page): Promise<number> {
  // The rail unfolds a desktop by itself only when it goes from one process to two, and the
  // unfolded set is not kept across a reload — so after one, a desktop with several processes is
  // folded and has no rows to count or right-click. Unfold it (ArrowRight on its row).
  const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]');
  if (await folded.count()) {
    await folded.first().focus();
    await page.keyboard.press('ArrowRight');
    await expect(page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="true"]')).toHaveCount(1, { timeout: 5_000 });
  }
  // Count first and assert a RELATIVE increase. resetAppState prunes extra desktops but not
  // extra processes within one, so a desktop carries processes over from earlier tests —
  // asserting an absolute count of 2 passes only for whichever test happens to run first.
  const before = await page.locator('.children[data-active] [data-testid="process-row"]').count();

  await statusMenu(page, 'new');

  const autocomplete = page.locator('.autocomplete-input');
  await expect(autocomplete).toBeVisible({ timeout: 5_000 });
  await autocomplete.fill('local');

  // Click the matching entry rather than pressing Enter. Enter picks
  // `filteredItems[selectedIndex]` ONLY while something matches the filter; with an empty
  // list it falls through to onRunCommand, which would silently execute "local" as a shell
  // command and add no process at all.
  const localItem = page.locator('.autocomplete-item').first();
  await expect(localItem).toBeVisible({ timeout: 5_000 });
  await localItem.click();

  // `before` is 0 when the taskbar was hidden (it only renders past one process), so the
  // first added process takes the desktop to two.
  const expected = Math.max(before + 1, 2);
  await expect(page.locator('.children[data-active] [data-testid="process-row"]')).toHaveCount(expected, {
    timeout: 30_000
  });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
    timeout: 30_000
  });
  return expected;
}

/**
 * Empty the rail through the UI. It is persisted through ui:pref, so it survives resetAppState
 * and carries over from the previous test — on any page, since every page shows the same
 * backend-owned desktops. Left alone, the next test starts with a card already docked.
 */
async function emptyDock(page: Page): Promise<void> {
  // resetAppState puts the rail away (hidden, and it stays hidden), and a collapsed strip's cards
  // have no Restore button. Bring the rail out, then expand it.
  const isCollapsed = () => dockSidebar(page).evaluate((el) => el.classList.contains('collapsed')).catch(() => false);
  if ((await dockCards(page).count()) > 0 && (!(await dockSidebar(page).isVisible()) || await isCollapsed())) {
    await statusMenu(page, 'dock');
    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });
    if (await isCollapsed()) await dockSidebar(page).locator('.dock-collapse').click();
    await expect.poll(isCollapsed, { timeout: 5_000 }).toBe(false);
  }
  for (let i = 0; i < 10; i++) {
    const card = dockCards(page).first();
    if (!(await card.isVisible({ timeout: 1_000 }).catch(() => false))) break;
    await card.locator('.dock-restore').click();
  }
  await expect(dockCards(page)).toHaveCount(0, { timeout: 5_000 });
}

/** Dock (or restore) the Nth taskbar process through its context menu. */
async function contextMenuAction(page: Page, nth: number, label: RegExp): Promise<void> {
  await page.locator('.children[data-active] [data-testid="process-row"]').nth(nth).click({ button: 'right' });
  const menu = page.locator('.context-menu');
  await expect(menu).toBeVisible({ timeout: 3_000 });
  await menu.locator('.context-menu-item', { hasText: label }).click();
}

test.describe('Process docking', () => {
  // These tests dock "the first process": a terminal an earlier spec left first goes back into its shell when its
  // card is clicked, and is then no process at all.
  test.beforeAll(async ({ localPage }) => {
    test.setTimeout(120_000);
    await leaveOneShell(localPage);
  });

  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
    // A process left docked would make the context menu offer "Restore from dock" instead.
    await emptyDock(localPage);
  });

  // The worker page outlives this file, and a terminal left docked is still running: its rows and its xterm were
  // the next spec's (focus.spec read it as its own program; split-panes counted five processes for two).
  test.afterAll(async ({ localPage }) => {
    await closeDockedProcesses(localPage);
  });

  test('dock reduces a process to a right-rail card and restore brings it back', async ({
    localPage: page
  }) => {
    test.setTimeout(90_000);

    // The rail does not exist at all until something is docked — an empty chrome column
    // would just be taking space from the terminal.
    await expect(dockCards(page)).toHaveCount(0);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);

    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });
    await expect(dockCards(page)).toHaveCount(1);

    // Same indicator vocabulary as the desktop cards on the left.
    await expect(dockCards(page).first().locator('.state-ring')).toHaveCount(1);

    // Restore removes the card.
    await dockCards(page).first().locator('.dock-restore').click();
    await expect(dockCards(page)).toHaveCount(0, { timeout: 5_000 });
  });

  test('a click on a docked card undocks it: out of the dock, in front, and last in the desktop\'s list — after a reload too', async ({
    localPage: page
  }) => {
    test.setTimeout(120_000);

    await addSecondProcess(page);
    const rows = page.locator('.children[data-active] [data-testid="process-row"]');
    // Dock the FIRST process, so "last" is a move and not where it already was.
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });
    const card = dockCards(page).first();
    const id = await card.getAttribute('data-process-id');
    expect(id).toBeTruthy();

    // The card itself — not the ↗ — is the way back. There is no "look without undocking".
    await card.locator('.dock-name').click();
    await expect(dockCards(page)).toHaveCount(0, { timeout: 5_000 });

    const order = () => rows.evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
    await expect.poll(async () => (await order()).at(-1)).toBe(id);
    await expect(rows.last()).toHaveAttribute('data-foreground', /.*/);

    // The daemon moved its row to the end with the placement: a reload agrees. The page's URL is
    // `?auto-session`, so the reload opens a fresh shell of its own, last; the order that must hold
    // is among the processes that were there before it.
    const known = await order();
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(dockCards(page)).toHaveCount(0);
    const folded = page.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]');
    if (await folded.count()) {
      await folded.first().focus();
      await page.keyboard.press('ArrowRight');
    }
    await expect.poll(async () => (await order()).filter((p) => known.includes(p)).at(-1), { timeout: 15_000 }).toBe(id);
  });

  test('a docked process keeps running and its output survives restore', async ({
    localPage: page
  }) => {
    test.setTimeout(120_000);

    const processCount = await addSecondProcess(page);

    // Produce output on the process we are about to dock, so we can prove the dock did not
    // discard it. Docking must never behave like closing.
    await runCommand(page, 'Write-Output "dock-survives-marker"');
    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(
      'dock-survives-marker',
      { timeout: 15_000 }
    );

    const active = await page
      .locator('.children[data-active] [data-testid="process-row"]')
      .evaluateAll((els) => els.findIndex((e) => e.hasAttribute('data-foreground')));
    await contextMenuAction(page, Math.max(active, 0), /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });

    // Still in the taskbar: docking hides it from the desktop, it does not end it.
    await expect(page.locator('.children[data-active] [data-testid="process-row"]')).toHaveCount(processCount);

    await dockCards(page).first().locator('.dock-restore').click();
    await expect(dockCards(page)).toHaveCount(0, { timeout: 5_000 });

    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText(
      'dock-survives-marker',
      { timeout: 15_000 }
    );
  });

  test('the rail survives a reload', async ({ localPage: page }) => {
    test.setTimeout(120_000);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, {
      timeout: 45_000
    });

    // Persisted through ui:pref, so the rail comes back the way it was left.
    await expect(dockSidebar(page)).toBeVisible({ timeout: 15_000 });
    await expect(dockCards(page)).toHaveCount(1);
  });

  test('docked cards sort by dragging the card or its handle, and the order survives a reload', async ({ localPage: page }) => {
    test.setTimeout(150_000);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);
    await contextMenuAction(page, 1, /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(2, { timeout: 5_000 });
    const ids = () => dockCards(page).evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));
    const [first, second] = await ids();

    // Drag the second card by its body (not the handle) above the first: the whole card is grabbed.
    const box = async (n: number) => (await dockCards(page).nth(n).locator('.dock-name').boundingBox())!;
    let from = await box(1);
    let to = await box(0);
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y - 4, { steps: 10 });
    await expect(dockSidebar(page).locator('.sortable-item.dragging')).toHaveCount(1);
    await page.mouse.up();
    await expect.poll(ids).toEqual([second, first]);
    // Released: nothing is left lifted.
    await expect(dockSidebar(page).locator('.sortable-item.dragging')).toHaveCount(0);

    // The handle on the left drags too.
    const handles = dockSidebar(page).getByTestId('dock-drag-handle');
    await expect(handles).toHaveCount(2);
    from = (await handles.nth(1).boundingBox())!;
    to = (await handles.nth(0).boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y - 4, { steps: 10 });
    await page.mouse.up();
    await expect.poll(ids).toEqual([first, second]);

    // Back to second-first by the keyboard below, from first-second.
    await dockCards(page).last().focus();
    await page.keyboard.press('Alt+ArrowUp');
    await expect.poll(ids).toEqual([second, first]);

    // Alt+Down on the focused card moves it back down; Alt+Up brings it up again.
    await dockCards(page).first().focus();
    await page.keyboard.press('Alt+ArrowDown');
    await expect.poll(ids).toEqual([first, second]);
    await dockCards(page).last().focus();
    await page.keyboard.press('Alt+ArrowUp');
    await expect.poll(ids).toEqual([second, first]);

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(dockCards(page)).toHaveCount(2, { timeout: 15_000 });
    await expect.poll(ids).toEqual([second, first]);
  });

  test('the rail collapses and expands', async ({ localPage: page }) => {
    test.setTimeout(90_000);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });

    const expanded = await dockSidebar(page).evaluate((el) => el.getBoundingClientRect().width);

    await dockSidebar(page).locator('.dock-collapse').click();
    await expect(dockSidebar(page)).toHaveClass(/collapsed/, { timeout: 3_000 });

    // Poll: the rail carries `transition: width 0.15s`, so a synchronous read here samples
    // the pre-click width and reads as "nothing happened".
    await expect
      .poll(async () => dockSidebar(page).evaluate((el) => el.getBoundingClientRect().width), {
        timeout: 5_000
      })
      .toBeLessThan(expanded);

    await dockSidebar(page).locator('.dock-collapse').click();
    await expect(dockSidebar(page)).not.toHaveClass(/collapsed/, { timeout: 3_000 });
  });

  // The drawer's × hides it, and hidden is the user's: a reload, a process docked by another
  // client or new work never brings it back — only the user does (DOCK, or docking something).
  test('the × hides the dock and it stays hidden across a reload until DOCK brings it back', async ({ localPage: page }) => {
    test.setTimeout(90_000);

    await addSecondProcess(page);
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });

    const hide = dockSidebar(page).getByTestId('dock-hide');
    await expect(hide).toHaveAttribute('title', /Hide the dock/);
    await hide.click();
    await expect(dockSidebar(page)).toBeHidden({ timeout: 3_000 });
    // Not a strip either: hidden is hidden, docked cards or not.
    await expect(dockCards(page)).toHaveCount(1);

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(dockCards(page)).toHaveCount(1, { timeout: 15_000 });
    await expect(dockSidebar(page)).toBeHidden();

    await statusMenu(page, 'dock');
    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });
  });

  // The keyboard path (keybindings.svelte.ts dock:send / dock:focus and the `dock` context):
  // Ctrl+Shift+D docks the process in front, Ctrl+Shift+F goes into the dock on the most
  // recently docked card, the arrows walk the cards, and Enter brings one back exactly as a click
  // does — off the dock, in front, last in the desktop's list.
  test('Ctrl+Shift+D docks the focused process; Ctrl+Shift+F, an arrow and Enter bring the other back last', async ({
    localPage: page
  }) => {
    test.setTimeout(120_000);

    await addSecondProcess(page);
    const rows = page.locator('.children[data-active] [data-testid="process-row"]');
    const order = () => rows.evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')));

    // Dock the FIRST process by the menu, so bringing it back by key is a move to the end.
    await contextMenuAction(page, 0, /Dock to right rail/);
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });
    const first = await dockCards(page).first().getAttribute('data-process-id');

    // The process in front has the keyboard (its command input): send it to the dock.
    const front = await rows.evaluateAll((els) => els.find((e) => e.hasAttribute('data-foreground'))?.getAttribute('data-process-id'));
    expect(front).toBeTruthy();
    expect(front).not.toBe(first);
    await textarea(page).focus();
    await page.keyboard.press('Control+Shift+D');
    await expect(dockCards(page)).toHaveCount(2, { timeout: 5_000 });
    await expect(dockCards(page).last()).toHaveAttribute('data-process-id', front!);
    // The keyboard went to what is in front now, not nowhere.
    await expect.poll(() => page.evaluate(() => document.activeElement !== document.body)).toBe(true);

    // Into the dock: the most recently docked card has the keyboard.
    await page.keyboard.press('Control+Shift+F');
    const frontCard = page.locator(`aside.dock-sidebar .dock-card[data-process-id="${front}"]`);
    const firstCard = page.locator(`aside.dock-sidebar .dock-card[data-process-id="${first}"]`);
    await expect(frontCard).toBeFocused({ timeout: 5_000 });
    await expect(frontCard).toHaveAttribute('tabindex', '0');
    await expect(firstCard).toHaveAttribute('tabindex', '-1');

    // Up walks to the other card; Down and Up again prove the walk goes both ways.
    await page.keyboard.press('ArrowUp');
    await expect(firstCard).toBeFocused();
    await page.keyboard.press('ArrowDown');
    await expect(frontCard).toBeFocused();
    await page.keyboard.press('ArrowUp');
    await expect(firstCard).toBeFocused();

    // Enter: the first process leaves the dock, comes to the front, and is LAST in the list.
    await page.keyboard.press('Enter');
    await expect(dockCards(page)).toHaveCount(1, { timeout: 5_000 });
    await expect(dockCards(page).first()).toHaveAttribute('data-process-id', front!);
    await expect.poll(async () => (await order()).at(-1)).toBe(first);
    await expect(rows.last()).toHaveAttribute('data-foreground', /.*/);

    // Esc from the dock goes back without changing anything.
    await page.keyboard.press('Control+Shift+F');
    await expect(frontCard).toBeFocused({ timeout: 5_000 });
    await page.keyboard.press('Escape');
    await expect(frontCard).not.toBeFocused();
    await expect(dockCards(page)).toHaveCount(1);
  });

  // Claude Code uses the Alt+arrow combinations itself (its shells and subagents), Shift+Alt
  // included, so inside a focused terminal they are program input: the app must not dock or enter
  // the dock on them, and the terminal must keep the keyboard.
  test('Alt+Down and Shift+Alt+Down inside a focused terminal are left to the program', async ({
    localPage: page
  }) => {
    test.setTimeout(90_000);

    await textarea(page).fill('/x pwsh -NoLogo -NoProfile');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toContainText('PS', { timeout: 45_000 });
    await focusXterm(page);
    const helper = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .xterm-helper-textarea').last();
    await expect(helper).toBeFocused({ timeout: 5_000 });
    const cards = await dockCards(page).count();

    for (const chord of ['Alt+ArrowDown', 'Shift+Alt+ArrowDown']) {
      await page.keyboard.press(chord);
      await expect(helper).toBeFocused();
      await expect(dockCards(page)).toHaveCount(cards);
    }

    await page.keyboard.type('exit\n');
  });

  // Dragging a full-size process onto the dock (process-drag.svelte.ts): a split pane's title is
  // its handle. The dock is put away here (resetAppState), so it comes out as its strip for the
  // drop, highlights while the pane is over it, and the release docks through dockProcess.
  test('dragging a pane by its title onto the dock docks that process', async ({ localPage: page }) => {
    test.setTimeout(120_000);

    await addSecondProcess(page);
    await page.keyboard.press('Control+Alt+s');
    await expect(page.locator('.desktop-content:not(.hidden) [data-testid="split-panes"]')).toBeVisible({ timeout: 5_000 });
    const pane = page.locator('.desktop-content:not(.hidden) [data-testid="layout-pane"]').first();
    const processId = await pane.getAttribute('data-process-id');
    expect(processId).toBeTruthy();
    const cards = await dockCards(page).count();

    const title = (await pane.getByTestId('pane-title').boundingBox())!;
    await page.mouse.move(title.x + title.width / 2, title.y + title.height / 2);
    await page.mouse.down();
    await page.mouse.move(title.x + title.width / 2 + 30, title.y + title.height / 2 + 10, { steps: 5 });
    await expect(page.getByTestId('process-drag-ghost')).toBeVisible();
    await expect(dockSidebar(page)).toBeVisible({ timeout: 2_000 });
    const dock = (await dockSidebar(page).boundingBox())!;
    await page.mouse.move(dock.x + dock.width / 2, dock.y + dock.height / 2, { steps: 10 });
    await expect(dockSidebar(page)).toHaveAttribute('data-drop-target', 'true');
    await page.mouse.up();

    await expect(dockCards(page)).toHaveCount(cards + 1, { timeout: 5_000 });
    await expect(page.locator(`aside.dock-sidebar .dock-card[data-process-id="${processId}"]`)).toHaveCount(1);
    await expect(page.getByTestId('process-drag-ghost')).toHaveCount(0);
  });

  // The prefix key (prefix-key.svelte.ts): Ctrl+B, then d, docks the process in front — from
  // inside a focused terminal too, where every other app chord stands down.
  test('Ctrl+B then d docks the focused terminal, from inside it, and not the shell around it', async ({
    localPage: page
  }) => {
    test.setTimeout(120_000);

    await addSecondProcess(page);
    const rows = page.locator('.children[data-active] [data-testid="process-row"]');
    const front = await rows.evaluateAll((els) => els.find((e) => e.hasAttribute('data-foreground'))?.getAttribute('data-process-id'));
    expect(front).toBeTruthy();

    // A running program in the front process has the keyboard.
    await textarea(page).fill('/x pwsh -NoLogo -NoProfile');
    await textarea(page).press('Enter');
    await expect(xtermContainer(page)).toContainText('PS', { timeout: 45_000 });
    await focusXterm(page);
    const cards = await dockCards(page).count();

    await page.keyboard.press('Control+b');
    await expect(page.getByTestId('prefix-indicator')).toBeVisible({ timeout: 2_000 });
    await page.keyboard.press('d');
    await expect(page.getByTestId('prefix-indicator')).toHaveCount(0);

    await expect(dockCards(page)).toHaveCount(cards + 1, { timeout: 5_000 });
    await expect(page.locator(`aside.dock-sidebar .dock-card[data-process-id="${front}"]`)).toHaveCount(0);
    await expect(page.locator(`.children[data-active] [data-testid="process-row"][data-process-id="${front}"]`)).toHaveAttribute('data-foreground', /.*/);
  });
});

/**
 * "Couldn't dock htop" on a WSL tab. A terminal started at the prompt is a BLOCK in the
 * PowerShell process's transcript, not a desktop process, and docking was only reachable from the
 * process taskbar — which does not render on a tab with one process. The block's own Dock control
 * promotes it to a docked tile bound to the same running process, on the same host.
 */
test.describe('Docking an inline terminal on a WSL tab', () => {
  test.describe.configure({ mode: 'serial' });

  let wslContext: BrowserContext | undefined;
  let wslPage: Page | undefined;
  let skipReason: string | null = null;
  let wslDistro: string | undefined;

  test.beforeAll(async ({ browser }) => {
    test.setTimeout(240_000);
    if (!isWindows) { skipReason = 'WSL tests only run on Windows'; return; }
    if (!(await checkWslFixture())) { skipReason = 'WSL not available'; return; }
    const distro = await getDefaultWslDistro();
    if (!distro) { skipReason = 'no WSL distro with pwsh installed'; return; }
    wslDistro = distro;
    if (!(await checkWslSessionServer())) { skipReason = 'WSL session server not deployed'; return; }
    wslContext = await browser.newContext();
    wslPage = await wslContext.newPage();
    await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
  });

  test.afterAll(async () => {
    await wslContext?.close();
  });

  test('a running inline terminal docks to the rail and comes back attached to the same process', async () => {
    test.skip(!!skipReason, skipReason ?? '');
    test.setTimeout(180_000);
    const page = wslPage!;
    await resetAppState(page);
    // The local docking tests above leave cards on the same desktops this page shows. They are
    // SHUT DOWN here, never restored: emptyDock's ↗ puts the restored process in front, and the
    // one the local tests leave is a local shell — `/x bash` then ran on THIS computer, beside a
    // WSL tab pushed to the background, and the terminal it drew read `PS C:\...` from the local
    // test's parked `/x pwsh` (measured: foreground `wsl` before the dock was emptied, `local` after).
    await closeDockedProcesses(page);
    await expect(dockCards(page)).toHaveCount(0, { timeout: 10_000 });
    // The proof the command bar is the WSL tab's: the status bar names the FOREGROUND process's host.
    await expect(page.locator('.status-bar .connection-indicator .connection-label'))
      .toHaveText(hostLabelPattern(wslDistro!), { timeout: 10_000 });

    // Other processes on this desktop keep their terminals mounted in parked (hidden) slots, so the
    // shared xterm locator can resolve to one of theirs: only the foreground's unparked slot counts.
    const liveXterm = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .inline-pty .xterm').last();
    const focusLiveXterm = async () => {
      await liveXterm.click({ position: { x: 20, y: 6 } });
      await liveXterm.locator('.xterm-helper-textarea').focus();
    };

    // Docked from the BLOCK, not the taskbar: on a one-process tab the taskbar (and its menu) is
    // not even on screen, and its menu docks desktop processes, which this terminal is not.
    await textarea(page).fill('/x bash');
    await textarea(page).press('Enter');
    await expect(liveXterm).toContainText('$', { timeout: 45_000 });
    await focusLiveXterm();
    await page.keyboard.type('echo dock-wsl-marker');
    await page.keyboard.press('Enter');
    await expect(liveXterm).toContainText('dock-wsl-marker', { timeout: 15_000 });

    const block = page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last();
    // An inline terminal carries the container controls every desktop process does, done to the
    // block — no Split: a terminal's place is the main panel.
    await expect(block.locator('[data-testid="pane-controls"]')).toBeVisible({ timeout: 10_000 });
    await expect(block.locator('[data-testid="pane-split"]')).toHaveCount(0);
    const processIds = () => page.evaluate(async () => {
      const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeDesktop?: { processes: { id: string }[] } };
      };
      return (m.desktopStore.activeDesktop?.processes ?? []).map((p) => p.id);
    });
    const before = await processIds();
    await block.locator('[data-testid="pane-dock"]').click();

    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });
    await expect(dockCards(page)).toHaveCount(1);
    // The prompt stays in front, and the terminal left the transcript without being ended.
    await expect(textarea(page)).toBeEnabled({ timeout: 5_000 });

    // Restore: back INTO the main panel — a block in the shell's transcript again, no tile left —
    // re-attached to the SAME bash, so its screen still has the marker.
    await dockCards(page).first().locator('.dock-restore').click();
    await expect(dockCards(page)).toHaveCount(0, { timeout: 5_000 });
    await expect.poll(processIds, { timeout: 10_000 }).toEqual(before);
    await expect(liveXterm).toContainText('dock-wsl-marker', { timeout: 20_000 });
    // Back from the dock, the keyboard is the terminal's: no click needed before typing
    // (center-focus.svelte.ts — the command bar is hidden while a terminal is in front).
    await expect(
      page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .xterm-helper-textarea').last()
    ).toBeFocused({ timeout: 10_000 });

    await focusLiveXterm();
    await page.keyboard.type('exit\n');
  });
});
