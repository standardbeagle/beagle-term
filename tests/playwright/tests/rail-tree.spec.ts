// e2e: linux
/**
 * The rail's "Open desktops" tree (spec v11 §4.1, §4.3, §5.1, §5.3): child rows under each
 * desktop, the keyboard tree, and the close toast that says what kept running.
 *
 * Each test builds its own second desktop; the shared page is reset between them.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { runLeader } from '../fixtures/leader';
import {
  resetAppState,
  textarea,
  tabs,
  activeTab,
  sessionsList,
  clickNewDesktop,
  addTerminalBeside,
} from '../fixtures';

test.beforeEach(async ({ localPage }) => {
  localPage.removeAllListeners('dialog');
  await resetAppState(localPage);
});

test.afterEach(async ({ localPage }) => {
  localPage.removeAllListeners('dialog');
});

/** Create a desktop and connect it locally, so it has a shell (a child row) and a command input. */
async function addConnectedDesktop(page: Page): Promise<void> {
  const before = await tabs(page).count();
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(before + 1, { timeout: 5_000 });
  const picker = page.locator('.desktop-content:not(.hidden) .autocomplete-input');
  if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await picker.fill('local');
    await picker.press('Enter');
  }
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

const tree = (page: Page) => sessionsList(page);
const group = (page: Page, desktopId: string) => tree(page).locator(`[role="group"][data-desktop-id="${desktopId}"]`);
const childRows = (page: Page) => tree(page).locator('[role="treeitem"][aria-level="2"]');
const focusedRowKey = (page: Page) =>
  page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.rowKey ?? null);
const idOf = async (row: ReturnType<Page['locator']>) =>
  ((await row.getAttribute('data-row-key')) ?? '').replace(/^desktop:/, '');

test('child rows: each desktop expands into what runs on it, and a child opens its own desktop', async ({ localPage: page }) => {
  await addConnectedDesktop(page);
  const first = tabs(page).nth(0);
  const second = tabs(page).nth(1);
  const firstId = await idOf(first);
  const secondId = await idOf(second);

  await expect(tree(page)).toHaveAttribute('role', 'tree');
  await expect(tree(page)).toHaveAttribute('aria-label', 'Open desktops');

  // The chevron is the mouse path to children; the row itself only activates.
  // A spec that ran earlier in this worker's page may have left a desktop unfolded (expansion
  // survives on the page); fold it, so what follows proves the chevron unfolds it.
  for (const row of [first, second]) {
    await expect(row).toHaveAttribute('aria-expanded', /^(true|false)$/, { timeout: 10_000 });
    if ((await row.getAttribute('aria-expanded')) === 'true') {
      await row.hover();
      await row.locator('.chev').dispatchEvent('mousedown');
    }
    await expect(row).toHaveAttribute('aria-expanded', 'false');
  }
  for (const row of [first, second]) {
    await row.hover();
    await row.locator('.chev').dispatchEvent('mousedown');
    await expect(row).toHaveAttribute('aria-expanded', 'true');
  }

  // Two groups, each owned by its desktop, each holding that desktop's shell.
  for (const [row, id] of [[first, firstId], [second, secondId]] as const) {
    const g = group(page, id);
    await expect(g).toHaveCount(1);
    await expect(row).toHaveAttribute('aria-owns', (await g.getAttribute('id'))!);
    await expect(g.locator('[role="treeitem"][data-kind="process"]').first()).toBeVisible();
  }
  // Child rows are never desktops: `.tab-bar .tab` still counts desktops only.
  await expect(tabs(page)).toHaveCount(2);
  expect(await childRows(page).count()).toBeGreaterThanOrEqual(2);

  // The second desktop is open; a click on the first desktop's child opens the first desktop.
  await expect(second).toHaveClass(/active/);
  await group(page, firstId).locator('[role="treeitem"][data-kind="process"]').first().click();
  await expect(first).toHaveClass(/active/);
  await expect(textarea(page)).toBeFocused();

  // Expansion is the rail's state, not the DOM's: it survives collapsing the rail.
  await runLeader(page, 'view', 'sidebar:toggle-collapse');
  await expect(childRows(page)).toHaveCount(0);
  await runLeader(page, 'view', 'sidebar:toggle-collapse');
  await expect(group(page, firstId)).toHaveCount(1);
  await expect(group(page, secondId)).toHaveCount(1);
});

test('keyboard tree: Ctrl+Shift+B enters, arrows walk, Enter opens and leaves, Ctrl+Shift+B returns', async ({ localPage: page }) => {
  await addConnectedDesktop(page);
  const first = tabs(page).nth(0);
  const second = tabs(page).nth(1);
  const firstId = await idOf(first);
  await expect(second).toHaveClass(/active/);

  // Ctrl+Shift+B returns to the rail's LAST focused row (§5.1 rule 3), and the shared page keeps
  // that from earlier tests — so make it this desktop's row: a click on it activates it and
  // sends focus to the command input.
  await second.click();
  await expect(textarea(page)).toBeFocused();
  // From the command input into the rail: that row takes focus (one tab stop).
  await page.keyboard.press('Control+Shift+B');
  await expect(second).toBeFocused();
  await expect(second).toHaveAttribute('tabindex', '0');
  await expect(first).toHaveAttribute('tabindex', '-1');

  // Home to the first desktop. Expansion is the rail's own state and an earlier test on this
  // page may have left it open, so Left collapses it first; then Right expands, Right enters a
  // child, and Left (below) returns.
  await page.keyboard.press('Home');
  await expect(first).toBeFocused();
  await page.keyboard.press('ArrowLeft');
  await expect(first).toHaveAttribute('aria-expanded', 'false');
  await page.keyboard.press('ArrowRight');
  await expect(first).toHaveAttribute('aria-expanded', 'true');
  await page.keyboard.press('ArrowRight');
  expect(await focusedRowKey(page)).toMatch(/^(process|terminal|agent|task):/);
  const child = await focusedRowKey(page);

  // Rule 1: Ctrl+W on a child closes nothing — not the child, not the active desktop.
  await page.keyboard.press('Control+w');
  await expect(tabs(page)).toHaveCount(2);
  // The notice is once per page session, so a retried run on the shared page sees none.
  await expect.soft(page.getByTestId('rail-toast')).toContainText('Ctrl+W closes a desktop');
  expect(await focusedRowKey(page)).toBe(child);
  // Ctrl+arrows are consumed on a row: no desktop switch.
  await page.keyboard.press('Control+ArrowDown');
  await expect(second).toHaveClass(/active/);

  await page.keyboard.press('ArrowLeft');
  await expect(first).toBeFocused();

  // Ctrl+Enter opens and stays in the rail.
  await page.keyboard.press('Control+Enter');
  await expect(first).toHaveClass(/active/);
  await expect(first).toBeFocused();

  // Down past the children to the second desktop; Enter opens it and moves to its input.
  await page.keyboard.press('End');
  await expect(second).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(second).toHaveClass(/active/);
  await expect(textarea(page)).toBeFocused();

  // Ctrl+Shift+B returns to the same row; again, back to the input.
  await page.keyboard.press('Control+Shift+B');
  await expect(second).toBeFocused();
  await page.keyboard.press('Control+Shift+B');
  await expect(textarea(page)).toBeFocused();

  // Esc leaves the rail the same way.
  await page.keyboard.press('Control+Shift+B');
  await expect(second).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(textarea(page)).toBeFocused();

  // Delete on a background desktop row closes THAT desktop, not the open one.
  await page.keyboard.press('Control+Shift+B');
  await page.keyboard.press('Home');
  await expect(first).toBeFocused();
  await page.keyboard.press('Delete');
  await expect(tabs(page)).toHaveCount(1);
  await expect(activeTab(page)).not.toHaveAttribute('data-row-key', `desktop:${firstId}`);
});

test('close toast: names the desktop and what kept running, Undo brings it back', async ({ localPage: page }) => {
  await addConnectedDesktop(page);
  const second = tabs(page).nth(1);
  const name = (await second.locator('.tab-name').textContent())?.trim() ?? '';

  // Something running on the desktop being closed.
  const ta = textarea(page);
  await ta.fill('Start-Sleep -Seconds 120');
  await ta.press('Enter');
  await expect(ta).toHaveAttribute('placeholder', /Running/, { timeout: 30_000 });

  await second.hover();
  await second.locator('.tab-close').dispatchEvent('mousedown');
  await expect(tabs(page)).toHaveCount(1);

  const toast = page.getByTestId('rail-toast');
  await expect(toast).toBeVisible();
  await expect(toast).toContainText(`Closed "${name}"`);
  await expect(toast).toContainText(/keeps? working/);
  // Read once through the rail's live region.
  await expect(page.getByTestId('rail-live')).toContainText(`Closed "${name}"`);

  // Not open here says what was running when it closed.
  const detachedRow = page.locator('.detached-meta').filter({ hasText: /closed .* · .*was working/ });
  await expect(detachedRow.first()).toBeVisible({ timeout: 5_000 });

  await toast.getByRole('button', { name: 'Undo' }).click();
  await expect(tabs(page)).toHaveCount(2, { timeout: 15_000 });
  await expect(toast).toHaveCount(0);
});

// ── Dragging (the SortableList gesture, shared through utils/pointer-drag.ts) ──────────────────

const block = (page: Page, desktopId: string) => tree(page).locator(`[data-desktop-block="${desktopId}"]`);

/** Mouse-drags from `from` to (x, y), in small steps so the 5px slop is crossed on the way. */
async function mouseDragTo(page: Page, from: ReturnType<Page['locator']>, x: number, y: number): Promise<void> {
  const box = (await from.boundingBox())!;
  await page.mouse.move(box.x + 40, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(x, y, { steps: 12 });
}

test('drag: a desktop reorders by its row, a process row moves to another desktop, and a touch hold drags', async ({ localPage: page }) => {
  await addConnectedDesktop(page);
  const { console: consoleId, terminal: processId } = await addTerminalBeside(page);
  const idAt = async (n: number) => idOf(tabs(page).nth(n));
  const order = async () => [await idAt(0), await idAt(1)];
  const firstId = await idAt(0);
  const secondId = await idAt(1);
  await expect(tabs(page).nth(1)).toHaveClass(/active/);

  // The first desktop, dropped on the lower part of the second's block, goes below it. Nothing is
  // sent until release, and release is not a click: the dragged desktop is not opened by it.
  let to = (await block(page, secondId).boundingBox())!;
  await mouseDragTo(page, tabs(page).nth(0), to.x + 40, to.y + to.height * 0.85);
  await expect(page.locator('.sidebar .tab.dragging')).toHaveCount(1);
  await page.mouse.up();
  await expect.poll(order).toEqual([secondId, firstId]);
  await expect(page.locator('.sidebar .tab.dragging')).toHaveCount(0);
  await expect(tree(page).locator(`[data-row-key="desktop:${firstId}"]`)).not.toHaveClass(/active/);

  // A terminal of the open desktop, dropped on the other desktop's row, moves there running.
  const openRow = tree(page).locator(`[data-row-key="desktop:${secondId}"]`);
  if ((await openRow.getAttribute('aria-expanded')) !== 'true') {
    await openRow.hover();
    await openRow.locator('.chev').dispatchEvent('mousedown');
  }
  const row = (id: string) => group(page, secondId).locator(`[data-testid="process-row"][data-process-id="${id}"]`);
  const proc = row(processId);
  await expect(proc).toBeVisible({ timeout: 10_000 });
  const firstRow = tree(page).locator(`[data-row-key="desktop:${firstId}"]`);
  const onto = (await firstRow.boundingBox())!;
  // The console stays on its desktop, so no other desktop offers to take it.
  await mouseDragTo(page, row(consoleId), onto.x + 40, onto.y + onto.height / 2);
  await expect(row(consoleId)).toHaveClass(/dragging/);
  await expect(firstRow).not.toHaveAttribute('data-drop-target', 'true');
  await page.mouse.up();
  await expect(row(consoleId)).toHaveCount(1);

  await mouseDragTo(page, proc, onto.x + 40, onto.y + onto.height / 2);
  await expect(firstRow).toHaveAttribute('data-drop-target', 'true');
  await page.mouse.up();
  // It lands under the other desktop, which unfolds to show it, and is listed once.
  await expect(group(page, firstId).locator(`[data-process-id="${processId}"]`)).toHaveCount(1, { timeout: 10_000 });
  await expect(tree(page).locator(`[data-process-id="${processId}"]`)).toHaveCount(1);
  await expect(page.getByTestId('rail-live')).toContainText('Moved');

  // Touch: a press held past the hold time picks the desktop up, and the finger moves it. The shared
  // page has no touch emulation, so the pointer events the gesture listens to are synthesised.
  const from = (await tabs(page).nth(0).boundingBox())!;
  to = (await block(page, firstId).boundingBox())!;
  const touch = { pointerType: 'touch', pointerId: 77, isPrimary: true, button: 0 };
  const x = from.x + 40;
  const startY = from.y + from.height / 2;
  await tabs(page).nth(0).dispatchEvent('pointerdown', { ...touch, clientX: x, clientY: startY });
  await page.waitForTimeout(450);
  await expect(page.locator('.sidebar .tab.dragging')).toHaveCount(1);
  await page.evaluate(({ touch, x, from, to }) => {
    for (let i = 1; i <= 10; i++) {
      window.dispatchEvent(new PointerEvent('pointermove',
        { ...touch, bubbles: true, cancelable: true, clientX: x, clientY: from + ((to - from) * i) / 10 }));
    }
    window.dispatchEvent(new PointerEvent('pointerup', { ...touch, bubbles: true, clientX: x, clientY: to }));
  }, { touch, x, from: startY, to: to.y + to.height - 2 });
  await expect.poll(order).toEqual([firstId, secondId]);
  await expect(page.locator('.sidebar .tab.dragging')).toHaveCount(0);
});
