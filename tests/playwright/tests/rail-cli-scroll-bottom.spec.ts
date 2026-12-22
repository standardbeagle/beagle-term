// e2e: linux
/**
 * A click on a CLI's row in the rail opens it at its latest output (reveal-latest.ts): the
 * history scrolled up and left that way is brought to its bottom — after the panel is laid out,
 * including when the click also switches desktops (the panel was `display: none` at the click).
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea, tabs, sessionsList, clickNewDesktop } from '../fixtures';

const HISTORY = '.desktop-content:not(.hidden) .output-container';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

function fromBottom(page: Page) {
  return page.locator(HISTORY).evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight);
}

const group = (page: Page, desktopId: string) =>
  sessionsList(page).locator(`[role="group"][data-desktop-id="${desktopId}"]`);
const idOf = async (row: ReturnType<Page['locator']>) =>
  ((await row.getAttribute('data-row-key')) ?? '').replace(/^desktop:/, '');

async function expand(row: ReturnType<Page['locator']>) {
  await expect(row).toHaveAttribute('aria-expanded', /^(true|false)$/, { timeout: 10_000 });
  if ((await row.getAttribute('aria-expanded')) === 'false') {
    await row.hover();
    await row.locator('.chev').dispatchEvent('mousedown');
  }
  await expect(row).toHaveAttribute('aria-expanded', 'true');
}

test('a CLI row scrolled up opens at its bottom, on its own desktop and from another', async ({ localPage: page }) => {
  test.setTimeout(120_000);

  // Taller than the viewport, so there is somewhere to scroll to.
  await runCommand(page, '1..400');
  await expect.poll(() => fromBottom(page), { timeout: 10_000 }).toBeLessThan(30);
  const first = tabs(page).nth(0);
  const firstId = await idOf(first);
  await expand(first);
  const shellRow = group(page, firstId).locator('[role="treeitem"][data-kind="process"]').first();

  // Same desktop: the user scrolled to the top; the row's click brings the latest back.
  await page.locator(HISTORY).evaluate((el) => { el.scrollTop = 0; });
  expect(await fromBottom(page)).toBeGreaterThan(200);
  await shellRow.click();
  await expect.poll(() => fromBottom(page), { timeout: 5_000 }).toBeLessThan(30);

  // From another desktop: the history is hidden at the click and laid out after it.
  await page.locator(HISTORY).evaluate((el) => { el.scrollTop = 0; });
  const before = await tabs(page).count();
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(before + 1, { timeout: 5_000 });
  const picker = page.locator('.desktop-content:not(.hidden) .autocomplete-input');
  if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await picker.fill('local');
    await picker.press('Enter');
  }
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await expect(first).not.toHaveClass(/active/);

  await expand(first);
  await group(page, firstId).locator('[role="treeitem"][data-kind="process"]').first().click();
  await expect(first).toHaveClass(/active/);
  await expect.poll(() => fromBottom(page), { timeout: 5_000 }).toBeLessThan(30);
});
