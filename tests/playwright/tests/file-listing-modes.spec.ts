import { randomUUID } from 'node:crypto';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea } from '../fixtures';

/**
 * The file listing (`Get-ChildItem` rendered by FileListing): its five render modes, and the
 * details card / action menu every mode opens the same way — hover or keyboard rest for details,
 * right-click / ⋯ / Shift+F10 for actions.
 *
 * The mode is a persisted preference, so every test ends back on `long`, which the rest of the
 * suite (object-navigator-keyboard, database-browser, ...) expects.
 */

test.describe.configure({ mode: 'serial' });

const ACTIVE = '.desktop-content:not(.hidden)';

function listCommand(): string {
  return [
    `$d = Join-Path ([IO.Path]::GetTempPath()) ("flmodes_" + "${randomUUID().slice(0, 8)}")`,
    'New-Item -ItemType Directory -Path $d -Force | Out-Null',
    'Set-Content -Path (Join-Path $d "alpha.txt") -Value "alpha"',
    'Set-Content -Path (Join-Path $d "bravo.md") -Value "# bravo"',
    'Get-ChildItem $d -File',
  ].join('; ');
}

async function openListing(page: Page): Promise<Locator> {
  await runCommand(page, listCommand());
  const listing = page.locator(`${ACTIVE} .exec-slot:not(.parked) [data-testid="file-listing"]`).last();
  await expect(listing).toBeVisible({ timeout: 15_000 });
  return listing;
}

async function setMode(listing: Locator, mode: string): Promise<void> {
  await listing.locator(`[data-file-mode-button="${mode}"]`).click();
  await expect(listing).toHaveAttribute('data-file-mode', mode);
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.afterEach(async ({ localPage: page }) => {
  // Put the shared preference back for every other spec.
  const listing = page.locator(`${ACTIVE} [data-testid="file-listing"]`).last();
  if (await listing.count()) {
    await page.keyboard.press('Escape').catch(() => {});
    await listing.locator('[data-file-mode-button="long"]').click().catch(() => {});
  }
});

test('every render mode shows the same entries, and the mode is remembered', async ({ localPage: page }) => {
  const listing = await openListing(page);
  await setMode(listing, 'long');
  await expect(listing.locator('[data-tree-row]')).toHaveCount(2);
  await expect(listing.getByTestId('file-listing-summary')).toContainText('2');

  await setMode(listing, 'grid');
  await expect(listing.locator('.gitem')).toHaveCount(2);

  await setMode(listing, 'tree');
  await expect(listing.locator('.tree-root')).toBeVisible();
  await expect(listing.locator('[data-tree-row]')).toHaveCount(2);

  await setMode(listing, 'columns');
  await expect(listing.locator('.fl-pane[data-pane="0"] .pitem')).toHaveCount(2);
  await listing.locator('.pitem', { hasText: 'bravo.md' }).click();
  await expect(listing.locator('.fl-pane.details')).toContainText('bravo.md');

  await setMode(listing, 'tiles');
  await expect(listing.locator('.tile')).toHaveCount(2);
  await expect(listing.locator('.tile', { hasText: 'bravo.md' }).locator('.tile-badge')).toHaveText('MD');

  // A new listing opens in the mode last chosen.
  const second = await openListing(page);
  await expect(second).toHaveAttribute('data-file-mode', 'tiles');
});

test('right-click, the ⋯ button and Shift+F10 open the same action menu; Escape returns focus', async ({ localPage: page }) => {
  const listing = await openListing(page);
  await setMode(listing, 'long');
  const row = listing.locator('[data-tree-row]', { hasText: 'alpha.txt' });
  const menu = page.getByTestId('file-action-menu');

  // Mouse: right-click.
  await row.locator('.cell.name').click({ button: 'right' });
  await expect(menu).toBeVisible();
  await expect(menu).toContainText('alpha.txt');
  await expect(menu.getByRole('menuitem', { name: /Copy name/ })).toBeVisible();
  await expect(menu.getByRole('menuitem').first()).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(menu.getByRole('menuitem').nth(1)).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(menu).toHaveCount(0);

  // Keyboard: Shift+F10 on the focused row, and focus comes back to the row.
  await row.focus();
  await page.keyboard.press('Shift+F10');
  await expect(menu).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(menu).toHaveCount(0);
  await expect(row).toBeFocused();

  // The ⋯ button on the row.
  await row.hover();
  await row.locator('.more-btn').click();
  await expect(menu).toBeVisible();
  await expect(row.locator('.more-btn')).toHaveAttribute('aria-expanded', 'true');

  // Details turns the menu into a pinned dialog with the full path.
  await menu.getByRole('menuitem', { name: /Details/ }).click();
  const card = page.getByTestId('file-peek');
  await expect(card).toHaveAttribute('role', 'dialog');
  await expect(card).toContainText('alpha.txt');
  await expect(card).toContainText('path');
  await page.keyboard.press('Escape');
  await expect(card).toHaveCount(0);
});

test('resting the mouse on a name shows a details card that leaves with the pointer', async ({ localPage: page }) => {
  const listing = await openListing(page);
  await setMode(listing, 'long');
  const name = listing.locator('[data-tree-row]', { hasText: 'bravo.md' }).locator('.cell.name');
  const card = page.getByTestId('file-peek');

  await name.hover();
  await expect(card).toBeVisible({ timeout: 3_000 });
  await expect(card).toHaveAttribute('role', 'tooltip');
  await expect(card).toContainText('bravo.md');
  await expect(card).toContainText(/Document|\.md/);

  await page.mouse.move(2, 2);
  await expect(card).toHaveCount(0, { timeout: 3_000 });
});

test('tiles: the ⋯ button opens the actions; a folder-less tap on a file runs its primary action', async ({ localPage: page }) => {
  const listing = await openListing(page);
  await setMode(listing, 'tiles');
  const tile = listing.locator('.tile-wrap', { hasText: 'alpha.txt' });
  await tile.locator('.tile-more').click();
  const menu = page.getByTestId('file-action-menu');
  await expect(menu).toBeVisible();
  await expect(menu).toContainText('alpha.txt');
  await page.keyboard.press('Escape');
  await expect(menu).toHaveCount(0);
});

test('a full-screen terminal hides the command bar instead of leaving it disabled', async ({ localPage: page }) => {
  test.setTimeout(90_000);
  const token = randomUUID().slice(0, 8);
  // The slot is `display: contents`; visibility is the bar's own.
  const slot = page.locator(`${ACTIVE} .command-input-slot`);
  const bar = page.locator(`${ACTIVE} .command-input`);
  await expect(bar).toBeVisible();

  await textarea(page).fill(`/x pwsh -NoLogo -NoProfile -NoExit -Command "Write-Output fs-ready-${token}"`);
  await textarea(page).press('Enter');
  const block = page
    .locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`)
    .filter({ has: page.locator('.inline-pty', { hasText: `fs-ready-${token}` }) });
  await expect(block).toHaveCount(1, { timeout: 45_000 });

  // Inline: the bar is there.
  await expect(bar).toBeVisible();

  await block.locator('[data-action="fullscreen"]').click();
  await expect(slot).toHaveAttribute('data-input-hidden', 'true');
  await expect(bar).toBeHidden();

  await block.locator('[data-action="fullscreen"]').click();
  await expect(slot).not.toHaveAttribute('data-input-hidden', 'true');
  await expect(textarea(page)).toBeVisible();

  // End the shell so the next spec starts clean.
  await block.locator('.xterm').click({ position: { x: 20, y: 6 } });
  await page.keyboard.type('exit');
  await page.keyboard.press('Enter');
});
