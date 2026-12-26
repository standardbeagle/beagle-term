// e2e: linux and windows: runs bctl.exe there
/**
 * The phone's inbox (docs/design/web-client/DESIGN.md, W4) on a phone viewport, against the same backend the
 * desktop window uses: an agent's question appears under "Needs you", the phone answers it with a tap, and
 * it moves to "Done" — while the agent that asked gets the answer it was waiting for — and is then cleared with its
 * ✕, on the host: gone from the other phone at once and still gone after a reload.
 *
 * The agent is mock-claude (a `/claude` chat in the desktop window, BEAGLE_CLAUDE_PATH): its `/run` probe is
 * the real CLI's Bash tool, so the question is posted by the chat's own process with its own identity
 * (`bctl surface ask`, which waits on the answer), exactly as a real agent's `surface_ask` is. bctl
 * is built from source (as in interview.spec.ts and review-archive.spec.ts).
 *
 * The phone is a separate browser context with an iPhone 13's viewport, touch and scale, in Chromium. It
 * talks to the dev backend's `/ws` (the mobile shell's dev transport); pairing (W3) is not on this path.
 * It must never load desktop state, which `mobile-import-boundary.test.ts` holds; here, the desktop's
 * terminal is left exactly as it was.
 *
 * Screenshots of both sections in light and dark are written to this test's output directory.
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows, claudeChat, chatHeader, desktopSidebar } from '../fixtures';
import { pressesCount } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');

/** An iPhone 13 in Chromium: its viewport, scale, touch and user agent, not its WebKit. */
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined, colorScheme: 'light' | 'dark'): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL, colorScheme });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

const section = (phone: Page, id: 'needs' | 'done') => phone.getByTestId(`mobile-section-${id}`);
const rowIn = (phone: Page, id: 'needs' | 'done', surfaceId: string) =>
  section(phone, id).locator(`[data-testid="mobile-row"][data-surface-id="${surfaceId}"]`);

test.describe('mobile inbox', () => {
  test.setTimeout(300_000);

  test('a mock-claude question appears under Needs you, is answered from the phone, and moves to Done', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const id = `ph-${token}`;
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-e2e-${token}-`));
    const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });

    // ---- the desktop window: a /claude chat on the mock ----------------------------------------
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await textarea(page).fill('/claude');
    await textarea(page).press('Enter');
    await expect(claudeChat(page)).toBeVisible({ timeout: 8_000 });
    await expect(chatHeader(page), 'no init from the CLI (is BEAGLE_CLAUDE_PATH the mock?)')
      .not.toContainText('Starting...', { timeout: 20_000 });
    const chat = page.locator(`${active} .claude-layer`);
    const input = chat.locator('.input-area textarea');
    await expect(input).toBeEnabled({ timeout: 10_000 });

    // ---- the phone, light and dark --------------------------------------------------------------
    const phone = await openPhone(browser, baseURL, 'light');
    const phoneDark = await openPhone(browser, baseURL, 'dark');
    const shots: string[] = [];
    const shoot = async (p: Page, name: string) => {
      const path = testInfo.outputPath(`${name}.png`);
      await p.screenshot({ path, fullPage: true });
      await testInfo.attach(name, { path, contentType: 'image/png' });
      shots.push(path);
    };

    try {
      // ---- the agent asks (its own process, its own identity), and waits on the answer -------------
      await input.fill(`/run ${JSON.stringify({ cmd: [bc, 'surface', 'ask', id, `Ship the migration ${token}?`,
        '--title', `Review ${token}`, '--wait', '120'] })}`);
      await input.press('Enter');

      // ---- Needs you ----------------------------------------------------------------------------
      const asking = rowIn(phone, 'needs', id);
      await expect(asking, 'the question never reached the phone’s Needs you').toBeVisible({ timeout: 45_000 });
      await expect(asking).toContainText(`Review ${token}`);
      await expect(asking.getByRole('button', { name: 'Approve' })).toBeVisible();
      await expect(rowIn(phone, 'done', id)).toHaveCount(0);
      await expect(rowIn(phoneDark, 'needs', id)).toBeVisible({ timeout: 15_000 });
      await shoot(phone, 'mobile-needs-light');
      await shoot(phoneDark, 'mobile-needs-dark');

      // A phone's touch target: at least 44px tall.
      const box = await asking.getByRole('button', { name: 'Approve' }).boundingBox();
      expect(box?.height ?? 0).toBeGreaterThanOrEqual(44);

      // ---- opened on the computer and left: still to be answered, there and on the phone (question-waits.kdl) ------
      await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
      const listed = desktopSidebar(page).locator(`[data-testid="inbox-needs"] [data-inbox-key$=":${id}"]`);
      await expect(listed).toBeVisible({ timeout: 15_000 });
      await listed.click();
      const column = page.getByTestId('notice-column');
      await expect(column).toBeVisible({ timeout: 10_000 });
      await column.getByTestId('notice-column-close').click();
      await expect(column).toHaveCount(0);
      await expect(listed, 'opening the question took it off the window’s Inbox').toBeVisible();
      await phone.reload();
      await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await expect(asking, 'opening the question on the computer took it off the phone').toBeVisible({ timeout: 15_000 });

      // ---- answered with a tap ----------------------------------------------------------------------
      // The reload brought the question by itself.
      await pressesCount(phone);
      await asking.getByRole('button', { name: 'Approve' }).tap();

      // ---- Done, on every phone, and the agent got the answer it waited for -----------------------
      const done = rowIn(phone, 'done', id);
      await expect(done, 'the answered question never moved to Done').toBeVisible({ timeout: 30_000 });
      await expect(done.getByTestId('mobile-answered')).toContainText('Approve');
      await expect(rowIn(phone, 'needs', id)).toHaveCount(0);
      await expect(rowIn(phoneDark, 'done', id)).toBeVisible({ timeout: 15_000 });
      await expect(chat.locator('.messages')).toContainText('RUN: exit=0', { timeout: 60_000 });
      await expect(chat.locator('.messages')).toContainText('approve');
      await shoot(phone, 'mobile-done-light');
      await shoot(phoneDark, 'mobile-done-dark');

      // ---- cleared from the phone: on its host, so every phone (and window) loses it, and a reload too ----------
      const clear = done.getByTestId('mobile-dismiss');
      const clearBox = await clear.boundingBox();
      expect(clearBox?.height ?? 0).toBeGreaterThanOrEqual(44);
      expect(clearBox?.width ?? 0).toBeGreaterThanOrEqual(44);
      await clear.tap();
      await expect(rowIn(phone, 'done', id), 'the cleared row stayed on the phone').toHaveCount(0, { timeout: 15_000 });
      await expect(rowIn(phoneDark, 'done', id), 'the clear never reached the other phone').toHaveCount(0, { timeout: 15_000 });
      await phone.reload();
      await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await expect(section(phone, 'done')).toBeVisible();
      await expect(rowIn(phone, 'done', id), 'the cleared row came back after a reload').toHaveCount(0);
      await expect(rowIn(phone, 'needs', id)).toHaveCount(0);
    } catch (error) {
      const msgs = await chat.locator('.messages').innerText().catch(() => '');
      console.log(`[mobile inbox] chat:\n${msgs.slice(-2000)}`);
      console.log(`[mobile inbox] phone:\n${(await phone.locator('main').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      console.log(`[mobile inbox] screenshots:\n${shots.join('\n')}`);
      await phone.context().close();
      await phoneDark.context().close();
      await closeAllSessions().catch(() => {});
    }
  });

  test('the phone shell is served at /m/ with its own bundle and no desktop', async ({ browser, baseURL }) => {
    const phone = await openPhone(browser, baseURL, 'light');
    try {
      // The desktop window's shell is not on the page: no desktop tabs, no command input, no terminal.
      await expect(phone.locator('nav.sidebar')).toHaveCount(0);
      await expect(phone.locator('textarea.command-input, .xterm')).toHaveCount(0);
      await expect(section(phone, 'needs')).toBeVisible();
      await expect(section(phone, 'done')).toBeVisible();
      // Nothing scrolls sideways on a phone.
      const overflow = await phone.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      expect(overflow).toBeLessThanOrEqual(0);
    } finally {
      await phone.context().close();
    }
  });
});
