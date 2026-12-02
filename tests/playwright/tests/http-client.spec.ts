/**
 * The HTTP client, end to end: a `curl` typed at the prompt is sent by the daemon itself and shows
 * up as the editable HTTP widget (not as curl's text), an edited header goes out on Resend, "Open as
 * panel" makes an `httpRequest` widget panel, and a reload brings that panel back with its request
 * definition WITHOUT sending it again.
 *
 * The unit layers pin each seam: the parse decision and its native fallbacks (HttpCommandLineTests),
 * the copy-as-curl round trip (CurlRoundTripTests), secrets and redaction (HttpRequestRunnerTests,
 * HttpClientRpcHandlerTests), the panel's payload and redaction requests (HttpRequestWidget vitest),
 * and that a restore is answered locally (http-client.test.ts). Only this proves the typed line
 * crosses sm.exec into the daemon's interception and that a real reload does not re-send.
 *
 * The server is this spec's own, on 127.0.0.1, and counts its hits: "not re-sent" is a number, not
 * an absence of something on screen. A second desktop exists throughout and must show no widget
 * (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { closeAllSessions, textarea, tabs, addDesktop, runCommand } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden)';
const inlineWidget = (page: Page) => page.locator(`${active} .exec-slot:not(.parked) .execution-block [data-testid="http-widget"]`);
const panelWidget = (page: Page) => page.locator(`${active} .widget-panel [data-testid="http-widget"]`);

async function setHeader(widget: Locator, value: string): Promise<void> {
  await widget.getByTestId('http-tab-headers').click();
  const input = widget.getByTestId('http-header-value').first();
  await input.fill(value);
  await expect(input).toHaveValue(value);
}

test.describe('http client', () => {
  test.setTimeout(180_000);

  let server: Server;
  let port = 0;
  let hits = 0;

  test.beforeAll(async () => {
    server = createServer((req, res) => {
      if (!req.url?.startsWith('/echo')) { res.writeHead(404).end(); return; }
      hits++;
      res.writeHead(200, { 'content-type': 'application/json', 'x-hit': String(hits) });
      res.end(JSON.stringify({ hit: hits, probe: req.headers['x-probe'] ?? null, method: req.method }));
    });
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    port = (server.address() as AddressInfo).port;
  });

  test.afterAll(async () => {
    await new Promise<void>((resolve) => server.close(() => resolve()));
  });

  test('typed curl becomes the HTTP panel; edit, resend, pop out, reload restores without resending', async ({ page }) => {
    const url = `http://127.0.0.1:${port}/echo`;
    await installBackendSocketSeam(page);
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    const mainTab = (await tabs(page).count()) - 1;
    await addDesktop(page);
    await tabs(page).nth(mainTab).click();
    await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    // ---- typed curl: the daemon sends it, the widget shows it ---------------------------------
    await runCommand(page, `curl -H 'X-Probe: one' ${url}`);
    const inline = inlineWidget(page);
    await expect(inline).toHaveCount(1, { timeout: 30_000 });
    await expect(inline.getByTestId('http-status')).toContainText('200');
    await expect(inline.getByTestId('http-response-body')).toContainText('one');
    expect(hits).toBe(1);

    // ---- edit a header and resend ------------------------------------------------------------
    await setHeader(inline, 'two');
    await inline.getByTestId('http-send').click();
    await expect(inline.getByTestId('http-response-body')).toContainText('two', { timeout: 30_000 });
    expect(hits).toBe(2);

    // ---- open as a panel: shows what the prompt showed, sends nothing --------------------------
    await inline.getByTestId('http-popout').click();
    const panel = panelWidget(page);
    await expect(panel).toHaveCount(1, { timeout: 15_000 });
    await expect(panel.getByTestId('http-response-body')).toContainText('two');
    await setHeader(panel, 'three');
    // The panel's binding is the request definition; wait until the edit is what the layout holds.
    await waitForLayoutPersisted(page, (desktops) => desktops.some((d) =>
      (d.attachments ?? []).some((a) => a.kind === 'widget' && JSON.stringify(a).includes('three'))));
    expect(hits).toBe(2);

    // ---- reload: the panel comes back with its request, and nothing is re-sent ----------------
    await page.reload();
    await waitForRestoreSettled(page);
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const restored = panelWidget(page);
    await expect(restored).toHaveCount(1, { timeout: 30_000 });
    await restored.getByTestId('http-tab-headers').click();
    await expect(restored.getByTestId('http-header-value').first()).toHaveValue('three');
    await expect(restored.getByTestId('http-url')).toHaveValue(url);
    await expect(restored.getByTestId('http-response')).toHaveCount(0);
    // Give a would-be re-send every chance to land before counting.
    await page.waitForTimeout(2_000);
    expect(hits).toBe(2);

    // ---- and it still works: Send from the restored panel ------------------------------------
    await expect(restored.getByTestId('http-send')).toBeEnabled({ timeout: 30_000 });
    await restored.getByTestId('http-send').click();
    await expect(restored.getByTestId('http-response-body')).toContainText('three', { timeout: 30_000 });
    expect(hits).toBe(3);

    // ---- the other desktop shows none of it ----------------------------------------------------
    await tabs(page).nth(mainTab + 1).click();
    await expect(page.locator(`${active} [data-testid="http-widget"]`)).toHaveCount(0);
  });

  test('a curl with a flag the panel does not know runs as before, not as the panel', async ({ page }) => {
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const before = hits;
    // An unknown flag is never dropped: the line falls back to whatever `curl` runs today.
    await runCommand(page, `curl --tcp-nodelay -s http://127.0.0.1:${port}/echo`);
    await expect(inlineWidget(page)).toHaveCount(0);
    // Whatever ran, it was not the daemon's HTTP client: no widget, and at most the real program's one hit.
    expect(hits - before).toBeLessThanOrEqual(1);
  });
});
