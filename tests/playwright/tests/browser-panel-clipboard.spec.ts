// e2e: linux
/**
 * The clipboard and a site shown in a browser panel: its own Copy button works on a press; its Paste button only after the
 * user allowed that site in the panel; Ctrl+V always. A second site, a frame inside the page and a program that drives the
 * panel get nothing from that yes, and it can be taken back in Settings.
 *
 * The order of looking up, reading and taking back is the model panel-clipboard-permission; what the store believes is
 * browser-clipboard.test.ts. Only this has a real page on the panel's proxy, the browser's own rules for frames, and a press.
 * The browser grants the clipboard to every origin here, as the app's web view does, so what stops a page is the panel.
 */
import { test, expect, type FrameLocator, type Page } from '@playwright/test';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { closeAllSessions, openSettings, textarea } from '../fixtures';
import { drive, openPanel, panelOf } from '../fixtures/browser-panel';

const SECRET = 'correct horse';

/** Copies, pastes and reads in a frame of its own origin, and one of `other`'s. */
const sitePage = (name: string, other: string) => `<!doctype html><title>${name}</title><h1>${name}</h1>
<button id="copy">Copy</button><button id="paste">Paste</button><output id="out"></output><textarea id="box"></textarea>
<iframe id="own" src="/inner"></iframe><iframe id="foreign" allow="clipboard-read" src="${other}/inner"></iframe>
<script>
  const out = document.getElementById('out');
  const say = (p) => { out.textContent = '...'; p.then((t) => { out.textContent = 'ok:' + (t ?? ''); }, (e) => { out.textContent = e.name; }); };
  document.getElementById('copy').onclick = () => say(navigator.clipboard.writeText('copied by ${name}'));
  document.getElementById('paste').onclick = async () => {
    const may = await navigator.permissions.query({ name: 'clipboard-read' });
    if (may.state === 'denied') { out.textContent = 'gave up'; return; }
    say(navigator.clipboard.readText());
  };
</script>`;
/** Tries the browser's way, and the panel's message, sent to every window above it. */
const innerPage = `<!doctype html><button id="paste">Paste</button><output id="out"></output><script>
  const out = document.getElementById('out');
  addEventListener('message', (e) => { if (e.data && typeof e.data.text === 'string') out.textContent = 'leaked:' + e.data.text; });
  document.getElementById('paste').onclick = () => {
    for (const w of [parent, top]) w.postMessage({ __bt: 1, event: 'clipboard', ask: 1, pressed: true }, '*');
    navigator.clipboard.readText().then((t) => { out.textContent = 'leaked:' + t; }, (e) => { if (!out.textContent) out.textContent = e.name; });
  };
</script>`;

test.describe('the clipboard in a browser panel', () => {
  test.setTimeout(180_000);

  const servers: Server[] = [];
  let first = '';
  let second = '';

  test.beforeAll(async () => {
    const serve = async (body: () => string) => {
      const server = createServer((req, res) => {
        res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
        res.end(req.url === '/inner' ? innerPage : body());
      });
      servers.push(server);
      await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
      return `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
    };
    first = await serve(() => sitePage('first', second));
    second = await serve(() => sitePage('second', first));
  });

  test.afterAll(async () => {
    await Promise.all(servers.map((s) => new Promise<void>((resolve) => { s.close(() => resolve()); s.closeAllConnections(); })));
  });

  test('Copy works, Paste asks once for its site, Ctrl+V always works, and nobody else gets anything', async ({ page }) => {
    await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
    const logged: string[] = [];
    page.on('console', (m) => logged.push(m.text()));

    await closeAllSessions();
    try {
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const id = await openPanel(page, `${first}/`);
      const panel = page.locator(`[data-testid="browser-panel"][data-panel-id="${id}"]`);
      const site: FrameLocator = panel.frameLocator('iframe.page');
      const out = site.locator('#out');
      const bar = panel.getByTestId('browser-clipboard-bar');
      const allow = panel.getByTestId('browser-clipboard-allow');
      const ctrlV = async (text: string) => {
        await site.locator('#box').fill('');
        await site.locator('#box').press('Control+V');
        await expect(site.locator('#box')).toHaveValue(text);
      };
      const copied = () => page.evaluate(() => navigator.clipboard.readText());
      const copy = (text: string) => page.evaluate((t) => navigator.clipboard.writeText(t), text);
      await expect(site.getByRole('heading', { name: 'first' })).toBeVisible({ timeout: 30_000 });

      // ---- Copy: a press is enough, and nothing is asked ----------------------------------------
      await site.locator('#copy').click();
      await expect(out).toHaveText('ok:');
      expect(await copied()).toBe('copied by first');
      await expect(bar).toHaveCount(0);

      // ---- Paste: refused, and the panel says so; Ctrl+V works meanwhile ------------------------
      await copy(SECRET);
      await site.locator('#paste').click();
      await expect(out).toHaveText('NotAllowedError');
      await expect(bar).toContainText(first);
      await ctrlV(SECRET);

      // ---- a program that drives the panel cannot say yes, nor read ------------------------------
      for (const cmd of ['allow', 'clipboard', 'permission']) await expect(drive(page, id, cmd, { site: first })).rejects.toThrow(/unknown command/);
      const forged = await drive(page, id, 'eval', {
        expression: `(parent.postMessage({ type: 'ui:pref:set', payload: { key: 'browser.clipboard.${first}', value: 'allowed' } }, '*'),
          navigator.clipboard.readText().then((t) => 'leaked:' + t, (e) => e.name))`
      });
      expect(forged).toMatchObject({ value: 'NotAllowedError' });

      // ---- allowed: Paste works from the next press on, without asking ---------------------------
      await allow.click();
      await expect(bar).toContainText('may read your clipboard now');
      await site.locator('#paste').click();
      await expect(out).toHaveText(`ok:${SECRET}`);
      await expect(bar).toHaveCount(0);
      await ctrlV(SECRET);

      // ---- the frames in the allowed page get nothing ---------------------------------------------
      for (const frame of ['#own', '#foreign']) {
        const inner = site.frameLocator(frame);
        await inner.locator('#paste').click();
        await expect(inner.locator('#out'), frame).toHaveText('NotAllowedError');
      }

      // ---- while the user is elsewhere, neither does the allowed page -----------------------------
      const readNow = 'navigator.clipboard.readText().then((t) => "leaked:" + t, (e) => e.name)';
      await panel.getByLabel('Address').click();
      expect(await drive(page, id, 'eval', { expression: readNow })).toMatchObject({ value: 'NotAllowedError' });
      // ... nor when it takes the focus by itself
      expect(await drive(page, id, 'eval', { expression: `(document.getElementById('box').focus(), ${readNow})` })).toMatchObject({ value: 'NotAllowedError' });
      // ... nor while the mouse rests on the page and the user types beside it
      await site.getByRole('heading', { name: 'first' }).hover();
      await panel.getByLabel('Address').focus();
      await page.keyboard.press('End');
      expect(await drive(page, id, 'eval', { expression: `(document.getElementById('box').focus(), ${readNow})` })).toMatchObject({ value: 'NotAllowedError' });
      // ... nor in a window of its own, where the panel's rules for its frame would not hold
      expect(await drive(page, id, 'eval', { expression: 'String(window.open())' })).toMatchObject({ value: 'null' });

      // ---- nor by a click in another panel, when it takes the focus back at once ------------------
      const beside = panelOf(page, await openPanel(page, `${second}/`));
      const other = beside.frameLocator('iframe.page');
      await expect(other.getByRole('heading', { name: 'second' })).toBeVisible({ timeout: 30_000 });
      await site.getByRole('heading', { name: 'first' }).click();
      await drive(page, id, 'eval', { expression: `(window.got = [], window.onblur = () => { window.onblur = null;
        for (let i = 0; i < 20; i++) setTimeout(() => { window.focus(); document.getElementById('box').focus(); ${readNow}.then((t) => window.got.push(t)); }, i * 20); }, 0)` });
      await other.getByRole('heading', { name: 'second' }).hover();
      await page.waitForTimeout(6000); // longer than a press counts
      await page.mouse.down();
      await page.mouse.up();
      await expect.poll(async () => ((await drive(page, id, 'eval', { expression: 'window.got.length' })) as { value: number }).value).toBe(20);
      expect(await drive(page, id, 'eval', { expression: '(window.onblur = null, [...new Set(window.got)].join())' })).toMatchObject({ value: 'NotAllowedError' });
      await beside.getByTestId('browser-panel-close').click();

      // ---- another site in the same panel starts from nothing ------------------------------------
      await drive(page, id, 'navigate', { url: `${second}/` });
      await expect(site.getByRole('heading', { name: 'second' })).toBeVisible({ timeout: 30_000 });
      await site.locator('#paste').click();
      await expect(out).toHaveText('NotAllowedError');
      await expect(bar).toContainText(second);
      await ctrlV(SECRET);
      await panel.getByTestId('browser-clipboard-close').click();
      await expect(bar).toHaveCount(0);

      // ---- seen and taken back in Settings --------------------------------------------------------
      await openSettings(page);
      const sites = page.getByTestId('settings-clipboard-sites');
      await expect(sites.getByText(first, { exact: true })).toBeVisible({ timeout: 15_000 });
      await expect(sites.getByText(second, { exact: true })).toHaveCount(0);
      await page.getByRole('button', { name: `Remove ${first}` }).click();
      await expect(page.getByText(first, { exact: true })).toHaveCount(0);
      await page.keyboard.press('Escape');
      await expect(page.getByRole('dialog', { name: /Settings/i })).toHaveCount(0);

      await drive(page, id, 'navigate', { url: `${first}/` });
      await expect(site.getByRole('heading', { name: 'first' })).toBeVisible({ timeout: 30_000 });
      await site.locator('#paste').click();
      await expect(out).toHaveText('NotAllowedError');
      await expect(bar).toContainText(first);
      await ctrlV(SECRET);

      expect(logged.filter((line) => line.includes(SECRET))).toEqual([]);
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });
});
