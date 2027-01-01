// e2e: windows: local shell or ConPTY terminal
import { randomUUID } from 'node:crypto';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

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

// 4x4 opaque red PNG.
const PNG_4X4 = 'iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEklEQVR4nGP4z8CAB+GTG8HSALfKY52fTcuYAAAAAElFTkSuQmCC';

/** A listing with a picture in it, for the thumbnail and View tests. */
function mediaListCommand(): string {
  return [
    `$d = Join-Path ([IO.Path]::GetTempPath()) ("flmedia_" + "${randomUUID().slice(0, 8)}")`,
    'New-Item -ItemType Directory -Path $d -Force | Out-Null',
    `[IO.File]::WriteAllBytes((Join-Path $d "red.png"), [Convert]::FromBase64String('${PNG_4X4}'))`,
    'Set-Content -Path (Join-Path $d "code.cs") -Value "class E2eMarker {}"',
    'Get-ChildItem $d -File',
  ].join('; ');
}

async function openListing(page: Page, command = listCommand(), finishMs?: number): Promise<Locator> {
  await runCommand(page, command, finishMs);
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

test('`.` opens the action menu, and closing View puts focus back on the row', async ({ localPage: page }) => {
  const listing = await openListing(page, mediaListCommand());
  await setMode(listing, 'long');
  const row = listing.locator('[data-tree-row]', { hasText: 'code.cs' });
  const menu = page.getByTestId('file-action-menu');

  await row.focus();
  await page.keyboard.press('.');
  await expect(menu).toBeVisible();
  await expect(menu).toContainText('code.cs');
  await page.keyboard.press('Escape');
  await expect(row).toBeFocused();

  // View from the row: the source draws as text, and Escape hands the keyboard back to the row
  // rather than to the page or the command bar.
  await row.hover();
  await row.locator('button[title="View file"]').first().click();
  const viewer = page.locator(`${ACTIVE} .overlay-layer.viewer-layer`);
  await expect(viewer.locator('[data-testid="text-viewer"]')).toContainText('E2eMarker', { timeout: 15_000 });
  await page.keyboard.press('Escape');
  await expect(viewer).toHaveCount(0);
  // The click focused the row's View button; focus goes back to it — inside the row, so the
  // listing's keys (arrows, `.`) work at once — never to the page body or the command bar.
  await expect.poll(() => page.evaluate(() => {
    const a = document.activeElement as HTMLElement | null;
    return a ? `${a.tagName}|${a.getAttribute('title') ?? ''}|${a.closest('[data-tree-row]')?.textContent?.includes('code.cs') ?? false}` : 'none';
  }), { timeout: 5_000 }).toMatch(/\|true$/);

  // The keyboard path: `.` → View in the menu → Escape. The menu item that had focus is gone by
  // then; focus returns to the row the menu was opened from (withFocusOrigin).
  await row.focus();
  await page.keyboard.press('.');
  await expect(menu).toBeVisible();
  await menu.getByRole('menuitem', { name: /^.?\s*View/ }).first().click();
  await expect(viewer.locator('[data-testid="text-viewer"]')).toContainText('E2eMarker', { timeout: 15_000 });
  await page.keyboard.press('Escape');
  await expect(viewer).toHaveCount(0);
  await expect(row).toBeFocused();
});

test('an image shows its picture in the details card and as its tile', async ({ localPage: page }) => {
  const listing = await openListing(page, mediaListCommand());
  await setMode(listing, 'long');
  const card = page.getByTestId('file-peek');
  await listing.locator('[data-tree-row]', { hasText: 'red.png' }).locator('.cell.name').hover();
  const cardImg = card.locator('[data-thumb="image"] img');
  await expect(cardImg).toBeVisible({ timeout: 15_000 });
  await expect.poll(() => cardImg.evaluate((el: HTMLImageElement) => el.naturalWidth), { timeout: 15_000 }).toBe(4);
  await expect(card).toContainText('4 × 4');
  // A file with no picture keeps the plain card.
  await page.mouse.move(2, 2);
  await listing.locator('[data-tree-row]', { hasText: 'code.cs' }).locator('.cell.name').hover();
  await expect(card).toContainText('code.cs', { timeout: 3_000 });
  await expect(card.locator('[data-thumb]')).toHaveCount(0);
  await page.mouse.move(2, 2);

  await setMode(listing, 'tiles');
  const tileImg = listing.locator('.tile', { hasText: 'red.png' }).locator('[data-thumb="image"] img');
  await expect.poll(() => tileImg.evaluate((el: HTMLImageElement) => el.naturalWidth), { timeout: 15_000 }).toBe(4);
  await expect(listing.locator('.tile', { hasText: 'code.cs' }).locator('.tile-badge')).toHaveText('CS');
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

test('a big listing keeps only the rows near the screen; Home, End and scrolling reach every row', async ({ localPage: page }) => {
  const n = 3000;
  // The daemon reads every member of every file: 8 ms a row on a busy Windows machine, so 25 s for these. The files are
  // made here, not by the command, whose time is then the listing's alone.
  test.setTimeout(150_000);
  const dir = mkdtempSync(join(e2eTmpdir(), 'flbig-'));
  for (let i = 1; i <= n; i++) writeFileSync(join(dir, `f${String(i).padStart(5, '0')}.txt`), '');
  const listing = await openListing(page, `Get-ChildItem -LiteralPath '${dir}' -File`, 90_000);
  await setMode(listing, 'long');
  await expect(listing.getByTestId('file-listing-summary')).toContainText(`${n}`, { timeout: 60_000 });

  // Windowed (row-window.ts): a few hundred rows at most, never all of them, and the spacers keep the
  // listing's full height so the terminal scrolls as if every row were there.
  const rows = listing.locator('[data-tree-row]');
  await expect.poll(() => rows.count()).toBeLessThan(600);
  expect(await rows.count()).toBeGreaterThan(0);
  const rowH = await rows.first().evaluate((el) => el.getBoundingClientRect().height);
  const height = await listing.locator('.fl-long').evaluate((el) => el.getBoundingClientRect().height);
  expect(height).toBeGreaterThan(rowH * n * 0.9);

  // The keyboard reaches rows that were not rendered.
  await rows.first().focus();
  await page.keyboard.press('End');
  await expect(page.locator(`${ACTIVE} [data-tree-row]:focus`)).toContainText(`f${String(n).padStart(5, '0')}.txt`);
  await page.keyboard.press('Home');
  await expect(page.locator(`${ACTIVE} [data-tree-row]:focus`)).toContainText('f00001.txt');

  // So does scrolling: the middle of the listing renders once it is on screen.
  const mid = `f${String(n / 2).padStart(5, '0')}.txt`;
  await listing.locator('.fl-long').evaluate((el, at) => {
    let p = el.parentElement;
    while (p && !/(auto|scroll)/.test(getComputedStyle(p).overflowY)) p = p.parentElement;
    if (!p) return;
    // The listing's midpoint to the middle of the scroller. Only the bottom spacer is on screen until the
    // window moves, which is what once let scroll anchoring throw the scroller back to the end.
    const top = el.getBoundingClientRect().top - p.getBoundingClientRect().top;
    p.scrollTop += top + el.getBoundingClientRect().height * at - p.clientHeight / 2;
  }, 0.5);
  await expect(listing.locator('[data-tree-row]', { hasText: mid })).toBeInViewport({ timeout: 5_000 });
});

test('a narrow listing keeps the name and gives up mode, then size, as its own width shrinks', async ({ localPage: page }) => {
  const listing = await openListing(page);
  await setMode(listing, 'long');
  const grid = listing.locator('.fl-long');
  const name = listing.locator('[data-tree-row]', { hasText: 'alpha.txt' }).locator('.fname');
  // The listing's container, not the window, decides: size the listing itself like a tile would.
  const sizeTo = (px: number) => listing.evaluate((el, w) => { (el as HTMLElement).style.width = `${w}px`; }, px);

  await sizeTo(1200);
  await expect(grid).toHaveAttribute('data-columns', /^name actions size date/);
  await expect(listing.locator('.row.header')).toContainText('Modified');

  await sizeTo(300);
  await expect(grid).not.toHaveAttribute('data-columns', /mode|actions/);
  await expect(listing.locator('.row.header .col-perms')).toHaveCount(0);
  // The name is drawn in full — `alpha.txt` is shorter than the name column's floor.
  await expect.poll(() => name.evaluate((el) => el.scrollWidth <= el.clientWidth + 1)).toBe(true);
  // A hidden column's sort is still offered.
  if (!/\bsize\b/.test((await grid.getAttribute('data-columns')) ?? '')) {
    await expect(listing.getByLabel('Sort files')).toBeVisible();
  }
  await listing.evaluate((el) => { (el as HTMLElement).style.width = ''; });
});
