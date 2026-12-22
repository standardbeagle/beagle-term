// e2e: windows: failed on the Linux tier (run 2026-12-13), cause not yet known; investigate before moving
/**
 * The rail filter (spec v11 §5.2, §4.4, §5.1 Rule 2): `/` and the pinned button open the field,
 * typing turns the lens into a flat list of matches with the matched text underlined, Enter opens
 * the first and goes, ↓ enters the list, Esc clears then leaves, the field edits natively, and
 * nothing matching hands the query to Go to.
 *
 * Each test names its own desktop so its query matches nothing else on the shared page.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, tabs, clickNewDesktop } from '../fixtures';

test.beforeEach(async ({ localPage }) => {
  localPage.removeAllListeners('dialog');
  await resetAppState(localPage);
});

// A query outlives the test that typed it (it is the rail's state, and the page is shared) and
// hides the lens the next test's reset clicks through, so put the field away.
test.afterEach(async ({ localPage }) => {
  localPage.removeAllListeners('dialog');
  const f = localPage.getByTestId('rail-filter-input');
  if (await f.isVisible().catch(() => false)) {
    await f.fill('');
    await f.press('Escape');
    await expect(f).toHaveCount(0);
  }
});

const field = (page: Page) => page.getByTestId('rail-filter-input');
const pinned = (page: Page) => page.getByTestId('rail-filter-button');
const results = (page: Page) => page.getByTestId('rail-filter-results');
const resultRows = (page: Page) => results(page).locator('[role="treeitem"]');
const live = (page: Page) => page.getByTestId('rail-live');
const focusedRowKey = (page: Page) =>
  page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset?.rowKey ?? null);

/** A second desktop, connected locally and renamed to `name`; it is left the active one. */
async function addNamedDesktop(page: Page, name: string): Promise<void> {
  const before = await tabs(page).count();
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(before + 1, { timeout: 5_000 });
  const picker = page.locator('.desktop-content:not(.hidden) .autocomplete-input');
  if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await picker.fill('local');
    await picker.press('Enter');
  }
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const row = tabs(page).nth(before);
  await row.focus();
  await page.keyboard.press('F2');
  const rename = page.locator('.tab-rename-input');
  await expect(rename).toBeVisible({ timeout: 3_000 });
  await rename.fill(name);
  await rename.press('Enter');
  await expect(rename).toBeHidden({ timeout: 3_000 });
  await expect(row).toContainText(name);
}

const unique = (stem: string) => `${stem}-${Math.random().toString(36).slice(2, 7)}`;

test('`/` from a row filters the lens, underlines the match, and Enter opens it and goes to the work', async ({ localPage: page }) => {
  const name = unique('filtq');
  await addNamedDesktop(page, name);
  const first = tabs(page).nth(0);
  const named = tabs(page).nth(1);

  // Start on the other desktop, then into the rail from its command input.
  await first.click();
  await expect(first).toHaveClass(/active/);
  await expect(textarea(page)).toBeFocused();
  await page.keyboard.press('Control+Shift+B');
  expect(await focusedRowKey(page)).toMatch(/^desktop:/);

  await expect(pinned(page)).toHaveAttribute('aria-label', 'Filter this list ( / )');
  await page.keyboard.press('/');
  await expect(field(page)).toBeFocused();
  await expect(pinned(page)).toHaveCount(0);

  await page.keyboard.type(name);
  await expect(resultRows(page)).toHaveCount(1);
  const hit = resultRows(page).first();
  await expect(hit).toHaveAttribute('data-target', 'desktop');
  await expect(hit.locator('u')).toHaveText(name);
  await expect(results(page)).toContainText(`Matching “${name}”`);
  // The lens is hidden while a query stands: the tree is still mounted, out of sight.
  await expect(page.locator('[data-testid="rail-lens-body"]')).toBeHidden();
  await expect(live(page)).toContainText(`1 match for "${name}".`);

  await page.keyboard.press('Enter');
  await expect(named).toHaveClass(/active/);
  await expect(textarea(page)).toBeFocused();
  await expect(field(page)).toHaveCount(0);
  await expect(pinned(page)).toBeVisible();
  await expect(page.locator('[data-testid="rail-lens-body"]')).toBeVisible();
});

test('the field edits natively: `/` types a slash, Ctrl+Z undoes, Ctrl+W closes nothing', async ({ localPage: page }) => {
  await addNamedDesktop(page, unique('filtn'));
  const count = await tabs(page).count();
  await pinned(page).click();
  await expect(field(page)).toBeFocused();

  await page.keyboard.type('a/b');
  await expect(field(page)).toHaveValue('a/b');
  await page.keyboard.press('Control+z');
  await expect(field(page)).not.toHaveValue('a/b');

  await field(page).fill('x');
  await page.keyboard.press('Control+w');
  await expect(tabs(page)).toHaveCount(count);
  await expect(field(page)).toBeFocused();
  await expect(field(page)).toHaveValue('x');
});

test('↓ enters the results, Esc on a result lands on the lens, Esc in the field clears then leaves', async ({ localPage: page }) => {
  const name = unique('filtk');
  await addNamedDesktop(page, name);
  await textarea(page).focus();
  await page.keyboard.press('Control+Shift+B');
  await page.keyboard.press('/');
  await expect(field(page)).toBeFocused();

  await page.keyboard.type(name);
  await expect(resultRows(page)).toHaveCount(1);
  await page.keyboard.press('ArrowDown');
  expect(await focusedRowKey(page)).toMatch(/^filter:desktop:/);
  await page.keyboard.press('ArrowUp');
  await expect(field(page)).toBeFocused();
  await page.keyboard.press('ArrowDown');

  // Esc from a result: the filter is cleared and focus is on the lens's row.
  await page.keyboard.press('Escape');
  await expect(field(page)).toHaveCount(0);
  expect(await focusedRowKey(page)).toMatch(/^desktop:/);

  // Esc in the field: the first press clears, the second leaves the rail for the work.
  await page.keyboard.press('/');
  await page.keyboard.type('zz');
  await page.keyboard.press('Escape');
  await expect(field(page)).toHaveValue('');
  await expect(field(page)).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(field(page)).toHaveCount(0);
  await expect(textarea(page)).toBeFocused();
});

test('nothing matching says what was searched and hands the query to Go to', async ({ localPage: page }) => {
  await addNamedDesktop(page, unique('filte'));
  await pinned(page).click();
  const query = 'zzqx-no-such-thing';
  await page.keyboard.type(query);
  const empty = page.getByTestId('rail-filter-empty');
  await expect(empty).toContainText(`Nothing matches “${query}”.`);
  await expect(empty).toContainText('Searched names, commands, hosts, branches and states.');
  await expect(live(page)).toContainText(`Nothing matches "${query}".`);

  await empty.getByRole('button', { name: 'Search everything in Go to…' }).click();
  const search = page.getByRole('dialog', { name: 'Go to terminal' }).getByRole('textbox', { name: 'Search terminals' });
  await expect(search).toBeVisible();
  await expect(search).toHaveValue(query);
  await page.keyboard.press('Escape');
});
