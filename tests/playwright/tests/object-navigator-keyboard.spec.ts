// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';

/**
 * Keyboard navigation for the directory tree / object navigator (ObjectTable).
 *
 * The navigator renders Get-ChildItem rows as an ARIA `tree` with a roving
 * tabindex. Every row is a `treeitem` carrying `aria-selected` (focus) and,
 * for folders, `aria-expanded`. Key bindings come from the `tree` context of
 * the declarative keymap (keybindings.svelte.ts):
 *   Down/Up      → move selection
 *   Right/Left   → expand / collapse (or step into / out of children)
 *   Home/End     → first / last item
 *   Enter/Space  → activate (toggle a folder; open a file)
 *   i            → toggle the row's details
 *
 * Uses a throwaway temp tree so an expandable directory with children always
 * exists, independent of the host filesystem.
 */

test.describe.configure({ mode: 'serial' });

// One-liner: build a temp dir with two subfolders, each holding a file, then
// list directories only. `-Directory` keeps every row the same kind so they
// render in a single object table (mixed FileInfo/DirectoryInfo would split
// into separate tables). Both rows are expandable; expanding reveals the file.
const SETUP_AND_LIST = [
  '$d = Join-Path ([IO.Path]::GetTempPath()) ("kbnav_" + [guid]::NewGuid().ToString("N"))',
  'New-Item -ItemType Directory -Path (Join-Path $d "alpha") -Force | Out-Null',
  'New-Item -ItemType Directory -Path (Join-Path $d "bravo") -Force | Out-Null',
  'Set-Content -Path (Join-Path (Join-Path $d "alpha") "inner.txt") -Value "x"',
  'Set-Content -Path (Join-Path (Join-Path $d "bravo") "inner.txt") -Value "y"',
  'Get-ChildItem $d -Directory',
].join('; ');

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('Clicking a row keeps focus on it (command input does not steal it)', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  await expect(table).toBeVisible({ timeout: 15_000 });

  const rows = table.locator('[data-tree-row]');
  await expect(rows).toHaveCount(2, { timeout: 10_000 });

  // Real click (not programmatic .focus()) — this is the path where Terminal's
  // click-to-focus handler used to yank focus back to the command textarea,
  // so arrow keys went to command history instead of the tree.
  await rows.first().click();
  await expect(rows.first()).toBeFocused();

  // Arrows now drive the tree because focus stayed on the row.
  await page.keyboard.press('ArrowDown');
  await expect(rows.nth(1)).toBeFocused();
  await expect(rows.nth(1)).toHaveAttribute('aria-selected', 'true');

  // With the command input unfocused (focus parked on the tree), the focus hint
  // appears showing the key combo to return to the prompt.
  const hint = page.locator('.desktop-content:not(.hidden) .command-input .focus-hint');
  await expect(hint).toBeVisible();
  await expect(hint.locator('kbd')).toHaveText('Ctrl+/');
});

test('Arrow keys move the selection between rows', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  await expect(table).toBeVisible({ timeout: 15_000 });

  const rows = table.locator('[data-tree-row]');
  await expect(rows).toHaveCount(2, { timeout: 10_000 });

  // Focusing a row selects it (onfocus → aria-selected).
  await rows.first().focus();
  await expect(rows.first()).toHaveAttribute('aria-selected', 'true');

  // Down moves selection to the next row.
  await page.keyboard.press('ArrowDown');
  await expect(rows.nth(1)).toHaveAttribute('aria-selected', 'true');
  await expect(rows.first()).toHaveAttribute('aria-selected', 'false');

  // Up moves it back.
  await page.keyboard.press('ArrowUp');
  await expect(rows.first()).toHaveAttribute('aria-selected', 'true');
});

test('Right expands a folder and Left collapses it', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  await expect(table).toBeVisible({ timeout: 15_000 });

  // The directory row is the expandable one (carries the tree-expand button).
  const dirRow = table.locator('[data-tree-row]:has(.tree-btn)').first();
  await expect(dirRow).toBeVisible({ timeout: 10_000 });
  await dirRow.focus();
  await expect(dirRow).toHaveAttribute('aria-expanded', 'false');
  await expect(table.locator('.row.nested')).toHaveCount(0);

  // Right expands → children load as nested rows.
  await page.keyboard.press('ArrowRight');
  await expect(dirRow).toHaveAttribute('aria-expanded', 'true');
  await expect(table.locator('.row.nested').first()).toBeVisible({ timeout: 15_000 });

  // Left collapses it again.
  await page.keyboard.press('ArrowLeft');
  await expect(dirRow).toHaveAttribute('aria-expanded', 'false');
  await expect(table.locator('.row.nested')).toHaveCount(0);
});

test('Home and End jump to the first and last rows', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  await expect(table).toBeVisible({ timeout: 15_000 });

  const rows = table.locator('[data-tree-row]');
  await expect(rows).toHaveCount(2, { timeout: 10_000 });

  await rows.nth(1).focus();
  await page.keyboard.press('Home');
  await expect(rows.first()).toHaveAttribute('aria-selected', 'true');

  await page.keyboard.press('End');
  await expect(rows.last()).toHaveAttribute('aria-selected', 'true');
});

test('Enter toggles an expandable folder', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  await expect(table).toBeVisible({ timeout: 15_000 });

  const dirRow = table.locator('[data-tree-row]:has(.tree-btn)').first();
  await dirRow.focus();
  await expect(dirRow).toHaveAttribute('aria-expanded', 'false');

  await page.keyboard.press('Enter');
  await expect(dirRow).toHaveAttribute('aria-expanded', 'true');
  await expect(table.locator('.row.nested').first()).toBeVisible({ timeout: 15_000 });
});

test('i toggles row info without hijacking an inner button', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  await expect(table).toBeVisible({ timeout: 15_000 });
  const row = table.locator('[data-tree-row]').first();
  const infoPanel = table.locator('.info-panel');

  await row.focus();
  await page.keyboard.press('i');
  await expect(infoPanel).toContainText('FullName');
  await page.keyboard.press('i');
  await expect(infoPanel).toHaveCount(0);

  await row.locator('.info-btn').focus();
  await page.keyboard.press('i');
  await expect(infoPanel).toHaveCount(0);
});

test('Space activates the focused folder', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  const dirRow = table.locator('[data-tree-row]:has(.tree-btn)').first();
  await expect(dirRow).toBeVisible({ timeout: 15_000 });
  await dirRow.focus();

  await page.keyboard.press('Space');
  await expect(dirRow).toHaveAttribute('aria-expanded', 'true');
  await expect(table.locator('.row.nested').first()).toBeVisible({ timeout: 15_000 });
});

test('Right enters an expanded folder and Left returns to its parent', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  const parent = table.locator('[data-tree-row]:has(.tree-btn)').first();
  await expect(parent).toBeVisible({ timeout: 15_000 });
  await parent.focus();
  await page.keyboard.press('ArrowRight');

  const child = table.locator('.row.nested').first();
  await expect(child).toBeVisible({ timeout: 15_000 });
  await page.keyboard.press('ArrowRight');
  await expect(child).toHaveClass(/focused/);

  await page.keyboard.press('ArrowLeft');
  await expect(parent).toHaveClass(/focused/);
});

test('Enter on a file opens it; i toggles its info', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  const parent = table.locator('[data-tree-row]:has(.tree-btn)').first();
  await parent.focus();
  await page.keyboard.press('ArrowRight');
  const child = table.locator('.row.nested').first();
  await expect(child).toBeVisible({ timeout: 15_000 });
  await child.focus();

  // `i` is the details key for any row.
  await page.keyboard.press('i');
  await expect(table.locator('.info-panel')).toContainText('FullName');
  await page.keyboard.press('i');
  await expect(table.locator('.info-panel')).toHaveCount(0);

  // Enter runs a file's primary action — it opens in the viewer, like Enter in a file manager.
  await page.keyboard.press('Enter');
  const viewer = page.locator('.desktop-content:not(.hidden) .overlay-layer.viewer-layer');
  await expect(viewer).toBeVisible({ timeout: 15_000 });
  await page.keyboard.press('Escape');
  await expect(viewer).toHaveCount(0, { timeout: 10_000 });
});

test('A new command clears the focused row class', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  const row = table.locator('[data-tree-row]').first();
  await expect(row).toBeVisible({ timeout: 15_000 });
  await row.focus();
  await expect(row).toHaveClass(/focused/);

  await runCommand(page, 'Get-Date');
  await expect(row).not.toHaveClass(/focused/);
});

test('Ctrl+/ returns focus to the command textarea', async ({ localPage: page }) => {
  await runCommand(page, SETUP_AND_LIST);

  const table = page.locator('.object-table-wrapper').last();
  const row = table.locator('[data-tree-row]').first();
  await expect(row).toBeVisible({ timeout: 15_000 });
  await row.focus();

  await page.keyboard.press('Control+/');
  await expect(page.locator('.desktop-content:not(.hidden) .command-input textarea')).toBeFocused();
});
