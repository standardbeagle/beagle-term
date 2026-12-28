import { expect, type Locator, type Page } from '@playwright/test';
import { statusMenu, textarea } from './index';
import { countAttachments, waitForLayoutPersisted } from './layout-signals';

/** What the dock specs share: a second process to dock, the dock's own parts, and its row's menu. */
export const dockSidebar = (page: Page) => page.locator('aside.dock-sidebar');
export const dockCards = (page: Page) => page.locator('aside.dock-sidebar .dock-card');
/** A card's own button (DockOpen.svelte): what the keyboard is on, and what a screen reader names. */
export const dockOpen = (card: Locator) => card.getByTestId('dock-open');

/**
 * Add a second process to the ACTIVE desktop (not a second desktop). The process taskbar only
 * renders once a desktop has more than one process, and the taskbar is where docking is
 * reached — so every test here needs two.
 */
export async function addSecondProcess(page: Page): Promise<number> {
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
 * Draw the dock in full. Folded to its strip is a preference the backend keeps, so a spec that folds
 * it hands it to every later page: an EMPTY dock looks the same folded or not, and the next card
 * docked there is a ring with no name, body or Restore button.
 */
export async function unfoldDock(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const { dockStore } = await import('/src/lib/stores/dock.svelte.ts' as string);
    dockStore.setCollapsed(false);
    dockStore.setView('both');
  });
  await expect(dockSidebar(page)).not.toHaveClass(/collapsed/, { timeout: 5_000 });
}

/**
 * Ends the /acp chat in front, as a user does: its × only docks it, the agent still running (panel-close.ts), and
 * Shut down on its dock card, after one question, ends it. Fails when another agent is docked too, or
 * when the host did not end the agent: only its answer forgets the chat's record (agent-close.ts). `hosts`: the URI of
 * the host whose desktop the chat is on. The page needs installBackendSocketSeam.
 */
export async function shutDownChat(page: Page, chat: Locator, closeBtn: Locator, hosts: readonly string[] = []): Promise<void> {
  const recorded = countAttachments(
    await waitForLayoutPersisted(page, (ds) => countAttachments(ds, 'acp') > 0, undefined, hosts), 'acp');
  await closeBtn.click();
  await expect(chat, 'the × did not close the chat\'s view').not.toBeVisible({ timeout: 5_000 });
  await unfoldDock(page); // folded, or showing icons only, a card has no buttons
  const docked = page.locator('[data-testid="dock-card"][data-process-type="agent"]');
  await expect(docked, 'the closed chat is on the dock, alone').toHaveCount(1, { timeout: 5_000 });
  page.once('dialog', (d) => void d.accept());
  await docked.getByTestId('dock-shutdown').click();
  await expect(chat, 'the chat that was shut down is still there').toHaveCount(0, { timeout: 10_000 });
  await waitForLayoutPersisted(page, (ds) => countAttachments(ds, 'acp') < recorded, undefined, hosts);
}

/**
 * Empty the rail through the UI. It is persisted through ui:pref, so it survives resetAppState
 * and carries over from the previous test — on any page, since every page shows the same
 * backend-owned desktops. Left alone, the next test starts with a card already docked.
 */
export async function emptyDock(page: Page): Promise<void> {
  await unfoldDock(page);
  // resetAppState puts the rail away (hidden, and it stays hidden); its cards need it out.
  if ((await dockCards(page).count()) > 0 && !(await dockSidebar(page).isVisible())) {
    await statusMenu(page, 'dock');
    await expect(dockSidebar(page)).toBeVisible({ timeout: 5_000 });
  }
  for (let i = 0; i < 10; i++) {
    const card = dockCards(page).first();
    if (!(await card.isVisible({ timeout: 1_000 }).catch(() => false))) break;
    await card.locator('.dock-restore').click();
  }
  await expect(dockCards(page)).toHaveCount(0, { timeout: 5_000 });
}

/** Dock (or restore) the Nth taskbar process through its context menu. */
export async function contextMenuAction(page: Page, nth: number, label: RegExp): Promise<void> {
  await page.locator('.children[data-active] [data-testid="process-row"]').nth(nth).click({ button: 'right' });
  const menu = page.locator('.context-menu');
  await expect(menu).toBeVisible({ timeout: 3_000 });
  await menu.locator('.context-menu-item', { hasText: label }).click();
}
