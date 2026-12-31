// e2e: windows: local shell or ConPTY terminal
/**
 * The phone's terminal view (docs/design/web-client/DESIGN.md, W5) on a phone viewport, against the same backend
 * the desktop window uses: the phone opens an agent's terminal from its inbox, sees the permission menu the agent
 * drew, and answers it with a quick answer — while the desktop terminal keeps its cols×rows, and a line the user is
 * typing at the computer is never clobbered by the phone's keys.
 *
 * The agent is `fixtures/mock-agent-prompt.js` behind a launcher named `claude`, run as an inline PTY in the desktop
 * window, so the session server takes it for an agent's terminal (`DetectedAgent`) — the thing that lets a phone
 * type into it at all. It reports every key it receives (`ANSWER:<digit>`, `ENTER:<line>`).
 *
 * The phone is a separate browser context with an iPhone 13's viewport, on the dev backend's `/ws` (the mobile
 * shell's dev transport). Its requests carry `device: true`, so the session server holds them to the device rules
 * a paired phone gets. The held-terminal path (another window holds it, "Type anyway" names that window) is not
 * reachable here — the dev transport shares the desktop window's connection — and is covered by unit tests.
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, settled, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-agent-prompt.js');

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

/** A launcher named `claude` that runs the mock agent: the name is what makes the daemon call it an agent. */
function writeLauncher(token: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-term-${token}-`));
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

/**
 * Starts the launcher in a terminal of its own (`/x`). On Windows a `.cmd` reached through the call operator
 * (`& 'C:\…\claude.cmd'`) is PowerShell syntax, which runs in the session and never gets a terminal, so the
 * menu was drawn as text; `/x` is the explicit way to ask for one on every platform. Forward slashes: the command
 * line is read bash-style, where a backslash is an escape.
 */
async function startAgent(page: Page, launcher: string): Promise<void> {
  await runCommand(page, `/x ${launcher.replace(/\\/g, '/')}`);
}

interface DesktopTerminal {
  cols: number;
  rows: number;
  text: string;
}

/** The desktop's inline terminal showing the mock (its xterm's geometry and text), or null. */
async function desktopTerminal(page: Page, token: string): Promise<DesktopTerminal | null> {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { cols: number; rows: number; buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const term = el.__beagleXterm;
      if (!term) continue;
      let text = '';
      for (let i = 0; i < term.buffer.active.length; i++) text += (term.buffer.active.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(`agent-${tok}`)) return { cols: term.cols, rows: term.rows, text };
    }
    return null;
  }, { tok: token, active: ACTIVE });
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

test.describe('mobile terminal view', () => {
  test.setTimeout(240_000);

  test('the phone answers an agent’s permission menu; the desktop keeps its size and its unsent line', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const launcher = writeLauncher(token);

    // ---- the desktop window: the agent asks ---------------------------------------------------------
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await startAgent(page, launcher);
    await expect.poll(async () => (await desktopTerminal(page, token))?.text ?? '', {
      timeout: 30_000, message: 'the mock agent never drew its menu on the desktop',
    }).toContain('Do you want to proceed?');
    const before = await settled(async () => {
      const { cols, rows } = (await desktopTerminal(page, token))!;
      return { cols, rows };
    });

    const phone = await openPhone(browser, baseURL);
    try {
      // ---- the phone opens the terminal from its inbox ------------------------------------------------
      const row = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i }).first();
      await expect(row, 'the agent’s terminal never reached the phone’s inbox').toBeVisible({ timeout: 45_000 });
      await row.getByTestId('mobile-open-terminal').tap();

      const view = phone.getByTestId('terminal-view');
      await expect(view).toBeVisible();
      const screen = view.getByTestId('watch-screen');
      await expect(screen).toContainText('Do you want to proceed?', { timeout: 30_000 });
      // The phone draws the desktop's own geometry; it never sent one of its own.
      await expect(screen).toHaveAttribute('data-cols', String(before.cols));
      await expect(screen).toHaveAttribute('data-rows', String(before.rows));
      await phone.screenshot({ path: testInfo.outputPath('mobile-terminal-menu.png'), fullPage: true });

      // ---- the text size is the phone's own: A+ grows it, the desktop's cols×rows stay, a reload remembers it ----
      // Lines wrap by default; the fit-to-width zoom is the exact grid's (mobile-terminal-wrap.spec.ts covers wrapping).
      await expect(screen).toHaveAttribute('data-wrap', 'true');
      await view.getByTestId('watch-wrap-toggle').tap();
      await expect(screen).toHaveAttribute('data-wrap', 'false');
      const fitPx = Number(await screen.getAttribute('data-font-px'));
      const grow = view.getByTestId('watch-zoom-in');
      expect((await grow.boundingBox())?.height ?? 0).toBeGreaterThanOrEqual(44);
      await grow.tap();
      await grow.tap();
      await expect.poll(async () => Number(await screen.getAttribute('data-font-px'))).toBeGreaterThan(fitPx);
      await expect(screen).toHaveAttribute('data-cols', String(before.cols));
      await expect(screen).toHaveAttribute('data-rows', String(before.rows));
      const zoomed = await screen.getAttribute('data-font-px');
      expect(await phone.evaluate(() => localStorage.getItem('beagle.mobile.terminalFontPx'))).toBe(String(Number(zoomed)));
      const sized = (await desktopTerminal(page, token))!;
      expect({ cols: sized.cols, rows: sized.rows }).toEqual({ cols: before.cols, rows: before.rows });
      await view.getByTestId('watch-zoom-fit').tap();
      await expect(screen).toHaveAttribute('data-fit', 'true');

      // ---- a quick answer, read from the screen --------------------------------------------------------
      const answers = view.getByTestId('terminal-answer');
      await expect(answers).toHaveCount(3);
      await expect(answers.first()).toHaveText(/1\. Yes/);
      const box = await answers.first().boundingBox();
      expect(box?.height ?? 0).toBeGreaterThanOrEqual(44);
      await answers.first().tap();
      await expect.poll(async () => (await desktopTerminal(page, token))?.text ?? '', { timeout: 15_000 })
        .toContain('ANSWER:1');
      await expect(screen).toContainText('ANSWER:1', { timeout: 15_000 });

      // ---- the desktop keeps its size --------------------------------------------------------------------
      const after = (await desktopTerminal(page, token))!;
      expect({ cols: after.cols, rows: after.rows }).toEqual({ cols: before.cols, rows: before.rows });

      // ---- an unsent line at the computer is the user's: the phone's Enter is refused --------------------
      await page.locator(`${ACTIVE} .xterm`).filter({ hasText: `agent-${token}` }).first().click();
      await page.keyboard.type(`half${token}`);
      await expect.poll(async () => (await desktopTerminal(page, token))?.text ?? '', { timeout: 10_000 })
        .toContain(`half${token}`);
      await view.locator('[data-testid="terminal-key"][data-key="enter"]').tap();
      await expect(view.getByTestId('terminal-status')).toHaveAttribute('data-kind', 'refused', { timeout: 15_000 });
      await expect(view.getByTestId('terminal-status')).toContainText(/unsent line/);
      expect((await desktopTerminal(page, token))!.text).not.toContain('ENTER:');

      // The user's own Enter sends exactly what they typed: nothing of the phone's got into it.
      await page.keyboard.press('Enter');
      await expect.poll(async () => (await desktopTerminal(page, token))?.text ?? '', { timeout: 10_000 })
        .toContain(`ENTER:half${token}`);

      // ---- and with no draft, the phone's Enter goes in ----------------------------------------------------
      await view.locator('[data-testid="terminal-key"][data-key="enter"]').tap();
      await expect.poll(async () => ((await desktopTerminal(page, token))?.text.match(/ENTER:/g) ?? []).length, { timeout: 15_000 })
        .toBe(2);

      const end = (await desktopTerminal(page, token))!;
      expect({ cols: end.cols, rows: end.rows }).toEqual({ cols: before.cols, rows: before.rows });
      await phone.screenshot({ path: testInfo.outputPath('mobile-terminal-answered.png'), fullPage: true });

      // ---- closing the view ends the watch ----------------------------------------------------------------
      await view.getByTestId('terminal-back').tap();
      await expect(view).toHaveCount(0);
    } catch (error) {
      console.log(`[mobile terminal] desktop:\n${((await desktopTerminal(page, token))?.text ?? '').slice(-2000)}`);
      console.log(`[mobile terminal] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });

  test('every terminal is listed on the Terminals tab — an idle plain program too — and opens from there', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-idle-${token}-`));
    const script = join(dir, 'idle.js');
    // A plain program that draws once and waits: no agent, never "working" — the kind the phone used to leave out.
    writeFileSync(script, `console.log('idle-${token}'); setInterval(() => {}, 1 << 30);\n`);

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `node '${script}'`);
    await expect(page.locator(`${ACTIVE} .xterm`).filter({ hasText: `idle-${token}` }).first()).toBeVisible({ timeout: 30_000 });

    const phone = await openPhone(browser, baseURL);
    try {
      // Refresh is on the header, a phone-sized target (an installed PWA has no reload button).
      const refresh = phone.getByTestId('mobile-refresh');
      expect((await refresh.boundingBox())?.height ?? 0).toBeGreaterThanOrEqual(44);
      await refresh.tap();
      await expect(refresh).toBeEnabled({ timeout: 15_000 });

      await phone.getByTestId('mobile-tab-terminals').tap();
      const card = phone.getByTestId('mobile-terminal-card').filter({ hasText: /node/i }).first();
      await expect(card, 'the idle program never reached the Terminals tab').toBeVisible({ timeout: 30_000 });
      await expect(card).toHaveAttribute('data-state', 'ready');
      expect((await card.boundingBox())?.height ?? 0).toBeGreaterThanOrEqual(72);
      await phone.screenshot({ path: testInfo.outputPath('mobile-terminals.png'), fullPage: true });

      await card.tap();
      const view = phone.getByTestId('terminal-view');
      await expect(view.getByTestId('watch-screen')).toContainText(`idle-${token}`, { timeout: 30_000 });
      await view.getByTestId('terminal-back').tap();
      await expect(view).toHaveCount(0);
    } catch (error) {
      console.log(`[mobile terminals] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });

  test('the phone answers an agent’s menu in one tap from its inbox card, and keeps its settings in a drawer', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const launcher = writeLauncher(token);
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await startAgent(page, launcher);
    await expect.poll(async () => (await desktopTerminal(page, token))?.text ?? '', { timeout: 30_000 })
      .toContain('Do you want to proceed?');

    const phone = await openPhone(browser, baseURL);
    try {
      const row = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i }).first();
      await expect(row).toBeVisible({ timeout: 45_000 });
      const yes = row.getByTestId('mobile-one-tap-answer').first();
      await expect(yes, 'the card offered no one-tap answers from its prompt preview').toBeVisible({ timeout: 30_000 });
      await expect(yes).toHaveText(/1\. Yes/);
      expect((await yes.boundingBox())?.height ?? 0).toBeGreaterThanOrEqual(44);
      await phone.screenshot({ path: testInfo.outputPath('mobile-one-tap.png'), fullPage: true });
      await yes.tap();
      await expect.poll(async () => (await desktopTerminal(page, token))?.text ?? '', { timeout: 15_000 }).toContain('ANSWER:1');

      // Settings are a drawer, not a page: the ☰ opens it over the list, the ✕ closes it.
      await phone.getByTestId('mobile-menu').tap();
      const drawer = phone.getByTestId('mobile-drawer');
      await expect(drawer).toBeVisible();
      await expect(drawer.getByTestId('mobile-quick-reply-list')).toContainText('continue');
      await phone.screenshot({ path: testInfo.outputPath('mobile-drawer.png'), fullPage: true });
      await drawer.getByTestId('mobile-drawer-close').tap();
      await expect(drawer).toHaveCount(0);
      await expect(phone.getByTestId('mobile-dock')).toBeVisible();
    } catch (error) {
      console.log(`[mobile one-tap] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});

