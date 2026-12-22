// e2e: windows: needs bctl or the tmux shim beside the dev daemon, which only a Windows Debug build makes
/**
 * Where a page opens, end to end: Settings > General > "Open web pages in" chooses the system browser
 * (the default) or the BeagleTerm browser, a terminal's `bctl open <url>` follows it, explicit
 * `--system` / `--panel` do not, and a panel hands its CURRENT page to the system browser.
 *
 * The unit layers pin each seam — the routing matrix (browser-open.test.ts: setting x target x
 * remote/local), the daemon carrying a target without deciding one (ProcessOpenUrlRpcTests), the
 * flags (tools/bctl/open_test.go) and the http/https check (BrowserOpenExternalTests). Only this
 * proves that a real terminal's request crosses the daemon and lands where the window's setting says,
 * and that the panel's button sends the address the page navigated to, not the one it opened with.
 *
 * No real browser is launched: an init script answers `browser:openExternal` in the page itself and
 * records it, so the frame the app sends is what the test reads. The pages come from a server this
 * spec starts on 127.0.0.1, which the panel's loopback proxy can reach.
 *
 * `bctl` is the tmux shim under its own name (see process-messaging.spec.ts): the daemon ships
 * bctl as tmux-shim/tmux, and a copy named anything else is the full CLI. A second desktop
 * exists throughout and must gain no panel (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop, openSettings } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
const panels = (page: Page) => page.locator(`${active} .browser-panel`);

/** Every terminal on the active desktop, as text. */
async function readTerminals(page: Page): Promise<string[]> {
  return page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
    const term = (el as HTMLElement & {
      __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { isWrapped: boolean; translateToString(trim?: boolean): string } | undefined } } };
    }).__beagleXterm;
    if (!term) return '';
    const buffer = term.buffer.active;
    const lines: string[] = [];
    for (let i = 0; i < buffer.length; i++) {
      const row = buffer.getLine(i);
      const text = row?.translateToString(!buffer.getLine(i + 1)?.isWrapped) ?? '';
      if (row?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
      else lines.push(text);
    }
    return lines.join('\n');
  }), `${active} .inline-pty .xterm`);
}

const allText = async (page: Page) => (await readTerminals(page)).join('\n');

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

/** The addresses the app asked the system browser to open, in order. */
const openedExternally = (page: Page) =>
  page.evaluate(() => [...((window as unknown as { __openedExternally?: string[] }).__openedExternally ?? [])]);

/** Settings > General > "Open web pages in": choose one and close Settings. */
async function chooseOpenPagesIn(page: Page, label: 'System browser' | 'BeagleTerm browser'): Promise<void> {
  await openSettings(page);
  await page.getByRole('button', { name: /General/ }).click();
  const choice = page.getByRole('radiogroup', { name: 'Open web pages in' }).getByRole('radio', { name: label });
  await choice.click();
  await expect(choice).toHaveAttribute('aria-checked', 'true');
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog', { name: 'Settings' })).toHaveCount(0);
}

test.describe('where a page opens', () => {
  test.setTimeout(240_000);

  let server: Server;
  let port = 0;

  test.beforeAll(async () => {
    server = createServer((req, res) => {
      const second = req.url?.startsWith('/second');
      res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
      res.end(second
        ? '<!doctype html><title>Second page</title><h1>second page</h1>'
        : '<!doctype html><title>First page</title><h1>first page</h1><a href="/second?from=link">to the second page</a>');
    });
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    port = (server.address() as AddressInfo).port;
  });

  test.afterAll(async () => {
    await new Promise<void>((resolve) => server.close(() => resolve()));
  });

  test('the setting sends bctl open to a panel, and the panel hands its current page to the system browser', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const first = `http://127.0.0.1:${port}/`;
    const context = await browser.newContext();
    // Answer browser:openExternal here instead of letting the backend launch a browser, and keep it.
    await context.addInitScript(() => {
      const w = window as unknown as { __openedExternally: string[] };
      w.__openedExternally = [];
      const send = WebSocket.prototype.send;
      WebSocket.prototype.send = function (this: WebSocket, data: Parameters<WebSocket['send']>[0]) {
        if (typeof data === 'string' && data.includes('"browser:openExternal"')) {
          try {
            const msg = JSON.parse(data) as { type?: string; payload?: { url?: string; correlationId?: string } };
            if (msg.type === 'browser:openExternal') {
              w.__openedExternally.push(String(msg.payload?.url ?? ''));
              const reply = { type: 'browser:openExternal:result', payload: { url: msg.payload?.url, correlationId: msg.payload?.correlationId } };
              setTimeout(() => this.dispatchEvent(new MessageEvent('message', { data: JSON.stringify(reply) })), 0);
              return;
            }
          } catch { /* not ours: send it on */ }
        }
        return send.call(this, data);
      };
    });
    const page = await context.newPage();
    let settingChanged = false;

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      const mainTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- the setting -------------------------------------------------------------------------
      await chooseOpenPagesIn(page, 'BeagleTerm browser');
      settingChanged = true;

      // ---- a terminal, and bctl beside it ----------------------------------------------
      const initial = await processTabs(page).count();
      const script = Buffer.from(
        `Write-Output 'opener-${token}'; $bc = Join-Path ([IO.Path]::GetTempPath()) 'bctl-${token}.exe'; `
        + `Copy-Item (Get-Command tmux -CommandType Application | Select-Object -First 1).Source $bc -Force`,
        'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the terminal tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'the terminal never started' }).toContain(`opener-${token}`);
      const term = terminals(page).first();

      // ---- no flag: the setting says panel --------------------------------------------------
      await typeIn(page, term, `& $bc open ${first}; "open=$LASTEXITCODE"`);
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'bctl open failed' }).toMatch(/open=0/);
      await expect(panels(page)).toHaveCount(1, { timeout: 30_000 });
      const panel = panels(page).first();
      await expect(panel.getByLabel('Address')).toHaveValue(first);
      expect(await openedExternally(page), 'a page the setting sends to a panel must not also reach the system browser').toEqual([]);

      // ---- --system: explicit, whatever the setting says --------------------------------------
      await typeIn(page, term, `& $bc open --system ${first}system; "sys=$LASTEXITCODE"`);
      await expect.poll(() => allText(page), { timeout: 30_000, message: 'bctl open --system failed' }).toMatch(/sys=0/);
      await expect.poll(() => openedExternally(page), { timeout: 30_000 }).toEqual([`${first}system`]);
      await expect(panels(page)).toHaveCount(1);

      // ---- the panel navigates, then hands its CURRENT page to the system browser ------------
      await panel.frameLocator('iframe.page').getByRole('link', { name: 'to the second page' }).click();
      const second = `http://127.0.0.1:${port}/second?from=link`;
      await expect(panel.getByLabel('Address')).toHaveValue(second, { timeout: 30_000 });
      await panel.getByRole('button', { name: 'Open in system browser' }).click();
      await expect.poll(() => openedExternally(page), { timeout: 15_000 }).toEqual([`${first}system`, second]);
      // The panel stays open: handing the page on is not closing it.
      await expect(panels(page)).toHaveCount(1);

      // ---- the other desktop gained nothing --------------------------------------------------
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(panels(page)).toHaveCount(0);
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });

      // ---- tidy ------------------------------------------------------------------------------
      await panel.getByRole('button', { name: 'Close panel' }).click();
      await expect(panels(page)).toHaveCount(0);
      await typeIn(page, terminals(page).first(), `Remove-Item $bc -ErrorAction SilentlyContinue`);
    } catch (error) {
      const seen = await readTerminals(page).catch(() => [] as string[]);
      console.log(`[browser-open-target] ${seen.length} terminal(s) on the active desktop at failure\n`
        + seen.map((t, i) => `--- terminal ${i} ---\n${t.trimEnd().slice(-2000)}`).join('\n'));
      throw error;
    } finally {
      // The setting is persisted in this instance's database: put the default back for every later spec.
      if (settingChanged) await chooseOpenPagesIn(page, 'System browser').catch(() => {});
      await context.close();
      await closeAllSessions().catch(() => {});
    }
  });
});
