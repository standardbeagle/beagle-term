// e2e: linux
/**
 * The phone's link menu (docs/design/web-client/DESIGN.md, "Mobile UI › Terminal view"): the same actions the desktop's
 * right-click menu offers (link-actions.ts), on a phone viewport against the same backend the desktop window uses.
 *
 * A plain program prints a web address and the absolute path of a real file, then waits. On the phone:
 *  - the Links button lists both, the newest first; choosing the path offers Open (the phone's file viewer, with the
 *    Transfer files scope), Download to this phone, Copy path and nothing the phone cannot do (no panel or file tree);
 *  - Download hands the path to the Files sheet and the file arrives as a browser download, byte for byte (the
 *    Transfer files scope is on for this page);
 *  - an address on the computer itself (localhost) is not followed by a tap: the sheet says the page is on the computer, and
 *    asks the computer to open it;
 *  - pressing and holding the address opens its sheet (Open in browser, Copy link) instead of the browser's menu.
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL, acceptDownloads: true });
  const phone = await context.newPage();
  await phone.goto('/m/?scopes=files');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

test.describe('mobile link menu', () => {
  test.setTimeout(180_000);

  test('the Links button and a held link open the shared link menu; a path downloads to the phone', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-links-${token}-`));
    const file = join(dir, `report-${token}.txt`).replace(/\\/g, '/');
    writeFileSync(file, `report ${token}\nsecond line\n`);
    const script = join(dir, 'links.js');
    writeFileSync(script, [
      `process.stdout.write('see https://example.com/menu-${token} first\\r\\n');`,
      `process.stdout.write('local http://localhost:5999/${token}/ page\\r\\n');`,
      `process.stdout.write('wrote ${file} ok-${token}\\r\\n');`,
      'setInterval(() => {}, 1 << 30);',
      ''
    ].join('\n'));

    // Answer browser:openExternal here instead of letting the backend launch a browser, and keep it.
    const opened: string[] = [];
    await page.routeWebSocket(/\/ws/, (ws) => {
      const server = ws.connectToServer();
      ws.onMessage((m) => {
        const msg = JSON.parse(String(m)) as { type?: string; payload?: { url?: string } };
        if (msg.type !== 'browser:openExternal') return server.send(m);
        opened.push(String(msg.payload?.url));
        ws.send(JSON.stringify({ type: 'browser:openExternal:result', payload: msg.payload }));
      });
    });

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `node '${script}'`);
    await expect(page.locator(`${ACTIVE} .xterm`).filter({ hasText: `ok-${token}` }).first()).toBeVisible({ timeout: 30_000 });

    const phone = await openPhone(browser, baseURL);
    try {
      await phone.getByTestId('mobile-refresh').tap();
      await phone.getByTestId('mobile-tab-terminals').tap();
      const card = phone.getByTestId('mobile-terminal-card').filter({ hasText: /node/i }).first();
      await expect(card, 'the program never reached the Terminals tab').toBeVisible({ timeout: 30_000 });
      await card.tap();
      const view = phone.getByTestId('terminal-view');
      const screen = view.getByTestId('watch-screen');
      await expect(screen).toContainText(`ok-${token}`, { timeout: 30_000 });

      // ---- the Links button: the screen's links, newest first ------------------------------------------------
      const linksButton = view.getByTestId('watch-links');
      expect((await linksButton.boundingBox())?.height ?? 0, 'a touch target').toBeGreaterThanOrEqual(44);
      await linksButton.tap();
      const list = phone.getByTestId('links-sheet');
      await expect(list).toBeVisible();
      const items = list.getByTestId('links-sheet-item');
      await expect(items.first()).toContainText(`report-${token}.txt`);
      await expect(items.filter({ hasText: `https://example.com/menu-${token}` })).toHaveCount(1);
      await phone.screenshot({ path: testInfo.outputPath('mobile-links-list.png') });

      // ---- a path: what the shared model offers a phone, and Download ----------------------------------------
      await items.first().tap();
      const sheet = phone.getByTestId('path-sheet');
      await expect(sheet.getByTestId('path-sheet-path')).toHaveText(file);
      await expect(sheet.locator('.action')).toHaveText(['Open', 'Download to this phone', 'Copy path']);
      await sheet.getByTestId('path-sheet-download').tap();
      const files = phone.getByTestId('mobile-files-sheet');
      await expect(files.getByTestId('mobile-files-path')).toHaveValue(file);
      const downloading = phone.waitForEvent('download');
      await files.getByTestId('mobile-files-download').tap();
      const download = await downloading;
      expect(download.suggestedFilename()).toBe(`report-${token}.txt`);
      expect(readFileSync(await download.path())).toEqual(readFileSync(file));
      await phone.getByTestId('mobile-files-sheet-close').tap();
      await expect(files).toHaveCount(0);

      // ---- a page on the computer: not followed, opened there ------------------------------------------------
      const pages = phone.context().pages().length;
      const local = `http://localhost:5999/${token}/`;
      await screen.locator(`[data-testid="watch-link"][data-href="${local}"]`).tap();
      const localSheet = phone.getByTestId('link-sheet');
      await expect(localSheet.getByTestId('link-sheet-on-computer')).toContainText('on the computer itself');
      await expect(localSheet.locator('.action')).toHaveText(['Open on the computer', 'Copy link']);
      expect(phone.context().pages()).toHaveLength(pages);
      await phone.screenshot({ path: testInfo.outputPath('mobile-localhost-link.png') });
      await localSheet.getByTestId('link-sheet-computer').tap();
      // This page and the desktop's share one connection to the session server here, so for it no OTHER window holds the terminal: the
      // request gets there, and is refused instead of being opened in some window. (ProcessOpenUrlRpcTests: the window that holds it.)
      await expect(localSheet.getByTestId('link-sheet-computer-status')).toHaveText('Not opened: No BeagleTerm window has this terminal open', { timeout: 15_000 });
      expect(opened).toEqual([]);
      await phone.getByTestId('link-sheet-close').tap();
      await expect(localSheet).toHaveCount(0);

      // ---- press and hold an address: its sheet, not the browser's menu -------------------------------------
      const url = screen.locator(`[data-testid="watch-link"][data-href="https://example.com/menu-${token}"]`);
      await url.dispatchEvent('contextmenu');
      const linkSheet = phone.getByTestId('link-sheet');
      await expect(linkSheet).toBeVisible();
      await expect(linkSheet.getByTestId('path-sheet-path')).toHaveText(`https://example.com/menu-${token}`);
      await expect(linkSheet.locator('.action')).toHaveText(['Open in browser', 'Copy link']);
      await phone.screenshot({ path: testInfo.outputPath('mobile-link-sheet.png') });
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
