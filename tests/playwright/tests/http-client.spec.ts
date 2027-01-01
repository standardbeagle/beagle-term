// e2e: linux
/**
 * The HTTP client, end to end (docs/features/http-client.md):
 *
 * - a `curl` typed at the prompt runs the REAL program (the server sees curl's own User-Agent, and
 *   no HTTP widget appears);
 * - `bctl http …` run in a terminal of the page opens the HTTP request panel beside it, filled
 *   in and NOT sent; an edited header goes out on Send;
 * - the persisted panel has its typed Authorization blanked, and a reload brings the panel back
 *   asking for it again, WITHOUT re-sending;
 * - `bctl http --send --json` sends and opens nothing;
 * - a picked environment fills a request in, and the panel names the variable whose value was not kept.
 *
 * The unit layers pin each seam: the importer (HttpCommandLineTests), the http.request RPC with a
 * fake window (HttpClientRpcHandlerTests), redaction (HttpCredentialsTests), the window verb
 * (window-command-handlers.test.ts), the CLI's flag split (tools/bctl/http_test.go), and that a
 * typed curl has no HTTP path (TypedCurlRunsTheRealProgramTests). Only this proves the whole path:
 * a real terminal's token reaches its daemon, the daemon parses and asks THIS window, and a reload
 * restores what was persisted.
 *
 * The server is this spec's own, on 127.0.0.1, and counts its hits: "not
 * sent" is a number. A second desktop exists throughout and must show no panel
 * (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { createServer, type Server } from 'node:http';
import { randomUUID } from 'node:crypto';
import type { AddressInfo } from 'node:net';
import { closeAllSessions, textarea, tabs, addDesktop, runCommand } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { hostInFront } from '../fixtures/file-table';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
const panelWidget = (page: Page) => page.locator(`${active} .widget-panel [data-testid="http-widget"]`);
const paneTab = (page: Page, kind: 'cli' | 'widget') => page.locator(`${active} [data-testid="pane-tab"][data-tab-kind="${kind}"]`);
const anyHttpWidget = (page: Page) => page.locator(`${active} [data-testid="http-widget"]`);

/** Every terminal on the active desktop as text (soft-wrapped rows joined), as process-messaging reads them. */
async function terminalText(page: Page): Promise<string> {
  const all = await page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
    const term = (el as HTMLElement & {
      __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { isWrapped: boolean; translateToString(trim?: boolean): string } | undefined } } };
    }).__beagleXterm;
    const lines: string[] = [];
    if (term) {
      const buffer = term.buffer.active;
      for (let i = 0; i < buffer.length; i++) {
        const row = buffer.getLine(i);
        const text = row?.translateToString(!buffer.getLine(i + 1)?.isWrapped) ?? '';
        if (row?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
        else lines.push(text);
      }
    }
    return lines.join('\n');
  }), `${active} .inline-pty .xterm`);
  return all.join('\n');
}

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

async function headerValue(widget: Locator, index: number): Promise<Locator> {
  await widget.getByTestId('http-tab-headers').click();
  return widget.getByTestId('http-header-value').nth(index);
}

test.describe('http client', () => {
  test.setTimeout(240_000);

  let server: Server;
  let port = 0;
  let hits = 0;
  let last: { probe: string | null; auth: string | null; ua: string | null } = { probe: null, auth: null, ua: null };

  test.beforeAll(async () => {
    server = createServer((req, res) => {
      if (!req.url?.startsWith('/echo')) { res.writeHead(404).end(); return; }
      hits++;
      const header = (name: string) => { const v = req.headers[name]; return typeof v === 'string' ? v : null; };
      last = { probe: header('x-probe'), auth: header('authorization'), ua: header('user-agent') };
      res.writeHead(200, { 'content-type': 'application/json', 'x-hit': String(hits) });
      res.end(JSON.stringify({ hit: hits, probe: last.probe, method: req.method }));
    });
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    port = (server.address() as AddressInfo).port;
  });

  test.afterAll(async () => {
    await new Promise<void>((resolve) => server.close(() => resolve()));
  });

  test('typed curl runs curl; bctl http opens the panel unsent; reload keeps it, blanks the token, re-sends nothing', async ({ page }) => {
    const url = `http://127.0.0.1:${port}/echo`;
    const token = randomUUID().slice(0, 8);
    const bctl = buildBctl();
    await installBackendSocketSeam(page);
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    const mainTab = (await tabs(page).count()) - 1;
    await addDesktop(page);
    const otherTab = (await tabs(page).count()) - 1;
    await tabs(page).nth(mainTab).click();
    await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    // ---- a typed curl is curl --------------------------------------------------------------
    await runCommand(page, `curl -s -H 'X-Probe: typed' ${url}`);
    await expect.poll(() => hits, { timeout: 30_000, message: 'the typed curl never reached the server' }).toBe(1);
    expect(last.probe).toBe('typed');
    expect(last.ua ?? '').toMatch(/^curl\//);
    await expect(anyHttpWidget(page)).toHaveCount(0);

    // ---- a terminal with bctl ------------------------------------------------------------
    const initial = await processTabs(page).count();
    const script = Buffer.from(
      `$bc = '${bctl}'; `
      + `Write-Output ('ready-' + '${token}')`,
      'utf16le').toString('base64');
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
    await textarea(page).press('Enter');
    await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
      .toBeGreaterThan(Math.max(initial, 1));
    await expect.poll(() => terminalText(page), { timeout: 30_000, message: 'the tile never ran its script' })
      .toContain(`ready-${token}`);
    const term = terminals(page).first();

    // ---- bctl http: the panel opens as a tab of the terminal's pane, filled in, not sent ------------
    await typeIn(page, term, `& $bc http -H 'X-Probe: one' -H 'Authorization: Bearer typed-${token}' ${url}; "http=$LASTEXITCODE"`);
    await expect.poll(() => terminalText(page), { timeout: 30_000, message: 'bctl http failed' }).toMatch(/http=0/);
    const panel = panelWidget(page);
    await expect(panel).toHaveCount(1, { timeout: 15_000 });
    await expect(panel.getByTestId('http-url')).toHaveValue(url);
    await expect(await headerValue(panel, 0)).toHaveValue('one');
    await expect(panel.getByTestId('http-response')).toHaveCount(0);
    expect(hits).toBe(1);

    // ---- edit and send ------------------------------------------------------------------------
    const probe = await headerValue(panel, 0);
    await probe.fill('two');
    await expect(probe).toHaveValue('two');
    await panel.getByTestId('http-send').click();
    await expect(panel.getByTestId('http-response-body')).toContainText('two', { timeout: 30_000 });
    expect(hits).toBe(2);
    expect(last.auth).toBe(`Bearer typed-${token}`);
    expect(last.ua ?? '').not.toMatch(/^curl\//);

    // ---- --send --json sends from the terminal's host and opens nothing ---------------------
    // The panel took the pane; the command line is the tab beside it.
    await paneTab(page, 'cli').locator('.glyph.own').click();
    await typeIn(page, term, `& $bc http --send --json -H 'X-Probe: json' ${url} | Out-Null; "sent=$LASTEXITCODE"`);
    await expect.poll(() => terminalText(page), { timeout: 30_000, message: 'bctl http --send --json failed' }).toMatch(/sent=0/);
    expect(hits).toBe(3);
    expect(last.probe).toBe('json');
    await expect(paneTab(page, 'widget'), 'bctl http --send opened a panel').toHaveCount(1);
    await paneTab(page, 'widget').locator('.glyph.own').click();
    await expect(panelWidget(page)).toHaveCount(1);

    // ---- what is persisted: the definition, with the typed token blanked ---------------------
    await waitForLayoutPersisted(page, (desktops) => desktops.some((d) =>
      (d.attachments ?? []).some((a) => a.kind === 'widget' && JSON.stringify(a).includes('two'))));
    const persisted = JSON.stringify(await waitForLayoutPersisted(page));
    expect(persisted).not.toContain(`typed-${token}`);

    // ---- reload: back with its request, the token asked for again, nothing re-sent ------------
    await page.reload();
    await waitForRestoreSettled(page);
    const restored = panelWidget(page);
    await expect(restored).toHaveCount(1, { timeout: 30_000 });
    await expect(restored.getByTestId('http-url')).toHaveValue(url);
    await expect(restored.getByTestId('http-redacted')).toContainText('Authorization');
    await expect(await headerValue(restored, 0)).toHaveValue('two');
    await expect(await headerValue(restored, 1)).toHaveValue('');
    await expect(restored.getByTestId('http-response')).toHaveCount(0);
    await page.waitForTimeout(2_000);
    expect(hits).toBe(3);

    // ---- re-enter it and send from the restored panel ----------------------------------------
    const auth = await headerValue(restored, 1);
    await auth.fill(`Bearer again-${token}`);
    await expect(restored.getByTestId('http-send')).toBeEnabled({ timeout: 30_000 });
    await restored.getByTestId('http-send').click();
    await expect(restored.getByTestId('http-response-body')).toContainText('two', { timeout: 30_000 });
    expect(hits).toBe(4);
    expect(last.auth).toBe(`Bearer again-${token}`);
    await expect(restored.getByTestId('http-redacted')).toHaveCount(0);

    // ---- the other desktop shows none of it ----------------------------------------------------
    await tabs(page).nth(otherTab).click();
    await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
    await expect(anyHttpWidget(page)).toHaveCount(0);
  });

  test('a picked environment fills the request in, and names the variable to keep as a secret', async ({ page }) => {
    const mark = randomUUID().slice(0, 8);
    const name = `env-${mark}`;
    const bctl = buildBctl();
    await installBackendSocketSeam(page);
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const host = await hostInFront(page);
    const ask = (method: string, params: Record<string, unknown>) => page.evaluate(async ({ method, params }) => {
      const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as
        { request(m: string, p: Record<string, unknown>): Promise<Record<string, unknown>> };
      return rpc.request(method, params);
    }, { method, params: { sessionManagerId: host, ...params } });

    const saved = await ask('http:saveEnvironment', { environment: { name, variables: [
      { name: 'base', value: `http://127.0.0.1:${port}`, enabled: true },
      { name: 'token', value: `typed-${mark}`, enabled: true },
    ] } });
    try {
      expect(saved.redacted).toEqual(['token']);
      const script = Buffer.from(`$bc = '${bctl}'; Write-Output ('ready-' + '${mark}')`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => terminalText(page), { timeout: 30_000, message: 'the tile never ran its script' }).toContain(`ready-${mark}`);
      await typeIn(page, terminals(page).first(), `& $bc http -H 'X-Probe: ${mark}' '{{base}}/echo'`);
      const panel = panelWidget(page);
      await expect(panel).toHaveCount(1, { timeout: 30_000 });
      const before = hits;

      const notice = panel.getByTestId('http-environment-secrets');
      await expect(notice).toHaveCount(0);
      await panel.getByTestId('http-environment').selectOption(name);
      await expect(notice).toContainText('token');
      await expect(notice).toContainText('{{secret:NAME}}');
      await expect(notice).not.toContainText('base');
      await panel.getByTestId('http-send').click();
      await expect(panel.getByTestId('http-response-body')).toContainText(mark, { timeout: 30_000 });
      expect(hits).toBe(before + 1);

      // The blanked variable itself: nothing is sent, and the panel says what to do.
      await (await headerValue(panel, 0)).fill('{{token}}');
      await panel.getByTestId('http-send').click();
      await expect(panel.getByTestId('http-error')).toContainText('{{secret:NAME}}', { timeout: 30_000 });
      expect(hits).toBe(before + 1);
    } finally {
      await ask('http:deleteEnvironment', { name });
    }
  });
});
