// e2e: linux and windows: which window a framed page is shown in is the browser engine's own word, and the app's differ
/**
 * The bridge in a browser panel's page (BrowserProxy.cs, bridge.js) answers the window that shows the panel, and nobody
 * else. What the page and its user do through it still works: a link and `window.open` to another site open in the panel
 * with the real address in its bar, and a sign-in in a frame or in a window of its own hands its answer back to the page.
 */
import { test, expect, type Page } from '@playwright/test';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { closeAllSessions, textarea } from '../fixtures';
import { drive, openPanel, panelOf } from '../fixtures/browser-panel';

const sitePage = (name: string, other: string) => `<!doctype html><title>${name}</title><h1>${name}</h1>
<a id="link" href="${other}/there?q=1">To the other site</a><button id="open">Open the other site</button>
<button id="signin">Sign in</button><output id="answer"></output><iframe id="frame" src="${other}/signin"></iframe>
<script>
  document.getElementById('open').onclick = () => window.open('${other}/opened');
  document.getElementById('signin').onclick = () => { window.open('').location = '${other}/signin'; };
  addEventListener('message', (e) => { if (e.data && e.data.code) document.getElementById('answer').textContent += e.data.code + ' from ' + e.origin + ';'; });
</script>`;
const signInPage = `<!doctype html><title>Sign in</title><button id="yes">Yes, it is me</button><script>
  document.getElementById('yes').onclick = () => (opener || parent).postMessage({ code: opener ? 'window' : 'frame' }, '*');
</script>`;

test.describe("a browser panel's bridge", () => {
  test.setTimeout(180_000);

  const servers: Server[] = [];
  let first = '';
  let second = '';

  test.beforeAll(async () => {
    const serve = async (body: () => string) => {
      const server = createServer((req, res) => {
        res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
        res.end(req.url === '/signin' ? signInPage : body());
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

  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  });

  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  const shown = async (page: Page, url: string, name: string) => {
    const id = await openPanel(page, url);
    const frame = panelOf(page, id).locator('iframe.page');
    await expect(frame.contentFrame().getByRole('heading', { name })).toBeVisible({ timeout: 30_000 });
    return { id, panel: panelOf(page, id), site: frame.contentFrame(), address: (await frame.getAttribute('src'))! };
  };

  test('answers its window alone', async ({ page }) => {
    const one = await shown(page, `${first}/`, 'first');
    expect(await drive(page, one.id, 'eval', { expression: 'document.title' })).toMatchObject({ value: 'first' });

    const two = await shown(page, `${second}/`, 'second');
    const heard = await drive(page, two.id, 'eval', { expression: `new Promise((resolve) => {
      const heard = [];
      const address = ${JSON.stringify(one.address)};
      addEventListener('message', (e) => { if (e.origin === new URL(address).origin) heard.push(e.data); });
      const frame = document.createElement('iframe');
      frame.onload = () => {
        frame.contentWindow.postMessage({ __bt: 1, id: 1, cmd: 'eval', args: { expression: 'document.title' } }, '*');
        setTimeout(() => resolve(JSON.stringify(heard)), 1500);
      };
      frame.src = address;
      document.body.append(frame);
    })` });
    expect(heard).toMatchObject({ value: '[]' });
  });

  test('carries links, and leaves a sign-in to the page', async ({ page }) => {
    const { panel, site } = await shown(page, `${first}/`, 'first');
    const bar = panel.getByLabel('Address');
    await expect(bar).toHaveValue(`${first}/`);

    await site.frameLocator('#frame').getByRole('button', { name: 'Yes, it is me' }).click();
    await expect(site.locator('#answer')).toHaveText(`frame from ${second};`);
    const [popup] = await Promise.all([page.waitForEvent('popup'), site.getByRole('button', { name: 'Sign in' }).click()]);
    await popup.getByRole('button', { name: 'Yes, it is me' }).click();
    await expect(site.locator('#answer')).toHaveText(`frame from ${second};window from ${second};`);
    await popup.close();

    await site.getByRole('link', { name: 'To the other site' }).click();
    await expect(site.getByRole('heading', { name: 'second' })).toBeVisible({ timeout: 30_000 });
    await expect(bar).toHaveValue(`${second}/there?q=1`);
    await site.getByRole('button', { name: 'Open the other site' }).click();
    await expect(site.getByRole('heading', { name: 'first' })).toBeVisible({ timeout: 30_000 });
    await expect(bar).toHaveValue(`${first}/opened`);
  });
});
