// e2e: linux
/**
 * The phone's terminal view wraps long lines and makes links tappable (docs/design/web-client/DESIGN.md, "Mobile UI ›
 * Terminal view"), on a phone viewport against the same backend the desktop window uses.
 *
 * A plain program in a desktop terminal prints a line far wider than the terminal (so the desktop's emulator
 * soft-wraps it over several rows), a web address, a file path with a line number, and an OSC 8 hyperlink, then
 * waits. The phone opens it from the Terminals tab and must show:
 *  - the long line as ONE line wrapped at the phone's width (the daemon says which rows continue the row above), and
 *    the exact grid one tap away, row for row at the desktop's own cols×rows;
 *  - the address and the OSC 8 link as links that open in the phone's browser (the OSC 8 one at its target, not its
 *    text), and the path as a tap that opens a sheet with the path and its line;
 *  - the desktop terminal's geometry untouched throughout.
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, settled, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** The desktop's inline terminal that shows `needle`: its xterm's geometry. */
async function desktopGeometry(page: Page, needle: string): Promise<{ cols: number; rows: number } | null> {
  return page.evaluate(({ needle, active }) => {
    for (const el of Array.from(document.querySelectorAll(`${active} .xterm`))) {
      const term = (el as HTMLElement & { __beagleXterm?: { cols: number; rows: number; buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }).__beagleXterm;
      if (!term) continue;
      let text = '';
      for (let i = 0; i < term.buffer.active.length; i++) text += term.buffer.active.getLine(i)?.translateToString(true) ?? '';
      if (text.includes(needle)) return { cols: term.cols, rows: term.rows };
    }
    return null;
  }, { needle, active: ACTIVE });
}

test.describe('mobile terminal: wrapped lines and links', () => {
  test.setTimeout(180_000);

  test('a long line wraps at the phone’s width; addresses, OSC 8 links and file paths are tappable', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-wrap-${token}-`));
    const script = join(dir, 'wrap.js');
    const long = `LONG-${token}-${'abcdefghij'.repeat(40)}-END-${token}`;
    writeFileSync(script, [
      `process.stdout.write(${JSON.stringify(long)} + '\\r\\n');`,
      `process.stdout.write('see https://example.com/beagle-${token} and src/lib/app-${token}.ts:42 here\\r\\n');`,
      `process.stdout.write('\\x1b]8;;https://example.org/osc-${token}\\x1b\\\\sign in here\\x1b]8;;\\x1b\\\\ ok-${token}\\r\\n');`,
      'setInterval(() => {}, 1 << 30);',
      ''
    ].join('\n'));

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `node '${script}'`);
    await expect(page.locator(`${ACTIVE} .xterm`).filter({ hasText: `ok-${token}` }).first()).toBeVisible({ timeout: 30_000 });
    const before = await settled(async () => (await desktopGeometry(page, `ok-${token}`))!);
    expect(before.cols, 'the line must be wider than the desktop terminal, so the desktop wrapped it').toBeLessThan(long.length);

    const phone = await openPhone(browser, baseURL);
    // The links' targets answer locally: the test checks where a tap goes, not the internet.
    await phone.context().route(/https:\/\/example\.(com|org)\//, (route) => route.fulfill({ status: 200, contentType: 'text/html', body: '<p>ok</p>' }));
    try {
      await phone.getByTestId('mobile-refresh').tap();
      await phone.getByTestId('mobile-tab-terminals').tap();
      const card = phone.getByTestId('mobile-terminal-card').filter({ hasText: /node/i }).first();
      await expect(card, 'the program never reached the Terminals tab').toBeVisible({ timeout: 30_000 });
      await card.tap();

      const view = phone.getByTestId('terminal-view');
      const screen = view.getByTestId('watch-screen');
      await expect(screen).toContainText(`ok-${token}`, { timeout: 30_000 });

      // ---- wrapped by default: the soft-wrapped rows are one line, wrapped again at the phone's width ----------
      await expect(screen).toHaveAttribute('data-wrap', 'true');
      const longLines = screen.locator('.line').filter({ hasText: `END-${token}` });
      await expect(longLines).toHaveCount(1);
      expect((await longLines.first().innerText()).replace(/\s+/g, '')).toContain(long);
      const lineBox = (await longLines.first().boundingBox())!;
      const screenBox = (await screen.boundingBox())!;
      expect(lineBox.width, 'the line fits the phone: nothing to pan sideways').toBeLessThanOrEqual(screenBox.width);
      expect(lineBox.height, 'and it wraps onto several lines of the phone').toBeGreaterThan(40);
      await phone.screenshot({ path: testInfo.outputPath('mobile-terminal-wrapped.png') });

      // ---- links ---------------------------------------------------------------------------------------------
      const url = screen.locator(`[data-testid="watch-link"][data-href="https://example.com/beagle-${token}"]`);
      await expect(url).toHaveCount(1);
      await expect(url).toHaveAttribute('target', '_blank');
      const osc = screen.locator(`[data-testid="watch-link"][data-href="https://example.org/osc-${token}"]`);
      await expect(osc, 'the OSC 8 hyperlink is a link to its target').toHaveText('sign in here');

      const popup = phone.context().waitForEvent('page');
      await url.tap();
      const opened = await popup;
      await opened.waitForURL(`https://example.com/beagle-${token}`);
      await opened.close();

      const path = screen.locator(`[data-testid="watch-path"][data-path="src/lib/app-${token}.ts"]`);
      await expect(path).toHaveAttribute('data-line', '42');
      await path.tap();
      const sheet = phone.getByTestId('path-sheet');
      await expect(sheet).toBeVisible();
      await expect(sheet.getByTestId('path-sheet-path')).toHaveText(`src/lib/app-${token}.ts:42`);
      await phone.screenshot({ path: testInfo.outputPath('mobile-terminal-path-sheet.png') });
      await sheet.getByTestId('path-sheet-close').tap();
      await expect(sheet).toHaveCount(0);

      // ---- the exact grid, one tap away, and remembered --------------------------------------------------------
      await view.getByTestId('watch-wrap-toggle').tap();
      await expect(screen).toHaveAttribute('data-wrap', 'false');
      await expect(screen).toHaveAttribute('data-cols', String(before.cols));
      await expect(screen.locator('.row')).toHaveCount(before.rows);
      await expect(screen.locator(`[data-testid="watch-link"][data-href="https://example.com/beagle-${token}"]`)).toHaveCount(1);
      expect(await phone.evaluate(() => localStorage.getItem('beagle.mobile.terminalWrap'))).toBe('grid');

      // The desktop terminal kept its size the whole time.
      expect(await desktopGeometry(page, `ok-${token}`)).toEqual(before);
    } catch (error) {
      console.log(`[mobile wrap] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
