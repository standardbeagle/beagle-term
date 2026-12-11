/**
 * One model of what waits on the user (docs/design/shared-attention.md): a question or a consent prompt is ONE
 * record in the session server, every client renders it, and answering it on any client clears it on every other.
 *
 * Three clients against one backend: two desktop windows (separate browser contexts, so two pages with their own
 * stores — what a second BeagleTerm window is) and a phone (an iPhone 13 viewport on the mobile shell, as in
 * mobile-inbox.spec.ts). The asker is a pwsh tile in window A running beaglectl with the tile's own identity
 * (`surface ask`, which waits on the answer); a second tile is the terminal a consent is asked about.
 *
 *   1. A question answered in window A: gone from window B and from the phone's Needs you.
 *   2. A question answered on the phone: gone from both windows.
 *   3. A consent prompt (`term send --force user` on a terminal the window holds) allowed in window B: gone from
 *      window A and from the phone, which sees it clear although it may not answer it here.
 *
 * "Gone" is asserted with a short bound (CLEARS_WITHIN): the daemon broadcasts the settled state the moment it is
 * answered, so anything slower is a client that waited for a reconnect or a re-list to find out.
 */

import { test, expect, devices, type Page, type Browser, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/beaglectl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
/** A settled item leaves every other client within this (the broadcast is immediate; the slack is rendering). */
const CLEARS_WITHIN = 1_500;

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

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** The active desktop's terminals as text (xterm draws to a canvas). */
const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

const readText = (path: string) => (existsSync(path) ? readFileSync(path, 'utf8').replace(/^\uFEFF/, '').trim() : '');

/** Opens a pwsh tile running `script` and returns it once it printed `ready`. */
async function openTile(page: Page, script: string, ready: string): Promise<Locator> {
  const before = await processTabs(page).count();
  const encoded = Buffer.from(script, 'utf16le').toString('base64');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded}`);
  await textarea(page).press('Enter');
  await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
    .toBeGreaterThan(before);
  await expect.poll(() => screens(page), { timeout: 30_000, message: `the tile never printed ${ready}` }).toContain(ready);
  return terminals(page).last();
}

const card = (page: Page, id: string) => page.locator(`[data-testid="surface-${id}"]`);
const phoneRow = (phone: Page, section: 'needs' | 'done', surfaceId: string) =>
  phone.getByTestId(`mobile-section-${section}`).locator(`[data-testid="mobile-row"][data-surface-id="${surfaceId}"]`);
const phoneConsent = (phone: Page) => phone.locator('[data-testid="mobile-row"][data-kind="consent"]');

test.describe('shared attention', () => {
  test.setTimeout(360_000);

  test('a question or consent answered on one client clears on every other', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-attention-e2e-${token}-`));
    const bc = join(dir, isWindows ? 'beaglectl.exe' : 'beaglectl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });

    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    // ---- window A: the terminal a consent will be asked about, and the asker -----------------------
    await openTile(page, `Write-Output "held-id=$env:BEAGLE_PROCESS_ID"; Write-Output 'held-${token}'`, `held-${token}`);
    const heldId = /held-id=(\S+)/.exec(await screens(page))?.[1];
    expect(heldId, 'the held tile did not print its process id').toBeTruthy();
    const asker = await openTile(page, `$bc = ${psQuote(bc)}; Write-Output 'asker-${token}'`, `asker-${token}`);

    // ---- window B and the phone ------------------------------------------------------------------
    const windowB = await (await browser.newContext({ baseURL })).newPage();
    await waitForSession(windowB, '/');
    const phone = await openPhone(browser, baseURL);
    const shoot = async (p: Page, name: string) => {
      const path = testInfo.outputPath(`${name}.png`);
      await p.screenshot({ path, fullPage: true }).catch(() => {});
      await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
    };

    try {
      // ---- 1. answered in window A ---------------------------------------------------------------
      const q1 = `sa1-${token}`;
      const out1 = join(dir, 'answer-1.txt');
      await typeIn(page, asker, `& $bc surface ask ${q1} 'Ship the migration ${token}?' --title 'Review ${token}' `
        + `--wait 180 | Set-Content ${psQuote(out1)}`);
      await expect(card(page, q1), 'the question was not drawn in window A').toBeVisible({ timeout: 45_000 });
      await expect(card(windowB, q1), 'the question never reached window B').toHaveCount(1, { timeout: 30_000 });
      await expect(phoneRow(phone, 'needs', q1), 'the question never reached the phone').toBeVisible({ timeout: 30_000 });
      await shoot(windowB, 'q1-asked-window-b');

      await card(page, q1).getByRole('button', { name: 'Approve' }).click();
      await expect(card(windowB, q1), 'answered in A, still shown in B').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(phoneRow(phone, 'needs', q1), 'answered in A, still under Needs you on the phone')
        .toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(phoneRow(phone, 'done', q1)).toBeVisible({ timeout: 5_000 });
      await expect(phoneRow(phone, 'done', q1).getByTestId('mobile-answered')).toContainText('Approve');
      await expect.poll(() => readText(out1), { timeout: 60_000, message: 'the answer never reached beaglectl' }).toBe('approve');

      // ---- 2. answered on the phone ----------------------------------------------------------------
      const q2 = `sa2-${token}`;
      const out2 = join(dir, 'answer-2.txt');
      await typeIn(page, asker, `& $bc surface ask ${q2} 'Rotate the keys ${token}?' --title 'Keys ${token}' `
        + `--wait 180 | Set-Content ${psQuote(out2)}`);
      await expect(card(page, q2)).toBeVisible({ timeout: 45_000 });
      await expect(card(windowB, q2)).toHaveCount(1, { timeout: 30_000 });
      const asking = phoneRow(phone, 'needs', q2);
      await expect(asking).toBeVisible({ timeout: 30_000 });
      await asking.getByRole('button', { name: 'Approve' }).tap();
      await expect(card(page, q2), 'answered on the phone, still shown in A').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(card(windowB, q2), 'answered on the phone, still shown in B').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect.poll(() => readText(out2), { timeout: 60_000 }).toBe('approve');

      // ---- 3. a consent prompt, allowed in window B ------------------------------------------------
      const consentOut = join(dir, 'consent.txt');
      await typeIn(page, asker, `& $bc term send ${heldId} --force user -- 'echo consented-${token}' 2>&1 `
        + `| Set-Content ${psQuote(consentOut)}`);
      const consentA = page.locator('[data-testid^="surface-beagle-consent-"]');
      const consentB = windowB.locator('[data-testid^="surface-beagle-consent-"]');
      await expect(consentA, 'the consent prompt was not drawn in window A').toHaveCount(1, { timeout: 45_000 });
      await expect(consentB, 'the consent prompt never reached window B').toHaveCount(1, { timeout: 30_000 });
      await expect(phoneConsent(phone), 'the consent prompt never reached the phone').toHaveCount(1, { timeout: 30_000 });
      await shoot(phone, 'consent-asked-phone');

      // Window B may not show the held terminal's desktop in front: answer from wherever it is drawn.
      await consentB.getByRole('button', { name: 'Allow' }).dispatchEvent('click');
      await expect(consentA, 'allowed in B, still asking in A').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(phoneConsent(phone), 'allowed in B, still asking on the phone').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(consentB).toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'the allowed input never reached the held terminal' })
        .toContain(`consented-${token}`);
    } catch (error) {
      console.log(`[shared attention] window A:\n${(await screens(page).catch(() => '')).slice(-2000)}`);
      console.log(`[shared attention] phone:\n${(await phone.locator('main').innerText().catch(() => '')).slice(-2000)}`);
      await shoot(page, 'failure-window-a');
      await shoot(windowB, 'failure-window-b');
      await shoot(phone, 'failure-phone');
      throw error;
    } finally {
      await phone.context().close().catch(() => {});
      await windowB.context().close().catch(() => {});
      await closeAllSessions().catch(() => {});
    }
  });
});
