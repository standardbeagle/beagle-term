// e2e: linux
/**
 * Rich status items, end to end (docs/features/status-items.md, "Rich items"): a real `bctl status set --rich` from a
 * terminal reaches the status bar as segments with their own tone, meter and click, and its structured tooltip opens
 * as a formatted card — sections, rows with label / value / meter, a muted note — instead of the native tooltip. The
 * same terminal's plain item is still a plain item.
 *
 * The card is screenshotted into the test's output directory (`status-card.png`) so a reviewer can see the type scale. A second desktop exists
 * throughout: the status bar is the window's, so it shows the item there too (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

test.describe('rich status items', () => {
  test.setTimeout(240_000);

  test('segments, meters and a formatted tooltip reach the status bar from bctl', async ({ browser }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const bctl = buildBctl();
    const key = `usage-${token}`;
    const click = `pwsh -NoLogo -NoProfile -NoExit -Command echo seg-${token}`;
    const rich = JSON.stringify({
      icon: '◆',
      segments: [
        { text: '✻ 0%', tone: 'bad', title: `alice ${token}: out in ~3h`, click, meter: { value: 100, max: 100 } },
        { text: '◎ 86%', tone: 'ok', meter: { value: 14, max: 100 } }
      ],
      tooltip: [
        { heading: '10 accounts on 7 hosts · 2 low', note: 'click a segment to open its account' },
        { heading: '✻ Claude · alice@example.com (max 20x)', rows: [
          { label: 'week', value: '0% left · resets in 4d 7h', tone: 'bad', meter: { value: 100, max: 100 } },
          { label: 'burn', value: 'out in ~3h · 12%/h', tone: 'bad' }
        ] },
        { heading: '◎ Codex · dev@example.com (pro)', rows: [
          { label: 'week', value: '86% left · resets in 5d 17h', meter: { value: 14, max: 100 } }
        ], note: `<b>markup ${token}</b> is shown as text` }
      ]
    });

    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const mainTab = (await tabs(page).count()) - 1;
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- a terminal that sets the items ------------------------------------------------------
      const initial = await processTabs(page).count();
      const script = Buffer.from(
        `Write-Output 'setter-${token}'; $bc = '${bctl}'; `
        + `$rich = ${psQuote(rich)}`,
        'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'the tile never ran its script' })
        .toContain(`setter-${token}`);
      const term = terminals(page).last();
      await typeIn(page, term, `& $bc status set ${key} '✻ 0% ◎ 86%' --rich $rich; "rich=$LASTEXITCODE"`);
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'bctl status set --rich failed' }).toMatch(/rich=0/);
      await typeIn(page, term, `& $bc status set plain-${token} 'plain ${token}' --title 'just text'; "plain=$LASTEXITCODE"`);
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'bctl status set failed' }).toMatch(/plain=0/);

      // ---- on the bar: two segments, each with its tone and meter ------------------------------
      const item = page.locator('[data-testid="status-items"] [data-testid="status-item-segmented"]', { has: page.getByRole('button', { name: new RegExp(token) }) });
      await expect(item, 'the rich item did not reach the status bar').toBeVisible({ timeout: 30_000 });
      const segs = item.getByTestId('status-segment');
      await expect(segs).toHaveCount(2);
      await expect(segs.nth(0)).toContainText('✻ 0%');
      await expect(segs.nth(1)).toContainText('◎ 86%');
      await expect(segs.nth(0)).toHaveClass(/tone-bad/);
      await expect(segs.nth(1)).toHaveClass(/tone-ok/);
      await expect(segs.nth(0).getByRole('meter')).toHaveAttribute('aria-valuenow', '100');
      await expect(item.locator('.status-icon')).toHaveText('◆');

      // The plain item is what it always was: its tooltip is the native one.
      const plain = page.locator('[data-testid="status-items"] .status-item', { hasText: `plain ${token}` });
      await expect(plain).toBeVisible();
      await expect(plain).toHaveAttribute('title', /just text/);

      // ---- the formatted tooltip: the second segment has no title of its own ------------------
      await segs.nth(1).hover();
      const card = page.getByTestId('status-card');
      await expect(card, 'the structured tooltip did not open').toBeVisible({ timeout: 5_000 });
      await expect(card.getByTestId('status-card-section')).toHaveCount(3);
      await expect(card.locator('h3').nth(1)).toHaveText('✻ Claude · alice@example.com (max 20x)');
      await expect(card.getByTestId('status-card-row').first()).toContainText('0% left · resets in 4d 7h');
      await expect(card.getByRole('meter').first()).toHaveAttribute('aria-valuenow', '100');
      await expect(card).toContainText(`<b>markup ${token}</b> is shown as text`);
      await expect(card.locator('b')).toHaveCount(0);
      // Values line up: tabular numbers; the heading line is bold, the labels muted.
      expect(await card.locator('dd').first().evaluate((el) => getComputedStyle(el).fontVariantNumeric)).toContain('tabular-nums');
      expect(Number(await card.getByTestId('status-card-lead').evaluate((el) => getComputedStyle(el).fontWeight))).toBeGreaterThanOrEqual(600);
      const shot = testInfo.outputPath('status-card.png');
      const box = (await card.boundingBox())!;
      const bar = (await item.boundingBox())!;
      const top = Math.max(0, box.y - 8);
      await page.screenshot({ path: shot, clip: { x: Math.max(0, Math.min(box.x, bar.x) - 8), y: top,
        width: Math.max(box.x + box.width, bar.x + bar.width) - Math.min(box.x, bar.x) + 16,
        height: bar.y + bar.height - top + 8 } });
      await testInfo.attach('status-card', { path: shot, contentType: 'image/png' });
      console.log(`[status-items-rich] card screenshot: ${shot}`);

      // A segment with its own title shows that, and what clicking it runs.
      await segs.nth(0).hover();
      await expect(card.getByTestId('status-card-lead')).toHaveText('✻ 0%', { timeout: 5_000 });
      await expect(card).toContainText(`alice ${token}: out in ~3h`);
      await expect(card).toContainText(`Click to run in a new terminal: ${click}`);

      // ---- the bar is the window's: the other desktop shows the item too -----------------------
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(item).toBeVisible();
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });

      // The plain item goes when its terminal clears it.
      await typeIn(page, term, `& $bc status clear plain-${token}; "cleared=$LASTEXITCODE"`);
      await expect(plain).toHaveCount(0, { timeout: 30_000 });

      // ---- a segment's click runs its own command in a new terminal (last: it opens a tile) ----
      // One that stays open: a program that ended well leaves the lists at once (ended-leave.ts).
      const before = await processTabs(page).count();
      await segs.nth(0).click();
      await expect(card).toHaveCount(0);
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the segment\'s click opened no terminal' })
        .toBeGreaterThan(before);
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'the new terminal did not run the segment\'s command' })
        .toMatch(new RegExp(`^seg-${token}`, 'm'));
    } catch (error) {
      console.log(`[status-items-rich] terminals at failure:\n${(await screens(page).catch(() => '')).slice(-3000)}`);
      throw error;
    } finally {
      await context.close();
      await closeAllSessions().catch(() => {});
    }
  });
});
