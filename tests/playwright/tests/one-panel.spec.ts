// e2e: linux
/**
 * The window has one panel for everything that asks or is to be read (model `one-panel`; docs/features/surfaces.md). One real
 * terminal posts with bctl while the user types in another: the panel opens by itself and every key still reaches the terminal.
 * A page with its question, a round of questions and an update are rows of one list. Popped out it is moved and resized by mouse
 * and by keys, stays inside the window and keeps its place over a reload. Closed, the status bar says how many wait and opens it; the Inbox opens one
 * in one press.
 */
import { test, expect, type Page } from '@playwright/test';
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { testTempDir } from '../fixtures/temp';
import { clearQuestions, putAllAway } from '../fixtures/questions';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

test('one panel: opens by itself without the keyboard, lists everything, pops out, closes in one press', async ({ page }, testInfo) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 6);
  const dir = testTempDir('one-panel');
  const shoot = (name: string) => page.screenshot({ path: testInfo.outputPath(`${name}.png`) });
  const panel = page.getByTestId('notice-column');
  const rows = panel.getByTestId('notice-column-row');
  const shop = dir.file('shop');
  mkdirSync(shop);
  const [html, go, posted, over, cleared] = ['plan.html', 'go', 'posted', 'over', 'cleared'].map((f) => dir.file(f));
  writeFileSync(html, `<!doctype html><title>Plan</title><style>:root{color-scheme:light dark}body{font:15px/1.6 system-ui;padding:16px}</style>
<h1>Order import: the plan</h1><p>Orders are read from the shop once a minute and written to the database.</p>${'<h2>Step</h2><p>What it does.</p>'.repeat(20)}`);
  const bc = `& ${psQuote(buildBctl())}`;
  const common = `--project ${psQuote(shop)}`;

  await page.setViewportSize({ width: 1500, height: 950 });
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await clearQuestions(page);

  try {
    // The update has a page: one without is read by answering a question of the same terminal (InboxRule).
    const script = [
      `while (-not (Test-Path ${psQuote(go)})) { Start-Sleep -Milliseconds 100 }`,
      `${bc} notice post ${common} --kind action --key a-${token} --title 'Which database keeps the orders? ${token}' --option 'pg=PostgreSQL' --option 'lite=SQLite' --recommend pg`,
      `${bc} notice post ${common} --kind action --key b-${token} --title 'Order import: the plan ${token}' --html-file ${psQuote(html)} --option 'ok=Go ahead' --option 'no=Not yet' --recommend ok`,
      `${bc} notice post ${common} --kind update --key c-${token} --title 'Tests passed on importer ${token}' --html-file ${psQuote(html)}`,
      `'done' | Set-Content ${psQuote(posted)}`,
      `while (-not (Test-Path ${psQuote(over)})) { Start-Sleep -Milliseconds 100 }`,
      ...['a', 'b', 'c'].map((k) => `${bc} notice withdraw ${common} --key ${k}-${token}`),
      `'done' | Set-Content ${psQuote(cleared)}`
    ].join('; ');
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    const inFront = page.locator('.desktop-content:not(.hidden) .inline-pty .xterm:visible');
    const processes = page.locator('.children[data-active] [data-testid="process-row"]');
    await expect(processes).toHaveCount(2, { timeout: 30_000 });
    await expect(inFront).toHaveCount(1, { timeout: 30_000 });
    // Another terminal to type in: what only informs is read by looking at the terminal that posted it.
    // A new terminal covers the console, so back to that first.
    await processes.filter({ has: page.getByTestId('console-icon') }).first().click();
    await textarea(page).fill('/tile pwsh -NoLogo -NoProfile');
    await textarea(page).press('Enter');
    await expect(processes).toHaveCount(3, { timeout: 30_000 });
    await expect(inFront).toHaveCount(1, { timeout: 30_000 });
    const terminal = inFront.first();
    await terminal.click({ position: { x: 20, y: 6 } });
    const inTerminal = () => page.evaluate(() => !!document.activeElement?.closest('.inline-pty'));
    await expect.poll(inTerminal).toBe(true);

    // ---- it opens by itself, and the user goes on typing --------------------------------------------------------------
    writeFileSync(go, '');
    for (let i = 0; i < 80 && !(await panel.isVisible()); i++) {
      await page.keyboard.type('x');
      await page.waitForTimeout(100);
    }
    await expect(panel).toBeVisible({ timeout: 20_000 });
    await page.keyboard.type('after');
    expect(await inTerminal(), 'opening took the keyboard').toBe(true);
    await expect.poll(() => existsSync(posted), { timeout: 60_000 }).toBe(true);
    await expect(rows).toHaveCount(3, { timeout: 20_000 });
    await expect(panel.locator('[data-testid="post-card"]'), 'a later arrival took its place').toContainText('Which database');
    await expect(panel.getByTestId('notice-column-heading')).toHaveText('Needs you 2');
    await shoot('1-opened-by-itself');

    // ---- one list ---------------------------------------------------------------------------------------------------
    await rows.filter({ hasText: 'the plan' }).click();
    await expect(panel.getByTestId('post-page').frameLocator('iframe').getByRole('heading', { name: 'Order import: the plan' })).toBeVisible({ timeout: 20_000 });
    await expect(panel.getByTestId('post-card').getByRole('button', { name: /Go ahead/ }).first()).toBeVisible();
    await expect(rows.filter({ hasText: 'the plan' })).toHaveAttribute('aria-current', 'true');
    await shoot('2-page-and-question');

    // ---- popped out -------------------------------------------------------------------------------------------------
    await panel.getByTestId('notice-column-pop').click();
    await expect(panel).toHaveAttribute('data-placement', 'popped');
    const box = async () => (await panel.boundingBox())!;
    const first = await box();
    const grip = (await panel.getByTestId('notice-column-heading').boundingBox())!;
    await page.mouse.move(grip.x + 5, grip.y + 5);
    await page.mouse.down();
    await page.mouse.move(grip.x - 195, grip.y + 45, { steps: 5 });
    await page.mouse.up();
    const moved = await box();
    expect(Math.round(moved.x - first.x)).toBe(-200);
    expect(moved.width).toBe(first.width);
    await panel.getByTestId('notice-column-corner').focus();
    await page.keyboard.press('ArrowLeft');
    await expect.poll(async () => Math.round((await box()).width)).toBe(Math.round(first.width) - 16);
    await shoot('3-popped-out');
    const kept = await box();
    await page.setViewportSize({ width: 700, height: 600 });
    await expect.poll(async () => { const b = await box(); return b.x >= 0 && b.y >= 0 && b.x + b.width <= 700 && b.y + b.height <= 600; }).toBe(true);
    await shoot('4-small-window');
    await page.setViewportSize({ width: 1500, height: 950 });
    await expect.poll(box).toEqual(kept);
    await page.reload();
    await expect(panel).toHaveAttribute('data-placement', 'popped', { timeout: 45_000 });
    await expect.poll(box, { timeout: 15_000 }).toEqual(kept);

    // ---- put back, a sheet in a narrow window, the list folds ----------------------------------------------------------
    await panel.getByTestId('notice-column-pop').click();
    await expect(panel).toHaveAttribute('data-placement', 'side');
    await page.setViewportSize({ width: 700, height: 600 });
    await expect(panel).toHaveAttribute('data-placement', 'sheet');
    await expect(panel.getByTestId('notice-column-fold')).toContainText('all 3');
    await shoot('5-narrow');
    await page.setViewportSize({ width: 1500, height: 950 });

    // ---- closed: the status bar says how many and opens it, by one press or by key; nothing was answered ---------------
    await panel.getByTestId('notice-column-close').click();
    await expect(panel).toHaveCount(0);
    const count = page.getByTestId('questions-pill');
    await expect(count.locator('.count')).toHaveText('2 need you');
    await shoot('6-closed');
    await count.click();
    await expect(panel).toBeVisible();
    await panel.getByTestId('notice-column-close').click();
    await expect(panel).toHaveCount(0);
    await expect(count, 'closing did not give the keyboard back to the count').toBeFocused();
    await page.keyboard.press('Enter');
    await expect(panel).toBeVisible();
    await page.setViewportSize({ width: 390, height: 844 });
    await panel.getByTestId('notice-column-close').click();
    await expect(panel).toHaveCount(0);
    for (const id of ['questions-pill', 'questions-queue-open']) await expect(page.getByTestId(id), `${id} is cut off in a narrow window`).toBeInViewport({ ratio: 1 });
    await shoot('7-closed-narrow');
    await count.click();
    await expect(panel).toHaveAttribute('data-placement', 'sheet');
    await page.setViewportSize({ width: 1500, height: 950 });
    await panel.getByTestId('post-send').click();
    await expect(panel.getByTestId('notice-column-heading')).toHaveText('Needs you 1', { timeout: 15_000 });
    await expect(rows.filter({ hasText: 'Tests passed' }), 'the update to read left the list').toHaveCount(1);
    await panel.getByTestId('post-send').click();
    await expect(panel.locator('[data-testid="post-card"]'), 'the update to read did not follow').toContainText('Tests passed', { timeout: 15_000 });
    await expect(page.getByTestId('questions-pill')).toHaveCount(0, { timeout: 15_000 });
  } finally {
    // Posts outlive the terminal that posted them, and would stand in the next spec's panel.
    if (existsSync(go)) {
      writeFileSync(over, '');
      await expect.poll(() => existsSync(cleared), { timeout: 60_000, message: 'its posts were not taken back' }).toBe(true).catch((e) => console.log(String(e)));
    }
    // The window remembers what its panel showed: left open, it narrows the next spec's page.
    await putAllAway(page).catch((e) => console.log(`[one-panel] not put away: ${e}`));
    await closeAllSessions().catch(() => {});
    dir.dispose();
  }
});
