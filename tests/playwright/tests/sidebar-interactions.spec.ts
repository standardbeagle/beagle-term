/**
 * Desktop sidebar: context menu, collapse/resize, reorder, keyboard, activity indicators.
 *
 * Dense by design: a second desktop is the expensive setup here, so each test builds it once and
 * walks every interaction that needs it. A check that does not gate the next step is
 * `expect.soft`; a state change the next step depends on (collapsed before the next toggle, the
 * desktop count before the next right-click) stays a hard `expect`.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  tabs,
  desktopSidebar,
  runCommand,
  clickNewDesktop,
} from '../fixtures';

// Not serial: each test resets its own state, and a serial file skips everything after the first
// failure, which hides the breakages soft assertions exist to report together.

const SOFT = { timeout: 3_000 };

// `localPage` is shared across the tests in this file, so a dialog listener registered by one
// test is still live in the next. Two handlers on one confirm() race: the loser's
// accept()/dismiss() throws "already handled", which poisons the page for every test after it.
// A handler that never fires stays registered, so clear them between tests.
test.beforeEach(async ({ localPage }) => {
  localPage.removeAllListeners('dialog');
  await resetAppState(localPage);
});

test.afterEach(async ({ localPage }) => {
  localPage.removeAllListeners('dialog');
  // The collapse is persisted (ui:pref sidebar.collapsed) and the page is shared: a collapse test
  // that stops half way leaves a rail with no process rows, and every later spec on this page that
  // counts them fails (window-commands, desktop-pty-tile, dock). Leave the rail expanded.
  const sb = desktopSidebar(localPage);
  if (await sb.evaluate((el) => el.classList.contains('collapsed')).catch(() => false)) {
    await localPage.locator('.sidebar .collapse-btn').click().catch(() => {});
    await expect(sb).not.toHaveClass(/collapsed/, { timeout: 3_000 }).catch(() => {});
  }
});

/**
 * After a reload the prefix key (Ctrl+B, then b) is the app's only once the page is back: pressed
 * earlier, Ctrl+B was lost and the `b` was typed into the command input, so the rail stayed
 * collapsed (seen on both Windows E2E boxes, before and after #159). Wait for the input, then press.
 */
async function reloadAndSettle(page: Page): Promise<void> {
  await page.reload();
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

/**
 * Create a desktop AND connect it. `clickNewDesktop` alone leaves the card on the connection
 * picker, which has no `.command-input textarea`; only tests that need a live session need this.
 */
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

async function ensureExpanded(page: Page): Promise<void> {
  const sb = desktopSidebar(page);
  if (await sb.evaluate((el) => el.classList.contains('collapsed'))) {
    await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
    await expect(sb).not.toHaveClass(/collapsed/, { timeout: 3_000 });
  }
}

const menu = (page: Page) => page.locator('.context-menu');
const menuItem = (page: Page, label: string | RegExp) =>
  menu(page).locator('.context-menu-item', { hasText: label });
const tabName = (page: Page, n: number) => tabs(page).nth(n).locator('.tab-name');

async function openMenuOn(page: Page, card: ReturnType<Page['locator']>) {
  await card.click({ button: 'right' });
  await expect(menu(page)).toBeVisible({ timeout: 3_000 });
}

// ── Context menu ────────────────────────────────────────────────────────────

test('context menu: items, Rename, Duplicate, Move to Top, and Close (confirm kept / accepted)', async ({ localPage: page }) => {
  // The six always-present items. "Attach Session" / "Detach" are appended only when a remote
  // connection is live, which depends on what other specs left connected — assert the stable
  // contract, not an exact total.
  await openMenuOn(page, page.locator('.sidebar .tab.active'));
  for (const label of ['Rename', 'Duplicate', 'Close', 'Close All Others', 'Move to Top', 'Move to Bottom']) {
    await expect.soft(menuItem(page, label).first(), `menu has "${label}"`).toBeVisible(SOFT);
  }

  // Rename (gates the later lookups by name).
  await menuItem(page, 'Rename').click();
  const renameInput = page.locator('.tab-rename-input');
  await expect.soft(renameInput, 'inline rename input').toBeVisible(SOFT);
  await renameInput.fill('Renamed Desktop');
  await renameInput.press('Enter');
  await expect.soft(renameInput, 'rename input gone after Enter').not.toBeVisible(SOFT);
  await expect(page.locator('.sidebar .tab.active .tab-name')).toHaveText('Renamed Desktop', SOFT);

  // Duplicate.
  const before = await tabs(page).count();
  await openMenuOn(page, page.locator('.sidebar .tab.active'));
  await menuItem(page, 'Duplicate').click();
  await expect(tabs(page)).toHaveCount(before + 1, { timeout: 5_000 });
  await expect.soft(tabs(page).last().locator('.tab-name'), 'copy is named "(copy)"').toContainText('(copy)', SOFT);

  // Move to Top on the copy.
  const copyName = (await tabs(page).last().locator('.tab-name').textContent()) ?? '';
  await openMenuOn(page, page.locator('.sidebar .tab').nth(before));
  await menuItem(page, 'Move to Top').click();
  await expect.soft(tabName(page, 0), 'Move to Top put the copy first').toHaveText(copyName, SOFT);

  // Close on the desktop with a live session asks first; dismissing keeps it.
  // Exact name: the copy is "Renamed Desktop (copy)", which a substring match also hits.
  const renamed = page
    .locator('.sidebar .tab')
    .filter({ has: page.locator('.tab-name', { hasText: /^Renamed Desktop$/ }) });
  let confirmFired = false;
  page.once('dialog', async (dialog) => {
    confirmFired = true;
    await dialog.dismiss();
  });
  await openMenuOn(page, renamed);
  await menuItem(page, /^Close$/).click();
  await expect.soft(tabs(page), 'dismissing the confirm kept the desktop').toHaveCount(before + 1, SOFT);
  expect.soft(confirmFired, 'Close confirmed because a process was running').toBe(true);
  page.removeAllListeners('dialog');

  // Accepting (or no confirm at all, for a bare desktop) removes it.
  page.once('dialog', (dialog) => dialog.accept());
  await openMenuOn(page, page.locator('.sidebar .tab').filter({ hasText: '(copy)' }));
  await menuItem(page, /^Close$/).click();
  await expect.soft(tabs(page), 'Close removed the desktop').toHaveCount(before, { timeout: 5_000 });
});

// ── Collapse / resize ───────────────────────────────────────────────────────

test('collapse: Ctrl+B b (prefix), the footer button, icons-only view, resize reset, and persistence across reload', async ({ localPage: page }) => {
  const sb = desktopSidebar(page);
  await expect(sb).toBeVisible({ timeout: 3_000 });
  await ensureExpanded(page);
  await expect.soft(page.locator('.sidebar .tab .tab-name').first(), 'expanded shows names').toBeVisible(SOFT);

  // Ctrl+B b (the prefix key, then b) collapses to icons only, and back.
  await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
  await expect(sb).toHaveClass(/collapsed/, { timeout: 3_000 });
  await expect.soft(page.locator('.sidebar .tab .card-initials').first(), 'collapsed shows initials').toBeVisible(SOFT);
  await expect.soft(page.locator('.sidebar .tab .tab-name'), 'collapsed hides names').toHaveCount(0, SOFT);
  await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
  await expect(sb).not.toHaveClass(/collapsed/, { timeout: 3_000 });

  // The footer button does the same.
  await page.locator('.sidebar .collapse-btn').click();
  await expect(sb).toHaveClass(/collapsed/, { timeout: 3_000 });
  await page.locator('.sidebar .collapse-btn').click();
  await expect(sb).not.toHaveClass(/collapsed/, { timeout: 3_000 });

  // Resize by dragging the handle, then double-click resets the width. `.sidebar` carries
  // `transition: width 0.15s`, so a snapshot right after the click reads MID-animation: poll.
  const handle = page.locator('.sidebar .resize-handle');
  // The default width is 264 (RAIL_DEFAULT_WIDTH, spec v11 §7.7; it was 200). A stored width is
  // kept, so the e2e instance — which persisted 200 under the old default — starts wherever an
  // earlier run left it: reset first, then let the width settle, or the handle's box is read
  // mid-animation and the drag starts in the wrong place.
  await handle.dblclick();
  await expect.poll(() => sb.evaluate((el) => Math.round(el.getBoundingClientRect().width)), { timeout: 3_000 }).toBe(264);
  const box = await handle.boundingBox();
  if (!box) throw new Error('resize handle not found');
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width / 2 + 80, box.y + box.height / 2, { steps: 5 });
  await page.mouse.up();
  const width = () => sb.evaluate((el) => Math.round(el.getBoundingClientRect().width));
  const soft = expect.configure({ soft: true });
  await soft.poll(width, { timeout: 5_000, message: 'dragging the handle widened the sidebar' }).toBeGreaterThan(264);
  await handle.dblclick();
  await soft.poll(width, { timeout: 5_000, message: 'double-click resets width' }).toBe(264);

  // The collapse state round-trips through the server, in both directions.
  await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
  await expect(sb).toHaveClass(/collapsed/, { timeout: 3_000 });
  await reloadAndSettle(page);
  await expect.soft(desktopSidebar(page), 'collapsed state restored after reload').toHaveClass(/collapsed/, { timeout: 5_000 });
  await page.keyboard.press('Control+b'); await page.keyboard.press('b'); // prefix, then b: toggle the sidebar
  await expect(desktopSidebar(page)).not.toHaveClass(/collapsed/, { timeout: 3_000 });
  await reloadAndSettle(page);
  await expect.soft(desktopSidebar(page), 'expanded state restored after reload').not.toHaveClass(/collapsed/, { timeout: 5_000 });
});

// ── Reorder ─────────────────────────────────────────────────────────────────

test('reorder: dragging a card swaps positions, and Move to Top sticks', async ({ localPage: page }) => {
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 5_000 });

  const firstName = await tabName(page, 0).textContent();
  const secondName = await tabName(page, 1).textContent();

  // Explicit mouse steps rather than dragTo(): dragTo drops on the target's exact CENTER, and
  // handleCardDrop decides above/below with `clientY < midY` — a drop precisely ON midY is
  // ambiguous. Aim at the lower half so "below" is unambiguous.
  const from = await page.locator('.sidebar .tab').nth(0).boundingBox();
  const to = await page.locator('.sidebar .tab').nth(1).boundingBox();
  if (!from || !to) throw new Error('desktop cards not laid out');
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await page.mouse.down();
  await page.mouse.move(to.x + to.width / 2, to.y + to.height * 0.75, { steps: 10 });
  await page.mouse.move(to.x + to.width / 2, to.y + to.height * 0.8, { steps: 5 });
  await page.mouse.up();
  await expect.soft(tabName(page, 0), 'drag put the second card first').toHaveText(secondName ?? '', SOFT);
  await expect.soft(tabName(page, 1), 'drag put the first card second').toHaveText(firstName ?? '', SOFT);

  // Name the card now at index 1, send it to the top via the menu (more reliable than a drag).
  const card = page.locator('.sidebar .tab').nth(1);
  await card.dblclick();
  const renameInput = page.locator('.tab-rename-input');
  await expect(renameInput).toBeVisible({ timeout: 3_000 });
  await renameInput.fill('Second');
  await renameInput.press('Enter');
  await openMenuOn(page, card);
  await menuItem(page, 'Move to Top').click();
  await expect.soft(tabName(page, 0), 'Move to Top').toHaveText('Second', SOFT);
  // Order is in-memory store state: desktops are recreated from backend sessions on reload, so
  // this asserts it sticks within the page lifecycle only.
});

// ── Keyboard ────────────────────────────────────────────────────────────────

test('keyboard: Ctrl+Shift+N creates, Ctrl+Up / Ctrl+Down move, Ctrl+W closes', async ({ localPage: page }) => {
  const initial = await tabs(page).count();

  await page.keyboard.press('Control+Shift+n');
  await expect(tabs(page)).toHaveCount(initial + 1, { timeout: 10_000 });
  await tabs(page).nth(initial).click();
  await expect(tabs(page).nth(initial)).toHaveClass(/active/);

  await page.keyboard.press('Control+ArrowUp');
  await expect.soft(tabs(page).nth(initial - 1), 'Ctrl+Up goes to the previous desktop').toHaveClass(/active/, SOFT);
  await page.keyboard.press('Control+ArrowDown');
  await expect.soft(tabs(page).nth(initial), 'Ctrl+Down goes to the next desktop').toHaveClass(/active/, SOFT);

  page.on('dialog', (dialog) => dialog.accept());
  await page.keyboard.press('Control+w');
  await expect.soft(tabs(page), 'Ctrl+W closed the current desktop').toHaveCount(initial, { timeout: 5_000 });
});

// ── Activity indicators ─────────────────────────────────────────────────────

test('indicators: state dot follows a command; an active desktop never carries an unread badge', async ({ localPage: page }) => {
  const dot = page.locator('.sidebar .tab.active .state-indicator');
  await expect.soft(dot, 'state dot present').toBeVisible(SOFT);
  await expect.soft(dot, 'idle after the session came up').toHaveClass(/state-idle/, { timeout: 5_000 });

  // Let the command FINISH rather than cancelling it: `state-idle` is `processCount > 0 &&
  // !executing && !hasError`, and Ctrl+C marks the execution failed, so a cancel lands on
  // `state-error` and asserting idle after it tests something the component never claimed.
  const ta = textarea(page);
  await ta.fill('Start-Sleep -Seconds 3');
  await ta.press('Enter');
  await expect.soft(dot, 'executing while the command runs').toHaveClass(/state-executing/, { timeout: 5_000 });
  await expect(ta).toHaveAttribute('placeholder', /Enter command/, { timeout: 20_000 });
  await expect.soft(dot, 'idle again after it finishes').toHaveClass(/state-idle/, { timeout: 10_000 });

  // A second, connected desktop produces output, then desktop 1 is viewed.
  await addConnectedDesktop(page);
  await runCommand(page, 'Write-Output "badge-test"');
  await tabs(page).nth(0).click();
  await expect(tabs(page).nth(0)).toHaveClass(/active/, { timeout: 3_000 });
  await expect.soft(page.locator('.sidebar .tab.active .unread-badge'), 'active desktop 1: no badge').toHaveCount(0);

  // Switching to desktop 2 clears whatever it accumulated.
  await tabs(page).nth(1).click();
  await expect(tabs(page).nth(1)).toHaveClass(/active/);
  await expect.soft(page.locator('.sidebar .tab.active .unread-badge'), 'active desktop 2: badge cleared').toHaveCount(0);
});
