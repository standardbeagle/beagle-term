// e2e: linux and windows: runs bctl.exe there
/**
 * One surface, two people: a program posts an instant as a `time:` link, and each window shows it in its own zone and
 * clock, with the zone in the hover text. `markdown-moments.test.ts` pins the rendering; only this proves that a real
 * `bctl surface post` reaches two windows that each keep their own zone.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, gotoApp, isWindows, textarea } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const moment = (page: Page, id: string) => page.locator(`.desktop-content:not(.hidden) [data-testid="surface-${id}"] time`);

let dir: TestTempDir;
let bc = '';

test.beforeAll(() => {
  dir = testTempDir('time-links');
  bc = dir.file(isWindows ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
});

test.afterEach(() => closeAllSessions());
test.afterAll(() => dir?.dispose());

test('a time in a surface is each window\'s own', async ({ browser }) => {
  test.setTimeout(180_000);
  const id = `tl-${randomUUID().slice(0, 8)}`;
  const data = JSON.stringify({ markdown: 'Resets [19:55 UTC](time:2026-12-21T19:55:00Z).' });
  const india = await browser.newContext({ locale: 'en-IN', timezoneId: 'Asia/Kolkata' });
  const berlin = await browser.newContext({ locale: 'de-DE', timezoneId: 'Europe/Berlin' });
  try {
    const page = await india.newPage();
    await gotoApp(page);
    const script = `& ${psQuote(bc)} surface post ${id} --kind markdown --data ${psQuote(data)}`;
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await expect(moment(page, id)).toHaveText(/^Tue,? 22 Dec.*1:25\s?am$/i, { timeout: 60_000 });
    await expect(moment(page, id)).toHaveAttribute('title', /IST|GMT\+5:30/);

    const other = await berlin.newPage();
    await other.goto('/'); // not gotoApp: that ends every session, the poster too
    await expect(moment(other, id)).toHaveText(/^Mo\.?,? 21\. Dez.*20:55$/, { timeout: 60_000 });
    await expect(moment(page, id)).toHaveText(/1:25\s?am$/i);
  } finally {
    await india.close();
    await berlin.close();
  }
});
