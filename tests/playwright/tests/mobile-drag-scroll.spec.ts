// e2e: windows: local shell or ConPTY terminal
/**
 * Drag to scroll on the phone's terminal view (src/mobile/drag-scroll.ts, src/lib/utils/touch-scroll.ts): a
 * one-finger vertical swipe over a full-screen program sends it what a mouse wheel over the desktop's xterm would.
 *
 *  - alt screen + SGR mouse (Claude Code's fullscreen mode): wheel reports, button 64 for a finger moving down
 *  - alt screen, no mouse: Up/Down arrows
 *  - normal buffer, no mouse: nothing is typed — the drag pans the view
 *
 * The program is mock-scroll-tui.js behind a launcher named `claude`, so the phone may type into it; it redraws a
 * `SCROLL wheelUp=… arrowUp=…` line on every input, which the phone's own watched screen then shows. The swipes are
 * real touches (CDP Input.dispatchTouchEvent), so the browser's touch-action and scrolling are in play.
 */

import { test, expect, type Page, type Browser, type Locator } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-scroll-tui.js');

function writeLauncher(token: string, mode: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-scroll-${token}-`));
  if (isWindows) {
    const path = join(dir, 'claude.cmd');
    writeFileSync(path, `@node "${MOCK}" ${token} ${mode}\r\n`);
    return path;
  }
  const path = join(dir, 'claude');
  writeFileSync(path, `#!/bin/sh\nexec node '${MOCK}' ${token} ${mode}\n`);
  chmodSync(path, 0o755);
  return path;
}

async function desktopText(page: Page, token: string): Promise<string> {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const term = el.__beagleXterm;
      if (!term) continue;
      let text = '';
      for (let i = 0; i < term.buffer.active.length; i++) text += (term.buffer.active.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(`agent-${tok}`)) return text;
    }
    return '';
  }, { tok: token, active: ACTIVE });
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ baseURL, viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 3 });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** A real one-finger swipe from (x, y0) to (x, y1). */
async function swipe(page: Page, x: number, y0: number, y1: number, steps = 12) {
  const cdp = await page.context().newCDPSession(page);
  const at = (y: number) => [{ x, y, id: 1 }];
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: at(y0) });
  for (let i = 1; i <= steps; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: at(y0 + ((y1 - y0) * i) / steps) });
    await page.waitForTimeout(16);
  }
  // Hold still before lifting, so the release is not a fling: the counts below are the drag's alone.
  await page.waitForTimeout(150);
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await cdp.detach();
}

async function centre(locator: Locator): Promise<{ x: number; y: number }> {
  const box = (await locator.boundingBox())!;
  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
}

/** The phone's own SCROLL line, as numbers. */
type ScrollCounts = { wheelUp: number; wheelDown: number; arrowUp: number; arrowDown: number; other: number; last: string; byte: string };

async function counts(screen: Locator): Promise<ScrollCounts> {
  const text = (await screen.innerText()).replace(/\s+/g, ' ');
  const m = /SCROLL wheelUp=(\d+) wheelDown=(\d+) arrowUp=(\d+) arrowDown=(\d+) other=(\d+) last=(\S+) byte=(\S+)/.exec(text);
  if (!m) return { wheelUp: -1, wheelDown: -1, arrowUp: -1, arrowDown: -1, other: -1, last: '', byte: '' };
  return { wheelUp: +m[1], wheelDown: +m[2], arrowUp: +m[3], arrowDown: +m[4], other: +m[5], last: m[6], byte: m[7] };
}

async function openTui(page: Page, browser: Browser, baseURL: string | undefined, mode: string) {
  const token = randomUUID().slice(0, 8);
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
  // The phone first, and no `claude` on it: the previous test's, just closed, can still be listed for a moment, and
  // with only it listed a later "exactly one" would pick it (tapping it opens nothing).
  const phone = await openPhone(browser, baseURL);
  const rows = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i });
  await expect(rows).toHaveCount(0, { timeout: 45_000 });
  await runCommand(page, `/x ${writeLauncher(token, mode).replace(/\\/g, '/')}`);
  await expect.poll(() => desktopText(page, token), { timeout: 30_000 }).toContain('SCROLL wheelUp=0');
  await expect(rows).toHaveCount(1, { timeout: 45_000 });
  const row = rows.first();
  await expect(row).toBeVisible();
  await row.getByTestId('mobile-open-terminal').tap();
  const view = phone.getByTestId('terminal-view');
  const screen = view.getByTestId('watch-screen');
  await expect(screen).toContainText('SCROLL wheelUp=0', { timeout: 30_000 });
  return { token, phone, view, screen };
}

test.describe('mobile drag to scroll', () => {
  test.setTimeout(180_000);

  test.afterEach(async () => {
    await closeAllSessions();
  });

  test('over Claude Code’s fullscreen mode (alt screen, SGR mouse) a swipe is wheel reports at the finger', async ({ page, browser, baseURL }, testInfo) => {
    const { token, phone, screen } = await openTui(page, browser, baseURL, 'mouse');
    try {
      await expect(screen).toHaveAttribute('data-drag', 'wheel');
      const pan = screen.locator('.pan');
      const c = await centre(pan);
      // Finger down 150px: earlier content, wheel UP.
      await swipe(phone, c.x, c.y - 75, c.y + 75);
      await expect.poll(async () => (await counts(screen)).wheelUp, { timeout: 15_000 }).toBeGreaterThanOrEqual(3);
      const up = await counts(screen);
      expect(up.wheelDown).toBe(0);
      expect(up.arrowUp + up.arrowDown + up.other, 'a drag typed something other than wheel reports').toBe(0);
      // At the finger: well inside the 120×N grid, not 1,1.
      const [col, row] = up.last.split(',').map(Number);
      expect(col).toBeGreaterThan(1);
      expect(row).toBeGreaterThan(1);

      await swipe(phone, c.x, c.y + 75, c.y - 75);
      await expect.poll(async () => (await counts(screen)).wheelDown, { timeout: 15_000 }).toBeGreaterThanOrEqual(3);
      // The program saw them too, on the desktop.
      await expect.poll(() => desktopText(page, token), { timeout: 15_000 }).toMatch(/wheelDown=[3-9]/);
      // A scroll is quiet: no "Sent." for each notch.
      await expect(phone.getByTestId('terminal-status')).toHaveCount(0);
      await phone.screenshot({ path: testInfo.outputPath('mobile-drag-wheel.png') });
    } finally {
      await phone.context().close();
    }
  });

  test('on the alternate screen without mouse reporting a swipe is arrows', async ({ page, browser, baseURL }) => {
    const { phone, screen } = await openTui(page, browser, baseURL, 'nomouse');
    try {
      await expect(screen).toHaveAttribute('data-drag', 'arrows');
      const c = await centre(screen.locator('.pan'));
      await swipe(phone, c.x, c.y + 75, c.y - 75);
      await expect.poll(async () => (await counts(screen)).arrowDown, { timeout: 15_000 }).toBeGreaterThanOrEqual(3);
      await swipe(phone, c.x, c.y - 75, c.y + 75);
      await expect.poll(async () => (await counts(screen)).arrowUp, { timeout: 15_000 }).toBeGreaterThanOrEqual(3);
      const n = await counts(screen);
      expect(n.wheelUp + n.wheelDown + n.other).toBe(0);
    } finally {
      await phone.context().close();
    }
  });

  test('in the normal buffer a swipe pans the view and types nothing', async ({ page, browser, baseURL }) => {
    const { phone, screen } = await openTui(page, browser, baseURL, 'scroll');
    try {
      await expect(screen).toHaveAttribute('data-drag', 'none');
      // Larger text, so the screen is taller than the view and there is something to pan.
      for (let i = 0; i < 4; i++) await phone.getByTestId('watch-zoom-in').tap();
      const pan = screen.locator('.pan');
      await pan.evaluate((el) => (el.scrollTop = el.scrollHeight));
      const before = await pan.evaluate((el) => el.scrollTop);
      expect(before, 'the zoomed screen does not overflow, so the pan cannot be checked').toBeGreaterThan(0);
      const c = await centre(pan);
      await swipe(phone, c.x, c.y - 120, c.y + 120);
      await expect.poll(() => pan.evaluate((el) => el.scrollTop), { timeout: 5_000 }).toBeLessThan(before);
      await phone.waitForTimeout(1_000);
      const n = await counts(screen);
      expect(n.wheelUp + n.wheelDown + n.arrowUp + n.arrowDown + n.other, 'a drag in the normal buffer typed into the program').toBe(0);
    } finally {
      await phone.context().close();
    }
  });

  test('Ctrl is a menu: Ctrl+R reaches the program as \\x12 and the menu closes', async ({ page, browser, baseURL }) => {
    const { phone, view, screen } = await openTui(page, browser, baseURL, 'mouse');
    try {
      await view.getByTestId('terminal-keys-toggle').tap();
      await view.locator('[data-testid="terminal-keys-more"] [data-key="ctrl"]').tap();
      const menu = view.getByTestId('terminal-ctrl-menu');
      await expect(menu).toBeVisible();
      await expect(menu).toBeInViewport();
      for (const box of await menu.locator('button').evaluateAll((els) => els.map((e) => e.getBoundingClientRect().toJSON()))) {
        expect(box.height).toBeGreaterThanOrEqual(43.5);
        expect(box.width).toBeGreaterThanOrEqual(43.5);
      }
      // The compose box stays reachable under it.
      await expect(view.getByTestId('terminal-compose')).toBeInViewport();
      await menu.locator('[data-ch="R"]').tap();
      await expect(menu).toHaveCount(0);
      await expect.poll(async () => (await counts(screen)).byte, { timeout: 15_000 }).toBe('12');
      expect((await counts(screen)).other).toBe(1);
    } finally {
      await phone.context().close();
    }
  });
});
