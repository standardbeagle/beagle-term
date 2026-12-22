// e2e: windows: local shell or ConPTY terminal
/**
 * Files on the phone (docs/design/web-client/DESIGN.md, "Files"), at a phone viewport against the dev backend: the
 * phone attaches a file to an agent's terminal — the file lands on the terminal's computer and its path is typed at
 * the agent's prompt, as a drop or paste does on the desktop — and saves a file from that computer by its path. Without
 * the Transfer files scope the sheet says how to turn it on and nothing is sent.
 *
 * The agent is `fixtures/mock-agent-prompt.js` behind a launcher named `claude` (as in mobile-terminal.spec.ts): the
 * daemon takes it for an agent, so the phone may type into it with the default scopes, and it reports every key
 * (`ENTER:<line>`), which is how the test reads the path the phone typed. `?scopes=files` grants the scope a paired
 * device would get in Settings › Remote access; the web host's gate and per-socket reply routing are covered by
 * `FileTransferGateTests` and `DeviceSocketHubWatchTests`.
 */

import { test, expect, devices, type Page, type Browser } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync, readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-agent-prompt.js');

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

function writeLauncher(dir: string, token: string): string {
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

/** The text of the desktop's inline terminal running the mock, or ''. */
async function desktopText(page: Page, token: string): Promise<string> {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { isWrapped: boolean; translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const term = el.__beagleXterm;
      if (!term) continue;
      // A wrapped row is joined to the one before it, so a long typed path reads as one line.
      let text = '';
      const buf = term.buffer.active;
      for (let i = 0; i < buf.length; i++) {
        const line = buf.getLine(i);
        text += (line?.translateToString(!buf.getLine(i + 1)?.isWrapped) ?? '') + (buf.getLine(i + 1)?.isWrapped ? '' : '\n');
      }
      if (text.includes(`agent-${tok}`)) return text;
    }
    return '';
  }, { tok: token, active: ACTIVE });
}

async function openPhone(browser: Browser, baseURL: string | undefined, search = ''): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL, acceptDownloads: true });
  const phone = await context.newPage();
  await phone.goto(`/m/${search}`);
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

async function openAgentTerminal(phone: Page) {
  const row = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i }).first();
  await expect(row, 'the agent’s terminal never reached the phone’s inbox').toBeVisible({ timeout: 45_000 });
  await row.getByTestId('mobile-open-terminal').tap();
  const view = phone.getByTestId('terminal-view');
  await expect(view.getByTestId('watch-screen')).toContainText('Do you want to proceed?', { timeout: 30_000 });
  return view;
}

/** A path as typed (bare, or quoted for the host's shell) back to the path. */
function unquote(typed: string): string {
  const t = typed.trim();
  if (t.startsWith("'") && t.endsWith("'")) return t.slice(1, -1).replace(/'\\''/g, "'");
  if (t.startsWith('"') && t.endsWith('"')) return t.slice(1, -1);
  return t;
}

test.describe('mobile file transfer', () => {
  test.setTimeout(240_000);

  test('the phone attaches a file — it lands on the computer and its path is typed — and saves one back', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-files-${token}-`));
    const launcher = writeLauncher(dir, token);
    const onHost = join(dir, `report-${token}.txt`);
    writeFileSync(onHost, `report from the computer ${token}\n`);

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `/x ${launcher.replace(/\\/g, '/')}`);
    await expect.poll(() => desktopText(page, token), { timeout: 30_000 }).toContain('Do you want to proceed?');

    const phone = await openPhone(browser, baseURL, '?scopes=files');
    try {
      const view = await openAgentTerminal(phone);
      // Past the menu, so the next keys are the agent's input line.
      await view.getByTestId('terminal-answer').first().tap();
      await expect.poll(() => desktopText(page, token), { timeout: 15_000 }).toContain('ANSWER:1');

      // ---- attach: a file from the phone goes to the computer, its path is typed at the prompt --------------
      const files = view.getByTestId('terminal-files');
      expect((await files.boundingBox())?.height ?? 0).toBeGreaterThanOrEqual(44);
      await files.tap();
      const sheet = phone.getByTestId('mobile-files-sheet');
      await expect(sheet.getByTestId('mobile-files-attach')).toHaveText('Attach a file');
      await phone.screenshot({ path: testInfo.outputPath('mobile-files-sheet.png'), fullPage: true });
      const content = Buffer.from(`from the phone ${token}\n\u0000\u00ff binary tail`, 'latin1');
      await sheet.getByTestId('mobile-files-input').setInputFiles({ name: `photo ${token}.txt`, mimeType: 'text/plain', buffer: content });
      await expect(sheet).toHaveCount(0, { timeout: 30_000 });

      // The path is typed, not sent: the user's own Enter sends it.
      await expect.poll(() => desktopText(page, token), { timeout: 15_000 }).toContain('pasted-files');
      expect(await desktopText(page, token)).not.toMatch(/ENTER:.*pasted-files/);
      await view.locator('[data-testid="terminal-key"][data-key="enter"]').tap();
      await expect.poll(() => desktopText(page, token), { timeout: 15_000 }).toMatch(/ENTER:.*pasted-files/);
      const typed = /ENTER:(.*pasted-files.*)$/m.exec(await desktopText(page, token))?.[1] ?? '';
      const landed = unquote(typed);
      expect(landed, `typed: ${typed}`).toContain(`photo_${token}.txt`);
      expect(existsSync(landed), `the file is not on the computer at ${landed}`).toBe(true);
      expect(readFileSync(landed)).toEqual(content);

      // ---- save: a file on the computer, by its path, comes to the phone ---------------------------------
      await files.tap();
      await sheet.getByTestId('mobile-files-path').fill(onHost);
      const downloading = phone.waitForEvent('download');
      await sheet.getByTestId('mobile-files-download').tap();
      const download = await downloading;
      expect(download.suggestedFilename()).toBe(`report-${token}.txt`);
      expect(readFileSync(await download.path())).toEqual(readFileSync(onHost));
      await expect(sheet.getByTestId('mobile-files-status')).toHaveAttribute('data-kind', 'done');

      // A path that names nothing says so, and nothing is saved.
      await sheet.getByTestId('mobile-files-path').fill(join(dir, 'nope.txt'));
      await sheet.getByTestId('mobile-files-download').tap();
      await expect(sheet.getByTestId('mobile-files-status')).toHaveAttribute('data-kind', 'error', { timeout: 15_000 });
      await phone.screenshot({ path: testInfo.outputPath('mobile-files-saved.png'), fullPage: true });
    } catch (error) {
      console.log(`[mobile files] desktop:\n${(await desktopText(page, token)).slice(-2000)}`);
      console.log(`[mobile files] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });

  test('without the Transfer files scope the sheet says how to turn it on, and offers nothing', async ({ page, browser, baseURL }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-mobile-nofiles-${token}-`));
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `/x ${writeLauncher(dir, token).replace(/\\/g, '/')}`);
    await expect.poll(() => desktopText(page, token), { timeout: 30_000 }).toContain('Do you want to proceed?');

    const phone = await openPhone(browser, baseURL);
    try {
      const view = await openAgentTerminal(phone);
      await view.getByTestId('terminal-files').tap();
      const sheet = phone.getByTestId('mobile-files-sheet');
      await expect(sheet.getByTestId('mobile-files-off')).toContainText('Transfer files');
      await expect(sheet.getByTestId('mobile-files-attach')).toHaveCount(0);
      await expect(sheet.getByTestId('mobile-files-download')).toHaveCount(0);
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
