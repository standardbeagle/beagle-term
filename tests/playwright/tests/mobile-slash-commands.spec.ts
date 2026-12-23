// e2e: windows: local shell or ConPTY terminal
/**
 * The phone's `/` key (src/mobile/commands-model.ts, TerminalView.svelte): a sheet of the slash commands the agent
 * in a terminal offers, read on the terminal's host by the daemon (`screen:commands` → `agentcmd.list`): the agent's
 * common built-ins first, then the commands its files define there, a project's `.claude/commands` included.
 *
 * The agent is mock-scroll-tui.js behind a launcher named `claude` (the daemon detects it as Claude Code), started
 * from a temporary project directory holding `.claude/commands/e2e-<token>.md`, so the listing must come from the
 * terminal's own directory on its host, not from anything the test told the phone.
 */

import { test, expect, type Browser, type Page } from '@playwright/test';
import { mkdtempSync, mkdirSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const MOCK = resolve(__dirname, '../fixtures/mock-scroll-tui.js');

/** A project directory with one command of its own, and a `claude` launcher in it. */
function writeProject(token: string): { dir: string; launcher: string } {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-slash-${token}-`));
  mkdirSync(join(dir, '.claude', 'commands'), { recursive: true });
  writeFileSync(join(dir, '.claude', 'commands', `e2e-${token}.md`),
    `---\ndescription: The project's own command ${token}\n---\n\nTHE BODY MUST NOT BE READ OUT.\n`);
  if (isWindows) {
    const launcher = join(dir, 'claude.cmd');
    writeFileSync(launcher, `@node "${MOCK}" ${token} scroll\r\n`);
    return { dir, launcher };
  }
  const launcher = join(dir, 'claude');
  writeFileSync(launcher, `#!/bin/sh\nexec node '${MOCK}' ${token} scroll\n`);
  chmodSync(launcher, 0o755);
  return { dir, launcher };
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ baseURL, viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 3 });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

test.describe('mobile slash commands', () => {
  test.setTimeout(180_000);

  test.afterEach(async () => {
    await closeAllSessions();
  });

  test('/ lists the agent’s commands, its project’s own included; a tap types “/compact ” into the compose box', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const { dir, launcher } = writeProject(token);
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    // The phone first, and no `claude` on it: one an earlier test just closed can still be listed for a moment, and
    // with only it listed a later "exactly one" would pick it.
    const phone = await openPhone(browser, baseURL);
    const rows = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i });
    await expect(rows).toHaveCount(0, { timeout: 45_000 });
    await runCommand(page, `cd '${dir.replace(/\\/g, '/')}'`);
    await runCommand(page, `/x ${launcher.replace(/\\/g, '/')}`);
    try {
      await expect(rows).toHaveCount(1, { timeout: 45_000 });
      const row = rows.first();
      await row.getByTestId('mobile-open-terminal').tap();
      const view = phone.getByTestId('terminal-view');
      await expect(view.getByTestId('watch-screen')).toContainText('SCROLL wheelUp=0', { timeout: 30_000 });

      await view.getByTestId('terminal-keys-toggle').tap();
      await view.locator('[data-testid="terminal-keys-more"] [data-key="slash"]').tap();
      const sheet = view.getByTestId('terminal-commands');
      await expect(sheet).toBeVisible();
      await expect(sheet).toBeInViewport();
      const names = sheet.getByTestId('terminal-command');
      // Claude Code's common built-ins first, in the table's order.
      await expect(names.first()).toHaveAttribute('data-name', 'clear', { timeout: 30_000 });
      await expect(names.nth(1)).toHaveAttribute('data-name', 'compact');
      // The project's own, read on the host from the terminal's directory: its name and description, never its body.
      const own = sheet.locator(`[data-name="e2e-${token}"]`);
      await expect(own).toBeVisible({ timeout: 30_000 });
      await expect(own).toContainText(`The project's own command ${token}`);
      await expect(sheet).not.toContainText('THE BODY');
      for (const box of await sheet.locator('button').evaluateAll((els) => els.map((e) => e.getBoundingClientRect().toJSON()))) {
        expect(box.height).toBeGreaterThanOrEqual(43.5);
      }
      await expect(view.getByTestId('terminal-compose')).toBeInViewport();

      // The filter narrows it.
      await sheet.getByTestId('terminal-commands-filter').fill('compa');
      await expect(names.first()).toHaveAttribute('data-name', 'compact');
      await expect(sheet.locator(`[data-name="e2e-${token}"]`)).toHaveCount(0);
      await phone.screenshot({ path: testInfo.outputPath('mobile-slash-sheet.png') });

      await sheet.locator('[data-name="compact"]').tap();
      await expect(sheet).toHaveCount(0);
      await expect(view.getByTestId('terminal-compose')).toHaveValue('/compact ');
      // Nothing was sent: the program saw no input.
      await expect(view.getByTestId('watch-screen')).toContainText('other=0');
    } finally {
      await phone.context().close();
    }
  });
});
