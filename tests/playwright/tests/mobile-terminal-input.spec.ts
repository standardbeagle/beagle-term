// e2e: windows: not yet tried on Linux
/**
 * The phone's compose box types into a terminal NOW, whatever its program is doing: a terminal is never queued by
 * BeagleTerm. Claude Code's TUI (any TUI) takes a line typed mid-turn into its own queue, so holding it until the
 * agent was back at its prompt was a second queue in front of the program's own — the user's line sat in
 * BeagleTerm, "Queued", for a whole turn. BeagleTerm's prompt queue belongs to the chat surfaces (`/acp`, `/claude`)
 * only (their own specs: acp-queue, claude-queue).
 *
 * The agent is `fixtures/mock-agent-busy.js` behind a launcher named `claude`, so the session server takes it for an
 * agent: it stays mid-turn (Claude Code's "esc to interrupt" footer, its spinner turning) and reports a line typed
 * into it as `QUEUED-BY-TUI:<line>`. The phone is a separate iPhone-sized context on the dev transport, like
 * mobile-terminal.spec.ts.
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-agent-busy.js');

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

/** A launcher named `claude` that runs the busy mock: the name is what makes the daemon call it an agent. */
function writeLauncher(token: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-input-${token}-`));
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

/** The text of the desktop's inline terminal showing the mock, or ''. */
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
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

test.describe('mobile compose into a terminal', () => {
  test.setTimeout(180_000);

  test('a line from the phone reaches a busy agent’s terminal at once; its own TUI queues it', async ({ page, browser, baseURL }) => {
    const token = randomUUID().slice(0, 8);
    const launcher = writeLauncher(token);

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    // `/x`: a terminal of its own on every platform (see mobile-terminal.spec.ts); forward slashes for the bash-style line.
    await runCommand(page, `/x ${launcher.replace(/\\/g, '/')}`);
    await expect.poll(() => desktopText(page, token), { timeout: 30_000, message: 'the mock agent never drew its turn' })
      .toContain('esc to interrupt');

    const phone = await openPhone(browser, baseURL);
    try {
      const row = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i }).first();
      await expect(row, 'the agent’s terminal never reached the phone').toBeVisible({ timeout: 45_000 });
      await row.getByTestId('mobile-open-terminal').tap();
      const view = phone.getByTestId('terminal-view');
      await expect(view.getByTestId('watch-screen')).toContainText('esc to interrupt', { timeout: 30_000 });

      // Mid-turn, the whole time: what decides "now" is BeagleTerm's rule, not a lucky idle moment.
      await phone.getByTestId('terminal-compose').fill(`phone-${token}`);
      await phone.getByTestId('terminal-send').tap();

      // In the program within seconds — a held message waited for the turn to end, which never comes here.
      await expect.poll(() => desktopText(page, token), {
        timeout: 15_000, message: 'the phone’s line never reached the busy terminal (held in a BeagleTerm queue?)',
      }).toContain(`QUEUED-BY-TUI:phone-${token}`);
      const status = view.getByTestId('terminal-status');
      await expect(status).not.toHaveAttribute('data-kind', 'queued');
      await expect(status).not.toContainText(/Queued/);
      expect(await desktopText(page, token), 'the agent was still mid-turn').toContain('esc to interrupt');
    } catch (error) {
      console.log(`[mobile input] desktop:\n${(await desktopText(page, token)).slice(-1500)}`);
      console.log(`[mobile input] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-1500)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
