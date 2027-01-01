// e2e: linux
/**
 * Split panes: Ctrl+Alt+S shows a second terminal of the same desktop beside the foreground one.
 * Clicking a pane makes it the foreground (the target of the command input); the marker run in
 * each lands in its own pane.
 */
import { test, expect } from '../fixtures/shared';
import { addTerminalBeside, leaveOneShell, readXtermContent, resetAppState, textarea, runCommand } from '../fixtures';

/** The rail starts folded after a reload; unfold the active desktop so its process rows exist. */
async function unfoldActiveDesktop(page: import('@playwright/test').Page) {
  const selected = '[role="treeitem"][aria-selected="true"]';
  await expect(async () => {
    const folded = page.locator(`${selected}[aria-expanded="false"]`);
    if (await folded.count()) {
      await folded.first().focus();
      await page.keyboard.press('ArrowRight');
    }
    await expect(page.locator(`${selected}[aria-expanded="true"]`)).toHaveCount(1, { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
}

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// A header's Split right / Split down opens a terminal TILE in the new half, in front and focused.
// resetAppState cannot take that back (its Ctrl+Alt+S toggles a desktop split, and a terminal in
// front disables the command input it then waits for), so the next test's reset failed on it. End
// the tiles a test opened, which takes their split with them.
test.afterEach(async ({ localPage: page }) => {
  await unfoldActiveDesktop(page);
  const tiles = page.locator('.children[data-active] [data-testid="process-row"][data-process-type="pty"]');
  // Ended the way a tile's Close does (desktopStore.killProcess), not by a middle-click on its rail row:
  // that row also starts a drag on pointerdown, and a click landing while the tile was still spawning
  // left it open.
  await endAll(page, tiles, 30_000);
});

/**
 * Ends every process `rows` lists on the active desktop, the way their Close does, without the
 * question. Each attempt re-reads the rows: the page has been seen to navigate under the evaluate
 * (run 20261210-154055, "Execution context was destroyed"), and restore brings the rows back.
 */
async function endAll(page: import('@playwright/test').Page, rows: import('@playwright/test').Locator, timeout: number) {
  await expect(async () => {
    await page.waitForLoadState('domcontentloaded');
    await unfoldActiveDesktop(page);
    const ids = (await rows.evaluateAll((els) => els.map((r) => r.getAttribute('data-process-id'))))
      .filter((id): id is string => !!id);
    if (ids.length > 0) {
      await page.evaluate(async (pids) => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktopId: string | null; killProcess(desktopId: string, processId: string): void };
        };
        for (const pid of pids) ds.desktopStore.killProcess(ds.desktopStore.activeDesktopId!, pid);
      }, ids);
    }
    await expect(rows).toHaveCount(0, { timeout: 5_000 });
  }).toPass({ timeout });
}

// The worker page outlives this file, and these tests leave Desktop 1 with the terminals they added
// and a split across two of them. The next spec on the page then saw the other pane's blocks as
// executions of ITS desktop (ssh-output-routing: "local desktop A should have no executions").
// End what was added and leave one terminal, unsplit.
// Before as well: the split is made with the desktop's NEXT process, so terminals an earlier spec left on this
// page (focus, dock-columns) took the place of the one these tests add.
test.beforeAll(async ({ localPage: page }) => {
  test.setTimeout(120_000);
  await leaveOneShell(page);
});
test.afterAll(async ({ localPage: page }) => {
  test.setTimeout(120_000);
  await leaveOneShell(page);
  await expect(page.locator('.desktop-content:not(.hidden) [data-testid="split-panes"]')).toHaveCount(0, { timeout: 5_000 });
});

/** The terminal pane, clicked: it has the keyboard, and the console (the left pane) is the unfocused one. */
async function focusTerminalPane(page: import('@playwright/test').Page) {
  await page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-split') }).click({ position: { x: 20, y: 60 } });
  await expect(page.getByTestId('pane-split')).toHaveClass(/focused/);
}

test('a split shows both terminals, and a click moves the input between them', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addTerminalBeside(page);

  await page.keyboard.press('Control+Alt+s');
  const panes = page.getByTestId('split-panes');
  await expect(panes).toBeVisible({ timeout: 5_000 });
  await expect(page.getByTestId('pane-main')).toContainText('LEFT_MARK');
  await focusTerminalPane(page);
  await page.keyboard.type('echo RIGHT_MARK\n');
  await expect.poll(() => readXtermContent(page), { timeout: 15_000 }).toContain('RIGHT_MARK');
  await expect(page.getByTestId('pane-main')).not.toContainText('RIGHT_MARK');

  // The right pane has the keyboard; click the left one.
  // An unfocused pane may be drawn as a glance (live panes, 4f9d61ef): its blocks stay mounted but
  // hidden, so the click goes to the pane's column, which is what takes the pointer.
  await page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-main') }).click({ position: { x: 10, y: 10 } });
  await expect(page.getByTestId('pane-main')).toHaveClass(/focused/);
  await runCommand(page, 'echo LEFT_AGAIN');
  await expect(page.getByTestId('pane-main')).toContainText('LEFT_AGAIN');
  await expect(page.getByTestId('pane-split')).not.toContainText('LEFT_AGAIN');

  await page.keyboard.press('Control+Alt+s');
  await expect(panes).toHaveCount(0, { timeout: 5_000 });
});

test('a shell shown alone has a header, and its Split right opens a terminal beside it', async ({ localPage: page }) => {
  await runCommand(page, 'echo ALONE_MARK');
  await expect(page.getByTestId('split-panes')).toHaveCount(0);
  const header = page.locator('.desktop-content:not(.hidden) [data-testid="lone-pane-title"]');
  await expect(header).toBeVisible({ timeout: 10_000 });
  const shell = await header.getAttribute('data-process-id');
  await header.hover();
  await header.getByTestId('pane-title-split-right').click();
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 30_000 });
  await expect(page.getByTestId('pane-main')).toContainText('ALONE_MARK');
  // The shell is on the left; the new terminal, focused, on the right.
  expect(await page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-main') }).getAttribute('data-process-id')).toBe(shell);
  await expect(page.getByTestId('pane-split')).toHaveClass(/focused/);
});

test('the arrow beside the splits offers what to start, and the header buttons stay drawn under the open menu', async ({ localPage: page }) => {
  const header = page.locator('.desktop-content:not(.hidden) [data-testid="lone-pane-title"]');
  await expect(header).toBeVisible({ timeout: 10_000 });
  await header.hover();
  await header.getByTestId('pane-title-start-menu').click();
  const below = page.getByTestId('pane-start-terminal-down');
  await expect(page.getByTestId('pane-start-items').getByRole('menuitem')).toHaveCount(6);
  // The pointer and the focus are both in the menu now, away from the header that reveals the buttons.
  await below.hover();
  await expect(header.locator('.pane-split-buttons')).toHaveCSS('opacity', '1');
  // Its wrapper in the title row is revealed the same way, and hides them just as well.
  await expect(header.locator('.hover-row')).toHaveCSS('opacity', '1');

  await below.click();
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 30_000 });
  await expect(page.getByTestId('pane-start-items')).toHaveCount(0);
  await expect(page.getByTestId('pane-split')).toHaveClass(/focused/);
});

test('a pane header splits THAT pane: Split down opens a new terminal below it, focused', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addTerminalBeside(page);
  await page.keyboard.press('Control+Alt+s');
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 5_000 });
  await focusTerminalPane(page);

  // The LEFT pane's header, not the focused (right) one: the split goes where it was pressed.
  const left = page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-main') });
  const leftId = await left.getAttribute('data-process-id');
  const leftBox = (await left.boundingBox())!;
  await left.getByTestId('pane-title-split-down').click();

  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '3', { timeout: 30_000 });
  // The new pane is a terminal tile under the left one, with the left pane's width, and in front.
  const fresh = page.locator('[data-testid="layout-pane"]').filter({ has: page.locator('.pane.focused') });
  await expect(fresh).toHaveCount(1);
  expect(await fresh.getAttribute('data-process-id')).not.toBe(leftId);
  // Measured against the left pane as it is NOW: the columns' widths follow focus, so the column the
  // focused new pane sits in widens as it takes the focus. Same column (x and width), below it, and the
  // left pane gave up height for it.
  await expect.poll(async () => {
    const b = (await fresh.boundingBox())!;
    const l = (await left.boundingBox())!;
    return Math.abs(b.x - l.x) < 4 && b.y >= l.y + l.height - 4 && Math.abs(b.width - l.width) < 8
      && l.height < leftBox.height - 20;
  }, { timeout: 10_000 }).toBe(true);
});

// The command input is a console's, and hidden while a program's pane is in front: the chord blurred the terminal and
// focused a hidden input, so the keyboard was nowhere.
test('Ctrl+Shift+Tab goes from a program pane to the command input, and what is typed runs there', async ({ localPage: page }) => {
  await runCommand(page, 'echo CONSOLE_MARK');
  await textarea(page).fill('top');
  await textarea(page).press('Control+Enter');
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 30_000 });
  await focusTerminalPane(page);

  await page.keyboard.press('Control+Shift+Tab');
  await expect(textarea(page)).toBeFocused({ timeout: 10_000 });
  await page.keyboard.type('echo BACK_IN_CONSOLE');
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('pane-main')).toContainText('BACK_IN_CONSOLE', { timeout: 15_000 });
  await expect(page.getByTestId('split-panes'), 'the program lost its pane').toHaveAttribute('data-pane-count', '2');
});

// The program's row has no place in the console's order and was sorted last, so every result counted as an older one.
test('the newest result stays open in a console beside a program pane', async ({ localPage: page }) => {
  await runCommand(page, 'echo OLDER_MARK');
  await textarea(page).fill('top');
  await textarea(page).press('Control+Enter');
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 30_000 });
  await page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-main') }).click({ position: { x: 10, y: 10 } });
  await runCommand(page, 'echo NEWEST_MARK');

  const blocks = page.getByTestId('pane-main').locator('.execution-block');
  await expect(blocks.filter({ hasText: 'NEWEST_MARK' }).locator('.content')).toBeVisible({ timeout: 10_000 });
  await expect(blocks.filter({ hasText: 'NEWEST_MARK' }).locator('.content')).not.toHaveClass(/collapsed/);
  await expect(blocks.filter({ hasText: 'OLDER_MARK' }).locator('.content.collapsed')).toHaveCount(1);
});

test('a pane dragged by its title onto another pane\'s bottom band goes below it, with a preview while it is held', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addTerminalBeside(page);
  await page.keyboard.press('Control+Alt+s');
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2', { timeout: 5_000 });

  const left = page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-main') });
  const right = page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-split') });
  const leftId = await left.getAttribute('data-process-id');
  const rightId = await right.getAttribute('data-process-id');

  // The title's grip is any part of it that is not one of its buttons. An unfocused pane is drawn as a narrow glance,
  // and its title's controls, shown on hover, covered the fixed spot this pressed (it went to "Split right").
  await left.getByTestId('pane-title').hover();
  const grip = await left.getByTestId('pane-title').evaluate((el) => {
    const r = el.getBoundingClientRect();
    const y = r.top + r.height / 2;
    for (let x = r.left + 4; x < r.right - 4; x += 4) {
      const hit = document.elementFromPoint(x, y);
      if (hit && el.contains(hit) && !hit.closest('button, a, input, [role="button"]')) return { x, y };
    }
    return null;
  });
  expect(grip, 'the pane title has no spot to grab that is not a button').not.toBeNull();
  await page.mouse.move(grip!.x, grip!.y);
  await page.mouse.down();
  await page.mouse.move(grip!.x + 30, grip!.y + 10, { steps: 5 });
  await expect(page.getByTestId('process-drag-ghost')).toBeVisible();
  // Measured once the drag is under way: a put-away dock comes out as its strip while a process is in
  // hand (DockSidebar `dropOnly`), beside the panes, so the right pane is narrower than before the
  // press and its old bottom-centre can be on the dock.
  let prev = '';
  await expect.poll(async () => {
    const now = JSON.stringify(await right.boundingBox());
    const settled = now === prev;
    prev = now;
    return settled;
  }, { timeout: 5_000, intervals: [300] }).toBe(true);
  const target = (await right.boundingBox())!;
  await page.mouse.move(target.x + target.width / 2, target.y + target.height - 10, { steps: 12 });
  const preview = page.getByTestId('pane-drop-preview');
  await expect(preview).toHaveAttribute('data-zone', 'bottom');
  await expect(preview).toHaveAttribute('data-target', rightId!);
  await page.mouse.up();
  await expect(preview).toHaveCount(0);

  // Still two panes, now stacked: the dragged one under the other, full width (tmux join-pane -v).
  await expect(page.getByTestId('split-panes')).toHaveAttribute('data-pane-count', '2');
  const moved = page.locator(`[data-testid="layout-pane"][data-process-id="${leftId}"]`);
  const stays = page.locator(`[data-testid="layout-pane"][data-process-id="${rightId}"]`);
  await expect.poll(async () => {
    const a = (await moved.boundingBox())!;
    const b = (await stays.boundingBox())!;
    return a.y > b.y + 20 && Math.abs(a.x - b.x) < 4;
  }, { timeout: 10_000 }).toBe(true);
});

test('the divider resizes the panes, and the split and its width survive a reload', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addTerminalBeside(page);
  await page.keyboard.press('Control+Alt+s');
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 5_000 });

  const handle = page.getByTestId('split-handle');
  // Measure the pane's COLUMN: an unfocused pane may be drawn as a glance (live panes), its blocks
  // hidden (display:none) so the pane itself has no box — the column is what the divider sizes.
  const widthOf = async (id: string) =>
    (await page.getByTestId('layout-pane').filter({ has: page.getByTestId(id) }).boundingBox())!.width;
  const before = await widthOf('pane-main');
  await handle.focus();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowRight');
  await expect.poll(() => widthOf('pane-main')).toBeGreaterThan(before + 20);

  // The process in front (the console, the left pane): a split is drawn only while the desktop's foreground is
  // one of its panes.
  const front = await page.getByTestId('layout-pane').filter({ has: page.getByTestId('pane-main') })
    .getAttribute('data-process-id');
  await page.reload();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const shown = await page.getByTestId('split-panes').waitFor({ state: 'visible', timeout: 10_000 }).then(() => true, () => false);
  if (!shown) {
    await unfoldActiveDesktop(page);
    await page.locator(`.children[data-active] [data-testid="process-row"][data-process-id="${front}"]`).click();
  }
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('pane-main')).toContainText('LEFT_MARK');
  expect(await widthOf('pane-main')).toBeGreaterThan(before + 20);
});

test('the window never scrolls sideways: splits, several terminals and a narrowed window', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addTerminalBeside(page);
  await addTerminalBeside(page);
  await runCommand(page, "'W' * 600");
  await page.keyboard.press('Control+Alt+s');
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 5_000 });

  const original = page.viewportSize();
  // Narrow the window the way a tablet's restore, a rotation or the dock opening does: the
  // terminals were fitted to the wider room and must not hold the shell at that width.
  const narrow = 900;
  await page.setViewportSize({ width: narrow, height: original?.height ?? 800 });
  try {
    // Programmatic focus moves were what panned an overflowing shell; drive a few.
    // Through the panes' columns: an unfocused pane may be a glance, its blocks hidden (no box).
    const column = (id: string) => page.getByTestId('layout-pane').filter({ has: page.getByTestId(id) });
    await column('pane-split').click({ position: { x: 10, y: 10 } });
    await column('pane-main').click({ position: { x: 10, y: 10 } });
    await textarea(page).focus();

    const probe = () => page.evaluate(() => {
      const de = document.documentElement;
      const panned = ['#app', '.app', '.content', '.main'].filter((sel) => {
        const el = document.querySelector<HTMLElement>(sel);
        return !!el && el.scrollLeft !== 0;
      });
      return {
        fits: de.scrollWidth <= window.innerWidth,
        scrollX: window.scrollX,
        panned,
        // `.main` takes the row's width rather than its widest terminal's, so nothing beside it
        // (the dock) is pushed off the edge.
        mainInside: document.querySelector('.main')!.getBoundingClientRect().right <= window.innerWidth
      };
    });
    await expect.poll(probe).toEqual({ fits: true, scrollX: 0, panned: [], mainInside: true });
  } finally {
    if (original) await page.setViewportSize(original);
  }
});
