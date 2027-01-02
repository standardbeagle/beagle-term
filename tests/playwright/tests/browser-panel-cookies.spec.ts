// e2e: linux and windows: a page's cookies go through the web view's own engine and requests, and the app's differ
/**
 * The browser panel's proxy keeps each site's cookies (SiteCookies.cs) and gives a page document.cookie (cookies.js). A site gets
 * its own in requests, in WebSocket handshakes and in its script, and what a sign-in does with them works. The two sites here
 * are localhost and 127.0.0.1: one computer, and for a browser two hosts.
 */
import { test, expect, type Page } from '@playwright/test';
import { createHash } from 'node:crypto';
import { createServer, type IncomingMessage, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { closeAllSessions, textarea } from '../fixtures';
import { drive, openPanel, panelOf } from '../fixtures/browser-panel';

const html = (title: string, body = '') => `<!doctype html><html><head><title>${title}</title></head><body><h1>${title}</h1>${body}</body></html>`;
const sessionOf = (req: IncomingMessage) => /(?:^|; )sid=(\w+)/.exec(req.headers.cookie ?? '')?.[1];

class Site {
  readonly server: Server;
  /** The Cookie header of every request and handshake there was. */
  readonly seen: string[] = [];
  private readonly held: Array<() => void> = [];

  constructor(readonly name: string, readonly host: string) {
    this.server = createServer((req, res) => {
      const { pathname } = new URL(req.url!, 'http://x');
      this.seen.push(req.headers.cookie ?? '');
      const page = (body: string, headers: Record<string, string | string[]> = {}, status = 200) => {
        res.writeHead(status, { 'content-type': 'text/html; charset=utf-8', ...headers });
        res.end(body);
      };
      const plain = { 'content-type': 'text/plain; charset=utf-8' };
      const signIn = [`sid=${name}; Path=/; HttpOnly`, `token=${name}-token; Path=/; SameSite=Strict`];
      switch (pathname) {
        case '/login': return page('', { 'set-cookie': signIn, location: '/home' }, 302);
        case '/home': return page(html(sessionOf(req) ? `${name}: signed in` : `${name}: signed out`));
        case '/logout':
          return page('', { 'set-cookie': ['sid=; Path=/; Max-Age=0', 'token=; Path=/; Max-Age=0'], location: '/home' }, 302);
        case '/framed': return page(html('with a frame', '<iframe id="in" src="/frame"></iframe>'));
        case '/frame': return page(html('sign in here', '<form method="post" action="/frame-login"><button>Sign in</button></form>'));
        case '/frame-login': return page(html('thank you'), { 'set-cookie': signIn });
        case '/transfer':
          return page(req.method === 'POST' && sessionOf(req) === name && req.headers['x-token'] === `${name}-token` ? 'done' : 'refused', plain);
        case '/sent': return page(req.headers.cookie ?? '', plain);
        case '/held': this.held.push(() => page('')); return;
        default: return page(html(name));
      }
    });
    // A socket that says which cookies its handshake had.
    this.server.on('upgrade', (req, socket) => {
      const sent = req.headers.cookie ?? '';
      this.seen.push(sent);
      const accept = createHash('sha1').update(`${req.headers['sec-websocket-key']}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest('base64');
      socket.on('error', () => {});
      socket.on('data', () => socket.end()); // the page sends nothing but its goodbye
      socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
      socket.write(Buffer.concat([Buffer.from([0x81, Buffer.byteLength(sent)]), Buffer.from(sent)]));
    });
  }

  async start(): Promise<void> { await new Promise<void>((resolve) => this.server.listen(0, '127.0.0.1', resolve)); }
  get url(): string { return `http://${this.host}:${(this.server.address() as AddressInfo).port}`; }
  letGo(): void { for (const answer of this.held.splice(0)) answer(); }
  async stop(): Promise<void> {
    this.letGo();
    await new Promise<void>((resolve) => { this.server.close(() => resolve()); this.server.closeAllConnections(); });
  }
}

test.describe("a browser panel's cookies", () => {
  test.setTimeout(180_000);
  let one: Site;
  let two: Site;

  test.beforeEach(async ({ page }) => {
    // A new port is no new host: the backend still has the last test's cookies, so no test expects an empty store.
    one = new Site('one', 'localhost');
    two = new Site('two', '127.0.0.1');
    await Promise.all([one.start(), two.start()]);
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  });

  test.afterEach(async () => {
    await closeAllSessions().catch(() => {});
    await Promise.all([one.stop(), two.stop()]);
  });

  const shown = async (page: Page, url: string, heading: string) => {
    const id = await openPanel(page, url);
    const site = panelOf(page, id).locator('iframe.page').contentFrame();
    await expect(site.getByRole('heading', { name: heading, exact: true })).toBeVisible({ timeout: 30_000 });
    const run = async (expression: string) => ((await drive(page, id, 'eval', { expression })) as { value: unknown }).value;
    return { id, site, run };
  };
  const pairs = (cookies: unknown) => String(cookies).split('; ').filter((c) => /^(mine|sid|token)=/.test(c)).sort();
  const handshake = `new Promise((resolve, reject) => {
    const socket = new WebSocket(location.origin.replace('http', 'ws') + '/socket');
    socket.onmessage = (e) => { resolve(e.data); socket.close(); };
    socket.onerror = () => reject(new Error('no socket'));
  })`;
  const sent = "fetch('/sent').then((r) => r.text())";

  test('are its own, in requests, in sockets and in its script', async ({ page }) => {
    const first = await shown(page, `${one.url}/login`, 'one: signed in');
    await first.run("document.cookie = 'mine=one; path=/'");
    const second = await shown(page, `${two.url}/login`, 'two: signed in');
    await second.run("document.cookie = 'mine=two; path=/'");

    for (const [name, { run }] of [['one', first], ['two', second]] as const) {
      const script = [`mine=${name}`, `token=${name}-token`];
      const all = [`mine=${name}`, `sid=${name}`, `token=${name}-token`];
      expect(pairs(await run('document.cookie'))).toEqual(script);
      expect(pairs(await run(sent))).toEqual(all);
      expect(pairs(await run(handshake))).toEqual(all);
    }
    expect(one.seen.filter((c) => c.includes('two'))).toEqual([]);
    expect(two.seen.filter((c) => c.includes('one'))).toEqual([]);

    // Another panel on the same site is signed in with it. A third one may be behind the others.
    const third = panelOf(page, await openPanel(page, `${one.url}/home`)).locator('iframe.page').contentFrame();
    await expect(third.getByText('one: signed in', { exact: true })).toBeAttached({ timeout: 30_000 });
  });

  test('carry a sign-in, its token and a sign-out', async ({ page }) => {
    const { run, site } = await shown(page, `${one.url}/login`, 'one: signed in');
    expect(await run("fetch('/transfer', { method: 'POST', headers: { 'x-token': /token=([^;]+)/.exec(document.cookie)[1] } }).then((r) => r.text())")).toBe('done');

    await run("setTimeout(() => { location.href = '/logout'; }, 0), 0");
    await expect(site.getByRole('heading', { name: 'one: signed out' })).toBeVisible({ timeout: 30_000 });
    expect(await run('document.cookie')).not.toContain('token');
    expect(await run(sent)).not.toContain('sid');
  });

  test('carry a sign-in in a frame of the page', async ({ page }) => {
    await shown(page, `${one.url}/logout`, 'one: signed out');
    const { run, site } = await shown(page, `${one.url}/framed`, 'with a frame');
    const frame = site.frameLocator('#in');
    await frame.getByRole('button', { name: 'Sign in' }).click();
    await expect(frame.getByRole('heading', { name: 'thank you' })).toBeVisible({ timeout: 30_000 });
    expect(await run('document.cookie')).toContain('token=one-token');
    expect(await run(sent)).toContain('sid=one');
  });

  test('answer a script at once, wherever it runs', async ({ page }) => {
    const { run } = await shown(page, `${one.url}/login`, 'one: signed in');
    expect(await run("document.cookie = 'now=1; path=/', document.cookie")).toContain('now=1');
    expect(await run("document.cookie = 'now=; path=/; max-age=0', document.cookie")).not.toContain('now');
    expect(await run("document.cookie = 'sid=taken; path=/', document.cookie")).not.toContain('sid');
    expect(await run("'cookieStore' in window")).toBe(false);

    // A frame the page's script makes: reached into at once, and with a script of its own.
    expect(await run(`(() => {
      const frame = document.body.appendChild(document.createElement('iframe'));
      frame.contentDocument.cookie = 'blank=1; path=/';
      return frame.contentDocument.cookie === document.cookie && document.cookie;
    })()`)).toContain('blank=1');
    expect(await run(`new Promise((resolve) => {
      addEventListener('message', (e) => { if (e.data.read !== undefined) resolve(e.data.read); });
      const frame = document.createElement('iframe');
      frame.srcdoc = "<script>document.cookie = 'srcdoc=1; path=/'; parent.postMessage({ read: document.cookie }, '*')</" + "script>";
      document.body.append(frame);
    })`)).toMatch(/blank=1.*srcdoc=1/);

    // More requests that hang than the browser opens connections to one host do not hold it up.
    expect(await run(`Array.from({ length: 8 }, () => { fetch('/held').catch(() => {}); }),
      new Promise((r) => setTimeout(r, 300)).then(() => document.cookie)`)).toContain('token');
    one.letGo();
    // A page that is being left still gets its last word out.
    await run("addEventListener('pagehide', () => { document.cookie = 'left=1; path=/'; }), setTimeout(() => { location.href = '/home'; }, 0), 0");
    await expect.poll(() => run(sent).catch(() => ''), { timeout: 30_000 }).toContain('left=1');
  });
});
