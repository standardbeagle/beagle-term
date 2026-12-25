// e2e: windows: Microsoft Edge, whose engine the app window (WebView2) uses on Windows
/**
 * The first press on a program's page that had taken the focus, in Edge on Windows (model `frame-focus`; frame-focus.spec.ts is the
 * same in Chromium on Linux). Headless: it shows no window. The app's own window is not started here.
 */
import { expect, test } from '@playwright/test';
import { closeAllSessions, textarea } from '../fixtures';
import { firstPressLands, pressPoster } from '../fixtures/press-page';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

// The installed Edge, or the run fails: Playwright takes no other browser in its place.
test.use({ channel: 'msedge', headless: true });

let temp: TestTempDir | undefined;
test.afterEach(() => {
  temp?.dispose();
  temp = undefined;
});

test('the first press on a shut page does what is under it, in Edge on Windows', async ({ page, browser }) => {
  test.skip(process.platform !== 'win32', 'the engine of the app window is Edge on Windows only');
  test.setTimeout(180_000);
  console.log(`Edge ${browser.version()}`);
  await closeAllSessions();
  await page.setViewportSize({ width: 1400, height: 820 });
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  try {
    await firstPressLands(page, pressPoster((temp = testTempDir('edge-press'))), 'edge');
  } finally {
    await closeAllSessions().catch(() => {});
  }
});
