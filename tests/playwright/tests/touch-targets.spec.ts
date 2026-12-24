// e2e: linux
/**
 * After a tap the window is used by touch (`<html data-input-mode="touch">`, input-mode.svelte.ts), and from then on no
 * button on the work screen is smaller than 24 x 24 px (WCAG 2.5.8; the one rule is in global.css). After a mouse press
 * they are as compact as before.
 */
import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, runCommand, textarea, waitForSession } from '../fixtures';

test.use({ hasTouch: true });
test.afterAll(async () => { await closeAllSessions(); });

/** Every button in sight under 24 px, as `name WxH`. */
const small = (page: Page) => page.evaluate(() => [...document.querySelectorAll<HTMLElement>('button, [role="button"]')]
  .filter((el) => el.checkVisibility({ opacityProperty: true, visibilityProperty: true }) && !el.closest('.xterm, [aria-hidden="true"], [inert]'))
  .map((el) => ({ el, r: el.getBoundingClientRect() }))
  // A screen reader's own button is 1 px on purpose.
  .filter(({ r }) => r.width > 2 && r.height > 2 && (r.width < 23.5 || r.height < 23.5))
  .map(({ el, r }) => `${el.dataset.testid ?? el.className} ${Math.round(r.width)}x${Math.round(r.height)}`));

/** How many buttons the first tile header with a project name shows, and how many of them its row cuts. */
const headerButtons = (page: Page) => page.evaluate(() => {
  const title = [...document.querySelectorAll('[data-testid="tile-title"]')].find((t) => t.checkVisibility() && t.querySelector('[role="button"]'));
  if (!title) return { shown: 0, cut: 0 };
  const row = title.getBoundingClientRect();
  const rects = [...title.querySelectorAll('[role="button"]')].map((b) => b.getBoundingClientRect()).filter((r) => r.height > 0);
  return { shown: rects.length, cut: rects.filter((r) => r.top < row.top - 0.5 || r.bottom > row.bottom + 0.5 || r.right > row.right + 0.5).length };
});

test('once the window is used by touch, every button has room for a finger', async ({ page }) => {
  await waitForSession(page, '/?auto-session');
  await runCommand(page, 'echo touch');
  // A terminal's header names its project, and that name is a button.
  await textarea(page).fill('bash');
  await textarea(page).press('Enter');
  await expect(page.locator('.desktop-content:not(.hidden) .execution-block [data-testid="tile-title"] [role="button"]').first()).toBeVisible({ timeout: 20_000 });
  await textarea(page).click();
  await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'pointer');
  // Without small buttons under a mouse this test would prove nothing.
  const compact = await small(page);
  expect(compact).not.toEqual([]);

  await textarea(page).tap();
  await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'touch');
  await expect.poll(() => small(page), { timeout: 5_000 }).toEqual([]);
  // The project's name in the tile's header is one of them, and its row does not cut it.
  const header = await headerButtons(page);
  expect(header.shown).toBeGreaterThan(0);
  expect(header.cut).toBe(0);

  await textarea(page).click();
  await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'pointer');
  await expect.poll(() => small(page), { timeout: 5_000 }).toEqual(compact);
});

test('a listing by touch: rows, row actions and the gutter have the room, and nothing covers a name', async ({ page }) => {
  await waitForSession(page, '/?auto-session');
  await textarea(page).tap();
  await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'touch');
  await runCommand(page, 'ls /usr');
  const listing = page.locator('.file-listing').last();
  await listing.locator('[data-file-mode-button="long"]').tap();
  await expect(listing).toHaveAttribute('data-file-mode', 'long');
  const row = listing.locator('.fl-long .row[data-tree-row]').first();
  await expect(row).toBeVisible();
  // A row's actions show with its attention.
  await row.focus();
  await expect(row.locator('.action-btn').first()).toBeVisible();
  await expect(row.locator('.cell.acts')).toHaveCSS('opacity', '1');
  await expect.poll(() => small(page), { timeout: 5_000 }).toEqual([]);

  const gap = await row.evaluate((el) => {
    const buttons = [...el.querySelectorAll('.gutter button')].map((b) => b.getBoundingClientRect().right);
    return { buttons: buttons.length, room: el.querySelector('.fname')!.getBoundingClientRect().left - Math.max(...buttons) };
  });
  expect(gap.buttons).toBeGreaterThan(0);
  expect(gap.room).toBeGreaterThanOrEqual(0);
});

test('the first tap in a long table leaves the rows where they are', async ({ page }) => {
  await waitForSession(page, '/?auto-session');
  await textarea(page).click();
  await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'pointer');
  await runCommand(page, "1..3000 | ForEach-Object { [pscustomobject]@{ N = $_; Name = \"row$_\" } }");
  const rows = page.locator('.execution-block').last().locator('.row[data-tree-row]');
  await expect(rows.first()).toBeVisible({ timeout: 60_000 });
  /** The row in the middle of what the table's scroller shows: its number, its top and its height. */
  const middle = () => rows.first().evaluate((el) => {
    let p = el.parentElement!;
    while (!/auto|scroll|overlay/.test(getComputedStyle(p).overflowY)) p = p.parentElement!;
    const box = p.getBoundingClientRect();
    const at = [...el.parentElement!.querySelectorAll<HTMLElement>('.row[data-tree-row]')]
      .map((r) => ({ n: Number(/row(\d+)/.exec(r.innerText)?.[1]), r: r.getBoundingClientRect() }))
      .find(({ r }) => r.bottom > (box.top + box.bottom) / 2);
    return at ? { n: at.n, x: at.r.left + at.r.width / 2, y: at.r.top + at.r.height / 2, height: at.r.height } : null;
  });
  await rows.first().evaluate((el) => {
    let p = el.parentElement!;
    while (!/auto|scroll|overlay/.test(getComputedStyle(p).overflowY)) p = p.parentElement!;
    p.scrollTop = p.scrollHeight * 0.6;
  });
  await expect.poll(async () => (await middle())?.n ?? 0).toBeGreaterThan(1000);
  const before = (await middle())!;

  await page.touchscreen.tap(before.x, before.y);
  await expect(page.locator('html')).toHaveAttribute('data-input-mode', 'touch');
  await expect.poll(async () => (await middle())?.height ?? 0).toBeGreaterThan(before.height);
  // The rows above it in the same view grew too, so a few rows of drift are right; hundreds were not.
  await expect.poll(async () => Math.abs((await middle())!.n - before.n)).toBeLessThan(40);
  await page.waitForTimeout(300);
  expect(Math.abs((await middle())!.n - before.n)).toBeLessThan(40);
});
