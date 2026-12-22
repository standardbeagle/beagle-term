// e2e: windows: local shell or ConPTY terminal
/**
 * The phone's key bar at real phone widths with the on-screen keyboard up: one row that never scrolls sideways,
 * Enter always on screen, every key a 44px target, and the rest behind ⋯ (src/mobile/key-bar.ts).
 *
 * The keyboard is simulated the way Chrome on Android with `interactive-widget=resizes-content` presents it: the
 * viewport shrinks by the keyboard's height while the compose box has focus. The terminal is the mock agent behind a
 * launcher named `claude` (as in mobile-terminal.spec.ts), so the phone may type into it, and it reports what it got.
 */

import { test, expect, type Page, type Browser } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-agent-prompt.js');
/** A typical on-screen keyboard's height in CSS px. */
const KEYBOARD_PX = 320;

function writeLauncher(token: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-keys-${token}-`));
  if (isWindows) {
    const path = join(dir, 'claude.cmd');
    writeFileSync(path, `@node "${MOCK}" ${token}\r\n`);
    return path;
  }
  const path = join(dir, 'claude');
  writeFileSync(path, `#!/bin/sh\nexec node '${MOCK}' ${token}\n`);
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

async function openPhone(browser: Browser, baseURL: string | undefined, width: number, height: number): Promise<Page> {
  const context = await browser.newContext({ baseURL, viewport: { width, height }, isMobile: true, hasTouch: true, deviceScaleFactor: 3 });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** Every key of the bar's row: its box, and whether the row scrolls. */
async function barGeometry(phone: Page) {
  return phone.evaluate(() => {
    const row = document.querySelector('[data-testid="terminal-keys"]') as HTMLElement;
    const keys = Array.from(row.querySelectorAll('button')).map((b) => {
      const r = b.getBoundingClientRect();
      return { key: b.dataset.key, left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height };
    });
    const vv = window.visualViewport;
    return {
      keys,
      scrolls: row.scrollWidth > row.clientWidth + 1,
      pageScrollsX: document.documentElement.scrollWidth > document.documentElement.clientWidth + 1,
      viewport: { width: vv?.width ?? window.innerWidth, height: vv?.height ?? window.innerHeight, top: vv?.offsetTop ?? 0 }
    };
  });
}

test.describe('mobile key bar', () => {
  test.setTimeout(240_000);

  for (const [width, height] of [[360, 740], [390, 844]] as const) {
    test(`at ${width}x${height} with the keyboard up, the bar fits, Enter is on screen, and ⋯ holds the rest`, async ({ page, browser, baseURL }, testInfo) => {
      const token = randomUUID().slice(0, 8);
      const launcher = writeLauncher(token);
      await closeAllSessions();
      await waitForSession(page, '/?auto-session');
      // The phone first, and no `claude` on it: the previous size's, just closed, can still be listed for a moment,
      // and with only it listed a later "exactly one" would pick it.
      const phone = await openPhone(browser, baseURL, width, height);
      const rows = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i });
      await expect(rows).toHaveCount(0, { timeout: 45_000 });
      await runCommand(page, `/x ${launcher.replace(/\\/g, '/')}`);
      await expect.poll(() => desktopText(page, token), { timeout: 30_000 }).toContain('Do you want to proceed?');
      try {
        await expect(rows).toHaveCount(1, { timeout: 45_000 });
        const row = rows.first();
        await row.getByTestId('mobile-open-terminal').tap();
        const view = phone.getByTestId('terminal-view');
        await expect(view.getByTestId('watch-screen')).toContainText('Do you want to proceed?', { timeout: 30_000 });
        // Past the menu, so the keys reach the agent's input line.
        await view.getByTestId('terminal-answer').first().tap();
        await expect.poll(() => desktopText(page, token), { timeout: 15_000 }).toContain('ANSWER:1');

        // ---- the keyboard comes up ----------------------------------------------------------------------------
        await view.getByTestId('terminal-compose').tap();
        await phone.setViewportSize({ width, height: height - KEYBOARD_PX });
        const enter = view.locator('[data-testid="terminal-key"][data-key="enter"]');
        await expect(enter).toBeInViewport({ ratio: 1 });

        await expect.poll(async () => (await barGeometry(phone)).keys.length).toBeGreaterThan(2);
        const g = await barGeometry(phone);
        await phone.screenshot({ path: testInfo.outputPath(`mobile-keybar-${width}.png`) });
        expect(g.scrolls, 'the key bar scrolls sideways').toBe(false);
        expect(g.pageScrollsX, 'the page scrolls sideways').toBe(false);
        expect(g.keys.at(-1)?.key).toBe('enter');
        for (const k of g.keys) {
          expect(k.width, `${k.key} is narrower than 44px`).toBeGreaterThanOrEqual(43.5);
          expect(k.height, `${k.key} is shorter than 44px`).toBeGreaterThanOrEqual(43.5);
          expect(k.left).toBeGreaterThanOrEqual(0);
          expect(k.right).toBeLessThanOrEqual(g.viewport.width + 0.5);
          expect(k.bottom).toBeLessThanOrEqual(g.viewport.top + g.viewport.height + 0.5);
        }
        // The most useful keys are on the row itself.
        const onRow = g.keys.map((k) => k.key);
        for (const k of ['esc', 'ctrlC', 'up', 'down', 'right']) expect(onRow).toContain(k);

        // ---- the keys work: Enter, then ⋯ → ← from the second row ---------------------------------------------
        await enter.tap();
        await expect.poll(async () => ((await desktopText(page, token)).match(/ENTER:/g) ?? []).length, { timeout: 15_000 }).toBe(1);

        const more = view.getByTestId('terminal-keys-toggle');
        await expect(more).toHaveAttribute('aria-expanded', 'false');
        await more.tap();
        const second = view.getByTestId('terminal-keys-more');
        await expect(second).toBeVisible();
        await expect(enter, 'Enter left the screen when ⋯ opened').toBeInViewport({ ratio: 1 });
        for (const box of await second.locator('button').evaluateAll((els) => els.map((e) => e.getBoundingClientRect().toJSON()))) {
          expect(box.height).toBeGreaterThanOrEqual(43.5);
          expect(box.right).toBeLessThanOrEqual(width + 0.5);
        }
        await phone.screenshot({ path: testInfo.outputPath(`mobile-keybar-${width}-more.png`) });
        await second.locator('[data-key="pageUp"]').tap();
        await expect(view.getByTestId('terminal-status')).toHaveAttribute('data-kind', 'sent', { timeout: 15_000 });
      } catch (error) {
        console.log(`[mobile keybar] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-1500)}`);
        throw error;
      } finally {
        await phone.context().close();
        await closeAllSessions();
      }
    });
  }
});
