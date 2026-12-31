// e2e: linux and windows: runs bctl.exe there
/**
 * Answering, dismissing or skipping a question panel opens the next active one (`nextActiveQuestion`,
 * `lib/utils/question-round.ts`), and Skip sends the one on screen to the back of the round without answering it.
 *
 *   1. The window's questions queue, with the mouse: three questions; answer the first and the second opens; skip
 *      it and the third opens; answer that and the skipped one comes back; answer it: "All caught up". Then a
 *      dismissal advances the same way.
 *   2. The same queue by keyboard only, no clicks: Ctrl+Alt+Q opens it, a number key picks and Enter answers, S
 *      skips, J/K move, and Esc on a question closes the queue without answering it.
 *   3. The phone (`/m/`), with a hardware keyboard: Esc dismisses an update, and on a question it answers nothing.
 *   4. The phone by touch (hasTouch, synthetic CDP touch drags): swipe left / right moves between panels, a swipe
 *      up dismisses an update and skips a question (never answering it), and a vertical drag still scrolls.
 *
 * The asker is a pwsh tile running bctl with the tile's own identity (`notice post --option`, which returns at
 * once); bctl is built from source, as in shared-attention.spec.ts.
 */

import { test, expect, devices, type Page, type Browser, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';
import { clearQuestions, dismissQuestions, putAllAway, showQuestion, questionQueue as queue } from '../fixtures/questions';
import { runLeader } from '../fixtures/leader';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

let bc = '';

test.beforeAll(() => {
  const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-qadv-'));
  bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
});

/** A notice post from a pwsh tile, as an agent posts one. A question has options A/B (B recommended). */
function postLine(token: string, name: string, question: boolean): string {
  const common = ['notice', 'post', '--kind', 'action', '--key', `${token}-${name}`, '--title', `${name} ${token}`, '--summary', `${name} ${token}`];
  const shape = question
    ? ['--option', 'a=Alpha', '--option', 'b=Bravo', '--recommend', 'b',
        // One long enough to scroll its card; on the phone a long text would take the drags the swipes test makes.
        ...(name === 'Q1' ? ['--body', 'A paragraph of the reasons behind it. '.repeat(40)] : [])]
    // A button and no answer to give: a notice, not a question (InboxRule.IsQuestion). It needs the user because it says the choice
    // is theirs (NeedsYou.Of); kind action alone is an agent's to do.
    : ['--demand', 'decide', '--action', 'ok=Okay:event'];
  return `& ${psQuote(bc)} ${[...common, ...shape].map(psQuote).join(' ')} | Out-Null; Start-Sleep -Milliseconds 300`;
}

/** Opens a pwsh tile that posts `names` (questions unless named `update`) in order, oldest first. */
async function post(page: Page, token: string, names: string[]): Promise<void> {
  const before = await processTabs(page).count();
  const script = [...names.map((n) => postLine(token, n, !n.startsWith('update'))), `Write-Host 'posted-${token}'`].join('; ');
  const encoded = Buffer.from(script, 'utf16le').toString('base64');
  if (!(await textarea(page).isVisible())) {
    await processTabs(page).filter({ has: page.getByTestId('console-icon') }).first().click();
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
  }
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded}`);
  await textarea(page).press('Enter');
  await expect.poll(() => processTabs(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
  await expect.poll(() => screens(page), { timeout: 60_000, message: 'the posts never went out' }).toContain(`posted-${token}`);
  void terminals;
}

async function openWindow(page: Page): Promise<void> {
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

const onScreen = (page: Page, text: string) => expect(queue(page).locator('[data-testid="post-card"]')).toContainText(text, { timeout: 15_000 });

test.describe('question panels: the next one opens, and Skip', () => {
  test.setTimeout(240_000);
  test.afterEach(async ({ page }) => {
    // The update is only to be read, or its dismissal on the phone was still on its way: the next spec's window would open with it.
    await putAllAway(page).catch((e) => console.log(`[question-advance] not put away: ${e}`));
    await closeAllSessions().catch(() => {});
  });

  test('answer, skip, answer, the skipped comes back, answer: All caught up; a dismissal advances too', async ({ page }) => {
    const t = randomUUID().slice(0, 6);
    await openWindow(page);
    await clearQuestions(page);
    await post(page, t, ['Q1', 'Q2', 'Q3']);
    await expect(page.getByTestId('questions-pill')).toBeVisible({ timeout: 30_000 });

    // The count reads the oldest question out, and a press opens its card (not the tile of the terminal that asked).
    await expect(page.getByTestId('questions-pill-words')).toContainText(`Q1 ${t}`, { timeout: 15_000 });
    await page.getByTestId('questions-pill').click();
    await expect(queue(page)).toBeVisible();
    await showQuestion(page, `Q1 ${t}`);
    // The dialog says the question once, and in a short window its Answer row is whole, above the footer.
    await expect(queue(page).locator('[data-testid="post-card"]').getByText(`Q1 ${t}`, { exact: true })).toHaveCount(1);
    const size = page.viewportSize()!;
    await page.setViewportSize({ width: 1280, height: 420 });
    const send = (await queue(page).getByTestId('post-send').boundingBox())!;
    const panel = (await queue(page).boundingBox())!;
    expect(send.y + send.height, 'the Answer row runs out of the panel').toBeLessThanOrEqual(panel.y + panel.height);
    await expect(queue(page).getByRole('heading', { name: `Q1 ${t}` }), 'the question scrolled away').toBeInViewport();
    await page.setViewportSize(size);
    const answer = async (label = 'Alpha') => {
      const card = queue(page).locator('[data-testid="post-card"]');
      await card.getByRole('button', { name: new RegExp(label) }).first().click();
      await card.getByTestId('post-send').click();
    };

    await answer();
    await onScreen(page, `Q2 ${t}`);
    // Focus is on the new question's first option.
    await expect(page.locator(':focus')).toHaveAttribute('data-option', 'a');

    await queue(page).getByTestId('notice-column-skip').click();
    await onScreen(page, `Q3 ${t}`);
    await expect(queue(page).getByTestId('notice-column-skipped')).toHaveText('1 skipped');

    await answer();
    await onScreen(page, `Q2 ${t}`);

    await answer();
    await expect(queue(page).getByTestId('notice-column-caught-up')).toContainText('All caught up');
    await expect(queue(page), 'the queue never closed itself').toBeHidden({ timeout: 10_000 });

    // ---- dismiss -----------------------------------------------------------------------------
    const d = randomUUID().slice(0, 6);
    await post(page, d, ['D1', 'D2']);
    await showQuestion(page, `D1 ${d}`);
    await queue(page).locator('[data-testid="post-card"]').getByRole('button', { name: 'Dismiss' }).click();
    await onScreen(page, `D2 ${d}`);
    await queue(page).locator('[data-testid="post-card"]').getByRole('button', { name: 'Dismiss' }).click();
    await expect(queue(page).getByTestId('notice-column-caught-up')).toBeVisible();
  });

  test('opened from inside a focused terminal it has the keyboard: nothing typed at it reaches the program', async ({ page }) => {
    const t = randomUUID().slice(0, 6);
    await openWindow(page);
    await clearQuestions(page);
    await post(page, t, ['T1']);
    await expect(page.getByTestId('questions-pill')).toBeVisible({ timeout: 30_000 });

    // The tile that asked is a pwsh at its prompt, which echoes every key it gets.
    const program = terminals(page).last();
    await program.click({ position: { x: 20, y: 6 } });
    await expect.poll(() => program.evaluate((el) => el.contains(document.activeElement))).toBe(true);
    await runLeader(page, 'agents', 'questions:open');
    await onScreen(page, `T1 ${t}`);
    await page.keyboard.type('xqx');
    await page.keyboard.press('1');
    await expect(page.locator(':focus')).toHaveAttribute('aria-pressed', 'true');
    await page.keyboard.press('Escape');
    await expect(queue(page)).toBeHidden();

    // Typed after them, in the terminal itself: once its echo shows, theirs would have shown too.
    await program.click({ position: { x: 20, y: 6 } });
    await page.keyboard.type(`after-${t}`);
    await expect.poll(() => screens(page), { timeout: 15_000 }).toContain(`after-${t}`);
    expect(await screens(page), 'keys meant for the question were typed into the terminal').not.toContain('xqx');
  });

  test('by keyboard only: Ctrl+Alt+Q, a number key and Enter, S, J/K, and Esc never answers', async ({ page }) => {
    const t = randomUUID().slice(0, 6);
    await openWindow(page);
    await clearQuestions(page);
    await post(page, t, ['K1', 'K2', 'K3']);
    await expect(page.getByTestId('questions-pill')).toBeVisible({ timeout: 30_000 });
    // The new tile has the keyboard, and a focused terminal owns every key: the shortcut is the window's only
    // off a terminal. Leave it (no click: this test is keyboard-only).
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    await page.keyboard.press('Control+Alt+q');
    await expect(queue(page)).toBeVisible();
    await onScreen(page, `K1 ${t}`);

    // J / K step through the round, and come back.
    await page.keyboard.press('j');
    await onScreen(page, `K2 ${t}`);
    await page.keyboard.press('k');
    await onScreen(page, `K1 ${t}`);

    // 1 picks Alpha, Enter answers: the next one opens.
    await page.keyboard.press('1');
    await expect(page.locator(':focus')).toHaveAttribute('aria-pressed', 'true');
    await page.keyboard.press('Enter');
    await onScreen(page, `K2 ${t}`);
    await expect(page.getByTestId('notice-column-announce')).toContainText('left');

    // S skips: K3; Enter with nothing picked takes the recommended one (Bravo).
    await page.keyboard.press('s');
    await onScreen(page, `K3 ${t}`);
    await page.keyboard.press('Enter');
    await onScreen(page, `K2 ${t}`);

    // Esc on a question closes the queue and answers nothing: it still asks.
    await page.keyboard.press('Escape');
    await expect(queue(page)).toBeHidden();
    await expect(page.getByTestId('questions-pill')).toContainText('1 needs you');

    // Back by keyboard (closing gave the keyboard back to where it was, a terminal: leave it first), the key list,
    // and the last answer: All caught up.
    await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
    await page.keyboard.press('Control+Alt+q');
    await onScreen(page, `K2 ${t}`);
    await page.keyboard.press('?');
    await expect(page.getByTestId('notice-column-keys')).toBeVisible();
    await page.keyboard.press('2');
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('notice-column-caught-up')).toBeVisible();
    await expect(page.getByTestId('notice-column-announce')).toHaveText('All caught up');
  });
});

// ---- the phone ---------------------------------------------------------------------------------

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, hasTouch: true, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

const needs = (phone: Page) => phone.getByTestId('mobile-section-needs');
const rowFor = (phone: Page, text: string) => needs(phone).locator('[data-testid="mobile-row"]').filter({ hasText: text });
const currentRow = (phone: Page) => needs(phone).locator('[data-testid="mobile-row"][data-current]');

/** A synthetic finger drag (CDP touch events, which Chromium turns into pointer and touch events). */
async function drag(page: Page, from: { x: number; y: number }, to: { x: number; y: number }, ms = 120, steps = 8): Promise<void> {
  const cdp = await page.context().newCDPSession(page);
  const at = (x: number, y: number) => [{ x, y, id: 1 }];
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: at(from.x, from.y) });
  for (let i = 1; i <= steps; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: at(from.x + ((to.x - from.x) * i) / steps, from.y + ((to.y - from.y) * i) / steps) });
    await page.waitForTimeout(ms / steps);
  }
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await cdp.detach();
}

/** Where a swipe on `row` starts: its headline, never a control. */
async function grip(row: Locator): Promise<{ x: number; y: number }> {
  // Once it has stopped moving: the round scrolls the new current row into view (smoothly, unless reduced motion).
  const head = row.locator('h3.headline');
  let last = '';
  for (let i = 0; i < 20; i++) {
    const b = await head.boundingBox();
    const now = JSON.stringify(b);
    if (b && now === last) return { x: b.x + b.width / 2, y: b.y + b.height / 2 };
    last = now;
    await row.page().waitForTimeout(100);
  }
  const box = (await head.boundingBox())!;
  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
}

// The daemon keeps posts when their terminals end, and the next spec's window opened its panel with them.
test('closeAllSessions leaves nothing posted for the next window', async ({ page }) => {
  test.setTimeout(120_000);
  const token = randomUUID().slice(0, 6);
  const listed = () => page.evaluate(async (token) => {
    const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as { request(type: string, payload: unknown): Promise<{ posts: { title?: string; dismissedAt?: string | null }[] }> };
    return (await request('post:list', {})).posts.filter((p) => !p.dismissedAt && p.title?.includes(token)).length;
  }, token);
  await openWindow(page);
  await post(page, token, ['Q1', 'update']);
  await expect.poll(listed).toBe(2);
  await openWindow(page);
  expect(await listed()).toBe(0);
  await expect(queue(page)).toBeHidden();
});

// The panel closes by itself after its last question. Here it does so while its × is being pressed.
test('dismissQuestions copes with a panel that closes by itself', async ({ page }) => {
  test.setTimeout(30_000);
  await page.setContent('<aside data-testid="notice-column">Caught up <button data-testid="notice-column-close" disabled>×</button></aside>');
  await page.evaluate(() => { setTimeout(() => document.querySelector('aside')!.remove(), 1_000); });
  await dismissQuestions(page);
  await expect(queue(page)).toBeHidden();
});

test.describe('question panels on the phone', () => {
  test.setTimeout(240_000);
  test.afterEach(async ({ page }) => {
    // The update is only to be read, or its dismissal on the phone was still on its way: the next spec's window would open with it.
    await putAllAway(page).catch((e) => console.log(`[question-advance] not put away: ${e}`));
    await closeAllSessions().catch(() => {});
  });

  test('a hardware keyboard: Esc dismisses an update and never answers a question', async ({ page, browser, baseURL }) => {
    const t = randomUUID().slice(0, 6);
    await openWindow(page);
    await clearQuestions(page);
    const phone = await openPhone(browser, baseURL);
    try {
      await post(page, t, ['update', 'P1']);
      const update = rowFor(phone, `update ${t}`);
      const q = rowFor(phone, `P1 ${t}`);
      await expect(update).toBeVisible({ timeout: 30_000 });
      await expect(q).toBeVisible();

      await q.getByRole('radio').first().focus({ timeout: 10_000 });
      await phone.keyboard.press('Escape');
      await expect(q, 'Esc answered or removed the question').toBeVisible();
      await expect(q.getByTestId('mobile-answered')).toHaveCount(0);

      await update.getByTestId('mobile-dismiss').focus({ timeout: 10_000 });
      await phone.keyboard.press('Escape');
      await expect(update, 'Esc did not dismiss the update').toHaveCount(0, { timeout: 15_000 });

      // A number key and Enter answer the question; nothing is left: All caught up.
      await q.getByRole('radio').first().focus({ timeout: 10_000 });
      await phone.keyboard.press('1');
      await phone.keyboard.press('Enter');
      await expect(q, 'the answer did not take it out of Needs you').toHaveCount(0, { timeout: 15_000 });
      if ((await needs(phone).locator('[data-testid="mobile-row"]').count()) === 0) {
        await expect(phone.getByTestId('mobile-caught-up')).toBeVisible({ timeout: 15_000 });
      }
    } catch (error) {
      console.log(`[question-advance] phone:\n${(await phone.locator('main').innerText().catch(() => '')).slice(-3000)}`);
      throw error;
    } finally {
      await phone.context().close();
    }
  });

  test('swipes: left / right move, up dismisses an update and skips a question, a vertical drag scrolls', async ({ page, browser, baseURL }, testInfo) => {
    const t = randomUUID().slice(0, 6);
    await openWindow(page);
    await clearQuestions(page);
    const phone = await openPhone(browser, baseURL);
    try {
      await post(page, t, ['S1', 'S2', 'update', 'S3']);
      for (const n of ['S1', 'S2', 'S3', 'update']) await expect(rowFor(phone, `${n} ${t}`)).toBeVisible({ timeout: 30_000 });
      await expect(phone.getByTestId('mobile-swipe-hint')).toBeVisible();
      const width = phone.viewportSize()!.width;
      const pos = phone.getByTestId('mobile-needs-position');

      // Make S1 current, then swipe left: the next panel; right: back.
      await rowFor(phone, `S1 ${t}`).locator('h3.headline').click();
      await expect(rowFor(phone, `S1 ${t}`)).toHaveAttribute('data-current');
      const before = await pos.innerText();
      let g = await grip(currentRow(phone));
      await drag(phone, g, { x: g.x - width * 0.45, y: g.y + 4 });
      await expect(pos).not.toHaveText(before);
      await expect(rowFor(phone, `S1 ${t}`)).not.toHaveAttribute('data-current');
      g = await grip(currentRow(phone));
      await drag(phone, g, { x: g.x + width * 0.45, y: g.y + 4 });
      await expect(pos).toHaveText(before);
      await expect(phone.getByTestId('mobile-swipe-hint'), 'the hint is one-time').toHaveCount(0);
      await phone.screenshot({ path: testInfo.outputPath('phone-round.png') });

      // A vertical drag on a card's body is the page's scroll: nothing pages, nothing is skipped, the list scrolls.
      const main = phone.locator('main');
      const canScroll = await main.evaluate((m) => m.scrollHeight > m.clientHeight + 40);
      await main.evaluate((m) => m.scrollTo(0, 0));
      const body = (await currentRow(phone).boundingBox())!;
      const from = { x: body.x + 6, y: body.y + body.height - 8 };
      await drag(phone, from, { x: from.x, y: from.y - 160 }, 300, 12);
      await expect(pos).toHaveText(before);
      await expect(needs(phone).locator('[data-skipped]')).toHaveCount(0);
      if (canScroll) await expect.poll(() => main.evaluate((m) => m.scrollTop), { message: 'the drag did not scroll' }).toBeGreaterThan(0);

      // Swipe up from a question's title (its grip): skipped, not answered — still in Needs you.
      const s1 = rowFor(phone, `S1 ${t}`);
      await main.evaluate((m) => m.scrollTo(0, 0));
      g = await grip(s1);
      await drag(phone, g, { x: g.x, y: g.y - 140 }, 80, 4);
      await expect(s1).toHaveAttribute('data-skipped', /.*/, { timeout: 5_000 });
      await expect(s1.getByTestId('mobile-answered')).toHaveCount(0);
      await expect(needs(phone).getByTestId('mobile-needs-skipped')).toHaveText('1 skipped');

      // Swipe up on the update: dismissed (on its host, after the Undo window).
      const update = rowFor(phone, `update ${t}`);
      await update.scrollIntoViewIfNeeded();
      // Slowly, as a thumb does: the title is the grip, where nothing scrolls, so the speed does not matter.
      g = await grip(update);
      await drag(phone, g, { x: g.x, y: g.y - 140 }, 600, 10);
      await expect(update, 'a swipe up did not dismiss the update').toHaveCount(0, { timeout: 15_000 });
    } finally {
      await phone.context().close();
    }
  });
});
