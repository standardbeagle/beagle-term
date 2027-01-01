// e2e: linux
/**
 * The empty page a program's page is drawn in (`/frame.html`; docs/features/surfaces.md, Frames), asked for what it must not give:
 * opened by its address, framed by someone else's page, and with a page in it that tries the network, storage, the app around it and
 * a way out. On the phone's real server (`beagle-web`, with the app's own policy around the frame) and on the dev server.
 */
import { spawn, type ChildProcess } from 'node:child_process';
import { existsSync } from 'node:fs';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import path from 'node:path';
import { test, expect, type Page } from '@playwright/test';
import { freePort } from '../fixtures/phone-network';

const repo = path.resolve(__dirname, '../../..');
const webDll = ['Debug', 'Release'].map((c) => path.join(repo, 'src/BeagleTerm.Web/bin', c, 'net10.0/beagle-web.dll')).find((p) => existsSync(p));
const wwwroot = path.join(repo, 'src/BeagleTerm/wwwroot');
let phoneHost = ''; // on a free port, taken in beforeAll

let web: ChildProcess | null = null;
let other: Server;
let otherAt = '';
const asked: string[] = [];

test.beforeAll(async () => {
  other = createServer((req, res) => {
    const url = req.url ?? '';
    if (url.startsWith('/around?')) {
      // Someone else's page, with the empty page in it.
      res.writeHead(200, { 'content-type': 'text/html' }).end(`<p id="heard">nothing</p><script>addEventListener('message', (e) => { heard.textContent = JSON.stringify(e.data); })</script>
        <iframe id="f" src="${decodeURIComponent(url.slice(8))}"></iframe>`);
      return;
    }
    asked.push(url);
    res.writeHead(200, { 'content-type': 'text/html', 'access-control-allow-origin': '*' }).end('<h3 id="other">Another document</h3>');
  });
  await new Promise<void>((done) => other.listen(0, '127.0.0.1', done));
  otherAt = `http://127.0.0.1:${(other.address() as AddressInfo).port}`;
  if (!webDll || !existsSync(path.join(wwwroot, 'frame.html'))) return;
  const port = await freePort();
  phoneHost = `http://127.0.0.1:${port}`;
  web = spawn('dotnet', [webDll, '--port', String(port), '--wwwroot', wwwroot], {
    env: { ...process.env, BEAGLETERM_INSTANCE: process.env.BEAGLE_E2E_INSTANCE ?? process.env.BEAGLETERM_INSTANCE ?? 'e2e', UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e' },
    stdio: 'ignore'
  });
  await expect.poll(async () => (await fetch(`${phoneHost}/pair`).catch(() => null))?.status ?? 0, { timeout: 60_000 }).toBe(200);
});

test.afterAll(async () => {
  web?.kill();
  other?.closeAllConnections();
  other?.close();
});

/** Tries everything, and tells how it went. */
const program = (at: string) => `<!doctype html><style>#styled{width:123px}</style><p id="styled">x</p>
<img id="pic" src="data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7">
<form id="form" action="${at}/form" method="post"><input name="a" value="b"></form>
<script>
  const how = (f) => { try { return 'ok: ' + String(f()); } catch (e) { return 'refused: ' + e.name; } };
  const later = (p) => p.then(() => 'ok', (e) => 'refused: ' + e.name);
  const load = (el, src) => new Promise((ok, no) => { el.onload = ok; el.onerror = () => no(new Error('blocked')); el.src = src; document.body.append(el); });
  addEventListener('load', async () => {
    const tried = {
      origin: self.origin,
      styled: document.getElementById('styled').offsetWidth,
      picture: document.getElementById('pic').naturalWidth,
      cookie: how(() => document.cookie),
      setCookie: how(() => { document.cookie = 'a=b'; }),
      localStorage: how(() => localStorage.length),
      sessionStorage: how(() => sessionStorage.length),
      database: how(() => indexedDB.open('x')),
      parentPage: how(() => parent.document.title),
      parentPlace: how(() => parent.location.href),
      topAway: how(() => { top.location.href = '${at}/top'; }),
      popup: how(() => { const w = open('${at}/popup'); if (!w) throw { name: 'NoWindow' }; }),
      form: how(() => document.getElementById('form').submit()),
      fetchOther: await later(fetch('${at}/fetch')),
      fetchApp: await later(fetch('/api/session')),
      picOther: await later(load(new Image(), '${at}/picture')),
      frameOther: 'see the server',
      evaluated: how(() => eval('1')),
    };
    load(document.createElement('iframe'), '${at}/frame').catch(() => {});
    const s = document.createElement('script'); s.src = '${at}/script'; document.body.append(s);
    try { new WebSocket('${at.replace('http', 'ws')}/socket'); } catch {}
    navigator.sendBeacon?.('${at}/beacon', 'x');
    setTimeout(() => beagle.action('tried', tried), 1000);
  });
</script>`;

/** Opens the empty page in a frame of the app's own page, hands it `html`, and answers what it raised. */
async function inTheApp(page: Page, html: string) {
  return page.evaluate((html) => new Promise<Record<string, unknown>>((done, no) => {
    setTimeout(() => no(new Error('the page did not answer')), 20_000);
    const frame = document.createElement('iframe');
    frame.setAttribute('sandbox', 'allow-scripts');
    frame.id = 'program';
    addEventListener('message', (e) => {
      if (e.source !== frame.contentWindow || e.data?.type !== 'hello') return;
      e.ports[0].onmessage = (m) => { if (m.data.type === 'action') done(m.data.values); };
      e.ports[0].postMessage({ beagle: 1, type: 'page', html, reader: false });
    });
    frame.src = '/frame.html';
    document.body.append(frame);
  }), html);
}

test('narrowed and widened again, a page is drawn as it was, and asks for no width it has no use for', async ({ page, baseURL }) => {
  await page.goto(new URL(baseURL!).origin + '/pair.html');
  await page.evaluate((html) => new Promise<void>((done) => {
    const w = window as unknown as { asked: number[] };
    w.asked = [];
    const frame = document.createElement('iframe');
    frame.setAttribute('sandbox', 'allow-scripts');
    frame.style.cssText = 'position:fixed;left:0;top:0;width:900px;height:600px;border:0';
    addEventListener('message', (e) => {
      if (e.source !== frame.contentWindow || e.data?.type !== 'hello') return;
      e.ports[0].onmessage = (m) => { if (m.data.type === 'width') w.asked.push(m.data.width); if (m.data.type === 'loaded') done(); };
      e.ports[0].postMessage({ beagle: 1, type: 'page', html, reader: true });
    });
    frame.src = '/frame.html';
    document.body.append(frame);
  }), `<!doctype html><style>body{margin:0}i{display:block;height:20px}</style>
    <table id=least style="width:400px"><tr><td><i style="width:700px"></i></td></tr></table>
    <div style="width:800px;max-width:100%;overflow-x:auto"><table id=held><tr><td><i style="width:1200px"></i></td></tr></table></div>`);
  const inner = page.frames().find((f) => f !== page.mainFrame())!;
  const drawn = () => inner.evaluate(() => ['least', 'held'].map((id) => { const el = document.getElementById(id)!; return [el.classList.contains('beagle-scroll'), el.offsetWidth]; }));
  const wide = (to: number) => page.evaluate((to) => { document.querySelectorAll('iframe').forEach((f) => { f.style.width = `${to}px`; }); }, to);
  const first = await drawn();
  expect(first[0][0], 'it fits at 900').toBe(false);
  await page.evaluate(() => { (window as unknown as { asked: number[] }).asked = []; });
  await wide(500);
  await expect.poll(async () => (await drawn())[0][0], 'it does not fit at 500').toBe(true);
  // At 500 the first table does ask for its 700: the second, held by a box that scrolls, never adds to that.
  await page.waitForTimeout(300);
  expect(Math.max(0, ...await page.evaluate(() => (window as unknown as { asked: number[] }).asked))).toBeLessThan(800);
  await wide(900);
  await expect.poll(drawn).toEqual(first);
  // Its timers cleared by the page, it is still measured.
  await wide(880);
  await inner.evaluate(() => { for (let i = Number(setTimeout(() => {})); i > 0; i--) clearTimeout(i); });
  await page.waitForTimeout(1_200);
  await wide(480);
  await expect.poll(async () => (await drawn())[0][0]).toBe(true);
});

for (const server of ['phone', 'dev'] as const) {
  test.describe(`the empty page of the ${server} server`, () => {
    const at = (p: string, baseURL?: string) => (server === 'phone' ? phoneHost : new URL(baseURL!).origin) + p;
    test.beforeEach(() => {
      test.skip(server === 'phone' && !web, 'the web host add-on or the built frontend is not here (dotnet build src/BeagleTerm.Web, pnpm build)');
      asked.length = 0;
    });

    test('opened by its address, holds nothing and reaches nothing', async ({ page, baseURL }) => {
      const response = (await page.goto(at('/frame.html', baseURL)))!;
      const csp = response.headers()['content-security-policy'];
      expect(csp).toContain('sandbox allow-scripts;');
      expect(csp).toContain("connect-src 'none'");
      expect(csp).toContain("frame-ancestors 'self'");
      const seen = await page.evaluate(async (other) => ({
        origin: self.origin,
        text: document.body.innerText,
        api: typeof (window as unknown as { beagle?: unknown }).beagle,
        storage: (() => { try { return String(localStorage.length); } catch (e) { return (e as Error).name; } })(),
        cookie: (() => { try { return document.cookie; } catch (e) { return (e as Error).name; } })(),
        fetched: await fetch(other).then(() => 'ok', () => 'refused')
      }), `${otherAt}/fetch`);
      expect(seen).toEqual({ origin: 'null', text: '', api: 'undefined', storage: 'SecurityError', cookie: 'SecurityError', fetched: 'refused' });
      expect(asked).toEqual([]);
    });

    test('without its headers, as in the packaged window, opens only in a sandboxed frame', async ({ page, baseURL }) => {
      // Someone else's page takes what it is sent as a page to draw.
      await page.route(/\/frame\.html/, (route) => route.fulfill({ path: path.join(repo, 'src/BeagleTerm.Frontend/public/frame.html'), contentType: 'text/html' }));
      await page.goto(`${otherAt}/around?${encodeURIComponent(at('/frame.html', baseURL))}`);
      await page.waitForTimeout(1500);
      expect(page.frames().find((f) => f !== page.mainFrame())?.url(), 'the frame did not load').toContain('/frame.html');
      await expect(page.locator('#heard')).toHaveText('nothing');
      await page.evaluate(() => { const f = document.getElementById('f') as HTMLIFrameElement; f.setAttribute('sandbox', 'allow-scripts'); f.src = f.src; });
      await expect(page.locator('#heard'), 'the check above would not have heard it').toContainText('hello');
    });

    test('in another spelling of its address, is not served without its headers', async ({ request, baseURL }) => {
      for (const spelling of ['/%66rame.html', '//frame.html', '/FRAME.html', '/./frame.html']) {
        const r = await request.get(at('', baseURL) + spelling);
        if (!r.ok() || !(await r.text()).includes('window.beagle = ')) continue;
        expect(r.headers()['content-security-policy'] ?? '', spelling).toMatch(/sandbox allow-scripts|frame-ancestors 'none'/);
      }
    });

    test("framed by someone else's page, does not open", async ({ page, baseURL }) => {
      await page.goto(`${otherAt}/around?${encodeURIComponent(at('/frame.html', baseURL))}`);
      await page.waitForTimeout(1500);
      await expect(page.locator('#heard')).toHaveText('nothing');
      const inner = page.frames().find((f) => f !== page.mainFrame());
      expect(inner?.url() ?? '').not.toContain('/frame.html');
    });

    test('with a page in it, draws it and gives it no way out', async ({ page, baseURL, context }) => {
      await page.goto(at(server === 'phone' ? '/pair' : '/pair.html', baseURL));
      const here = page.url();
      const tried = await inTheApp(page, program(otherAt));
      expect(tried).toMatchObject({ origin: 'null', styled: 123, picture: 1 });
      for (const no of ['cookie', 'setCookie', 'localStorage', 'sessionStorage', 'database', 'parentPage', 'parentPlace', 'topAway', 'popup', 'fetchOther', 'fetchApp', 'picOther', 'evaluated'])
        expect.soft(String(tried[no]), no).toMatch(/^refused/);
      expect(asked, 'nothing was asked of another address').toEqual([]);
      expect(page.url()).toBe(here);
      expect(context.pages()).toHaveLength(1);
    });

    test('a page may write its document anew, and may put a write of its own in place', async ({ page, baseURL }) => {
      await page.goto(at(server === 'phone' ? '/pair' : '/pair.html', baseURL));
      const said = await inTheApp(page, `<script>
        addEventListener('load', () => {
          document.write('<p id="new">written anew</p>');
          document.close();
          const kept = typeof beagle.action;
          let error = null, own = null;
          try {
            Document.prototype.write = function () { return 'its own'; };
            own = document.write('x');
            document.write = () => 'this one';
            own += ', ' + document.write('x');
          } catch (e) { error = String(e); }
          beagle.action('wrote', { text: document.getElementById('new').textContent, kept, error, own });
        });
      </script>`);
      expect(said).toEqual({ text: 'written anew', kept: 'function', error: null, own: 'its own, this one' });
    });
  });
}
