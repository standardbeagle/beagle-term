// e2e: windows: Microsoft Edge, whose engine the app window (WebView2) uses on Windows
/**
 * The first press on a program's page that had taken the focus, in Edge on Windows (model `frame-focus`; frame-focus.spec.ts is the
 * same in Chromium on Linux). Headless: it shows no window. The app's own window is not started here.
 */
import { expect, test, type Page } from '@playwright/test';
import { closeAllSessions, textarea } from '../fixtures';
import { firstPressLands, openersCostNoKey, openersPoster, ordinaryPageCostsNoKey, ordinaryPoster, pressPoster } from '../fixtures/press-page';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

// The installed Edge, or the run fails: Playwright takes no other browser in its place.
test.use({ channel: 'msedge', headless: true });
test.skip(process.platform !== 'win32', 'the engine of the app window is Edge on Windows only');

let temp: TestTempDir | undefined;
test.afterEach(() => {
  temp?.dispose();
  temp = undefined;
});

async function open(page: Page): Promise<void> {
  await closeAllSessions();
  await page.setViewportSize({ width: 1400, height: 820 });
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

test('the first press on a shut page does what is under it, in Edge on Windows', async ({ page, browser }) => {
  test.setTimeout(180_000);
  console.log(`Edge ${browser.version()}`);
  await open(page);
  try {
    await firstPressLands(page, pressPoster((temp = testTempDir('edge-press'))), 'edge');
  } finally {
    await closeAllSessions().catch(() => {});
  }
});

test('a page that only asks for the focus costs no key, in Edge on Windows', async ({ page }) => {
  test.setTimeout(120_000);
  await open(page);
  try {
    await ordinaryPageCostsNoKey(page, ordinaryPoster((temp = testTempDir('edge-ordinary'))));
  } finally {
    await closeAllSessions().catch(() => {});
  }
});

test('a page that opens dialogs and menus costs no key, in Edge on Windows', async ({ page }) => {
  test.setTimeout(120_000);
  await open(page);
  try {
    await openersCostNoKey(page, openersPoster((temp = testTempDir('edge-openers'))));
  } finally {
    await closeAllSessions().catch(() => {});
  }
});
