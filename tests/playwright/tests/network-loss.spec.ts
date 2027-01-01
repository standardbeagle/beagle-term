// e2e: linux
/**
 * A navigation that was lost because the computer's network changed is made again once, with a line in the log, and no other failure is
 * (fixtures/network-loss.ts). The first tests give the fixture a page of their own making, because a browser cannot be told to fail with
 * this error. The last one has a real Chromium lose real requests: it runs in a network of its own, where an interface comes and goes.
 */
import { EventEmitter } from 'node:events';
import { execFileSync } from 'node:child_process';
import { chmodSync, existsSync, writeFileSync } from 'node:fs';
import { chromium, test, expect, type BrowserContext, type Page } from '@playwright/test';
import { repeatIn } from '../fixtures/network-loss';
import { testTempDir } from '../fixtures/temp';

const CHANGED = 'net::ERR_NETWORK_CHANGED';
const URL_ = 'https://box.example/';

/** A part of a page that did not come: the page's navigation succeeds without it. */
interface LostPart { part: string; error: string }

/** A context with one page whose navigations end with each of `errors` in turn, and then succeed. */
function scripted(...errors: (string | LostPart)[]) {
  const log: string[] = [];
  const went: string[] = [];
  const context = new EventEmitter();
  let at = 'about:blank';
  const main = { parentFrame: () => null, page: () => page, url: () => at };
  const go = (verb: string) => async (url = '') => {
    went.push(`${verb} ${url}`.trim());
    const error = errors.shift();
    if (typeof error === 'string') throw new Error(`page.${verb}: ${error} at ${URL_}`);
    if (error) events.emit('requestfailed', { resourceType: () => error.part, failure: () => ({ errorText: error.error }), url: () => `${URL_}${error.part}` });
    return null;
  };
  const events = new EventEmitter();
  const page = Object.assign(events, {
    url: () => at, mainFrame: () => main, waitForURL: async () => {}, goto: go('goto'), reload: go('reload')
  }) as unknown as Page;
  repeatIn(context as unknown as BrowserContext, (line) => log.push(line));
  /** A navigation of the page that no test asked for. */
  const lose = (errorText: string, frame: () => unknown = () => main) =>
    context.emit('requestfailed', { isNavigationRequest: () => true, failure: () => ({ errorText }), url: () => URL_, frame });
  /** The page loaded `url`, by a link in it. */
  const loaded = (url: string) => {
    at = url;
    events.emit('framenavigated', main);
  };
  return { page, main, log, went, lose, loaded, show: () => context.emit('page', page) };
}

/** The browser the suite runs in: the headless build, which is the only one a runner has. */
function headlessChromium(): string {
  const full = chromium.executablePath();
  const shell = full.replace(/chromium-(\d+)/, 'chromium_headless_shell-$1').replace(/chrome-(linux[^/]*)\/chrome$/, 'chrome-headless-shell-$1/chrome-headless-shell');
  return existsSync(shell) ? shell : full;
}

const settled = () => new Promise((resolve) => setImmediate(resolve));

test('goto and reload are made again once for a changed network', async () => {
  for (const [verb, call] of [['goto', (p: Page) => p.goto(URL_)], ['reload', (p: Page) => p.reload()]] as const) {
    const once = scripted(CHANGED);
    once.show();
    await call(once.page);
    expect(once.went).toHaveLength(2);
    expect(once.log).toEqual([expect.stringContaining(`page.${verb} ended with ${CHANGED}`)]);

    const twice = scripted(CHANGED, CHANGED);
    twice.show();
    await expect(call(twice.page)).rejects.toThrow(CHANGED);
    expect(twice.went).toHaveLength(2);
    expect(twice.log).toHaveLength(1);
  }
});

test('a page that came without a script or a stylesheet is made again once', async () => {
  for (const part of ['script', 'stylesheet']) {
    for (const [verb, call] of [['goto', (p: Page) => p.goto(URL_)], ['reload', (p: Page) => p.reload()]] as const) {
      const s = scripted({ part, error: CHANGED }, { part, error: CHANGED });
      s.show();
      await call(s.page);
      expect(s.went).toHaveLength(2);
      expect(s.log).toEqual([expect.stringContaining(`page.${verb} came without ${URL_}${part}`)]);
    }
  }
  for (const other of [{ part: 'image', error: CHANGED }, { part: 'fetch', error: CHANGED }, { part: 'script', error: 'net::ERR_ABORTED' }]) {
    const s = scripted(other);
    s.show();
    await s.page.goto(URL_);
    expect([s.went.length, ...s.log]).toEqual([1]);
  }
});

for (const other of ['net::ERR_INTERNET_DISCONNECTED', 'net::ERR_CONNECTION_REFUSED', 'net::ERR_ABORTED', 'Timeout 30000ms exceeded']) {
  test(`nothing is made again for ${other}`, async () => {
    const s = scripted(other, other);
    s.show();
    await expect(s.page.goto(URL_)).rejects.toThrow(other);
    await expect(s.page.reload()).rejects.toThrow(other);
    const tab = scripted();
    tab.show();
    tab.lose(other);
    await settled();
    expect(s.went).toEqual([`goto ${URL_}`, 'reload']);
    expect([...tab.went, ...s.log, ...tab.log]).toEqual([]);
  });
}

test('the first page of a new tab is made again once, also when it was lost before the tab was known', async () => {
  const known = scripted(CHANGED);
  known.show();
  known.lose(CHANGED);
  await settled();
  known.lose(CHANGED);
  await settled();
  expect(known.went).toEqual([`goto ${URL_}`]);
  expect(known.log).toEqual([expect.stringContaining(`a new tab's ${URL_}`), expect.stringContaining('lost again')]);

  const early = scripted();
  let there = false;
  early.lose(CHANGED, () => {
    if (!there) throw new Error('Frame for this navigation request is not available');
    return early.main;
  });
  expect(early.went).toEqual([]);
  there = true;
  early.show();
  await settled();
  expect(early.went).toEqual([`goto ${URL_}`]);
  expect(early.log).toHaveLength(1);
});

test('a page that loaded before is left to the test', async () => {
  const s = scripted();
  s.show();
  s.loaded(URL_);
  s.lose(CHANGED);
  await settled();
  expect([...s.went, ...s.log]).toEqual([]);
});

test('the pages of a worker have it', async ({ page }) => {
  expect(Object.hasOwn(page, 'goto'), 'playwright.config.ts no longer reaches the pages Playwright makes').toBe(true);
});

test('a real Chromium gets its page although an interface came and went', async () => {
  const own = ['-Urn', 'sh', '-c'];
  let can = true;
  try {
    execFileSync('unshare', [...own, 'ip link add bt0 type dummy'], { stdio: 'ignore', timeout: 10_000 });
  } catch {
    can = false;
  }
  test.skip(!can, 'this computer allows no network namespace without root');

  const dir = testTempDir('network-loss');
  const lines: string[] = [];
  const warn = console.warn;
  try {
    // In the browser's network: a web server, and the SOCKS proxy to it. While the file `lose` is there, the next connection is held
    // and an interface comes and goes: Chromium drops what is still connecting, and keeps a request that is already being answered.
    const [server, lose] = [dir.file('server.cjs'), dir.file('lose')];
    writeFileSync(server, `const { execFile } = require('node:child_process');
const { existsSync, rmSync, writeFileSync } = require('node:fs');
const net = require('node:net');
const browser = process.ppid;
setInterval(() => process.ppid === browser || process.exit(), 200);
let parts = 0;
require('node:http').createServer((req, res) => {
  if (req.url === '/part.js') {
    res.writeHead(200, { 'Content-Type': 'text/javascript', Connection: 'close' });
    res.end('document.querySelector("h1").textContent = "with its script"');
    return;
  }
  if (req.url === '/parts') {
    if (!parts++) writeFileSync(${JSON.stringify(lose)}, '');
    res.writeHead(200, { 'Content-Type': 'text/html', Connection: 'close' });
    res.end('<link rel="icon" href="data:,"><h1>without</h1><script src="/part.js"></script>');
    return;
  }
  res.writeHead(200, { 'Content-Type': 'text/html', Connection: 'close' });
  res.end('<link rel="icon" href="data:,"><h1>' + req.url + '</h1><a target="_blank" rel="noopener" href="/tab">open</a>');
}).listen(8080, '127.0.0.1');
net.createServer((phone) => {
  phone.on('error', () => {});
  if (existsSync(${JSON.stringify(lose)})) {
    rmSync(${JSON.stringify(lose)});
    execFile('sh', ['-c', 'ip link add bt0 type dummy && ip addr add 10.9.9.1/24 dev bt0 && ip link set bt0 up && sleep 0.2 && ip link del bt0']);
    return;
  }
  phone.once('data', () => {
    phone.write(Buffer.from([5, 0]));
    phone.once('data', () => {
      const web = net.connect(8080, '127.0.0.1', () => {
        phone.write(Buffer.from([5, 0, 0, 1, 0, 0, 0, 0, 0, 0]));
        phone.pipe(web).pipe(phone);
      });
      web.on('error', () => phone.destroy());
    });
  });
}).listen(1080, '127.0.0.1');
`);
    const browserInItsNetwork = dir.file('chromium.sh');
    writeFileSync(browserInItsNetwork, `#!/bin/sh
exec unshare -Urn sh -c 'ip link set lo up; "$0" "$1" </dev/null >/dev/null 2>&1 3<&- 4>&- & shift; exec "$@"' '${process.execPath}' '${server}' '${headlessChromium()}' "$@"
`);
    chmodSync(browserInItsNetwork, 0o755);
    console.warn = (line: string) => void lines.push(line);
    const browser = await chromium.launch({ executablePath: browserInItsNetwork });
    try {
      const context = await browser.newContext({ baseURL: 'http://box.test', proxy: { server: 'socks5://127.0.0.1:1080' } });
      const page = await context.newPage();
      await expect(async () => { await page.goto('/'); }).toPass({ timeout: 15_000 });
      writeFileSync(lose, '');
      await page.goto('/asked');
      await expect(page.getByRole('heading')).toHaveText('/asked');
      writeFileSync(lose, '');
      const opening = context.waitForEvent('page');
      await page.getByRole('link').click();
      await expect((await opening).getByRole('heading')).toHaveText('/tab', { timeout: 15_000 });
      await page.goto('/parts');
      await expect(page.getByRole('heading')).toHaveText('with its script');
      expect(lines).toEqual([expect.stringContaining('page.goto ended'), expect.stringContaining("a new tab's http://box.test/tab"),
        expect.stringContaining('page.goto came without http://box.test/part.js')]);
    } finally {
      await browser.close();
    }
  } finally {
    console.warn = warn;
    dir.dispose();
  }
});
