// e2e: linux
/**
 * A dev server's page on a paired phone (docs/design/web-client/DESIGN.md, "Localhost pages"), with the real parts: the web host's two
 * addresses, a phone that reaches those and nothing else (fixtures/phone-network.ts), and Vite started in a terminal.
 *
 *  - The link Vite prints opens on the phone in a tab of its own, and a changed file shows without a reload.
 *  - Vite is told localhost, gets its own page's cookies and never the app's or the relay's.
 *  - The page cannot call the app, take over its sign-in, or lock the phone out by filling the cookies.
 *  - Close, and Full terminal taken away at the computer, end the page.
 *
 * Next.js is no dependency here: with BEAGLE_E2E_NEXT_APP (a directory of its own with next, react and react-dom installed) its page
 * is opened and changed too.
 */
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { devices, type Browser, type BrowserContext, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { testTempDir, type TestTempDir } from '../fixtures/temp';
import { freePort, phoneNetwork, type PhoneNetwork } from '../fixtures/phone-network';
import { openSettings, resetAppState, runCommand } from '../fixtures';

const repo = path.resolve(__dirname, '../../..');
const webDll = ['Debug', 'Release']
  .map((c) => path.join(repo, 'src/BeagleTerm.Web/bin', c, 'net10.0/beagle-web.dll'))
  .find((p) => existsSync(p));
const wwwroot = path.join(repo, 'src/BeagleTerm/wwwroot');
const vite = path.join(repo, 'src/BeagleTerm.Frontend/node_modules/vite/bin/vite.js');
const nextApp = process.env.BEAGLE_E2E_NEXT_APP;

const SIGN_IN = '__Host-bt_session';
const PAGE = '__Host-bt_page';

let network: PhoneNetwork;
let files: TestTempDir;

test.describe.configure({ mode: 'serial' });

test.beforeAll(async () => {
  test.setTimeout(90_000);
  test.skip(!webDll, 'the web host add-on is not built (dotnet build src/BeagleTerm.Web)');
  test.skip(!existsSync(path.join(wwwroot, 'pair.html')), 'the frontend is not built into src/BeagleTerm/wwwroot (pnpm build)');
  files = testTempDir('phone-pages');
  network = await phoneNetwork(webDll!, wwwroot, files);
});

test.afterAll(async () => {
  await network?.close();
  files?.dispose();
});

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const device = (desktop: Page) => desktop.getByTestId('remote-device').filter({ hasText: 'iPhone' });

/** Pairs a phone that has Full terminal. The computer's window stays on Settings > Remote access. */
async function pairedPhone(desktop: Page, browser: Browser): Promise<{ context: BrowserContext; phone: Page }> {
  await openSettings(desktop);
  await desktop.getByRole('button', { name: /Remote access/ }).click();
  await expect(desktop.getByTestId('remote-status')).toContainText('Running', { timeout: 15_000 });
  await desktop.getByTestId('remote-pair-code').click();
  const code = /#c=([0-9a-z]{26})$/.exec((await desktop.getByTestId('remote-pair-url').textContent())!.trim())?.[1];
  expect(code).toBeTruthy();
  const context = await browser.newContext({ ...devices['iPhone 13'], proxy: { server: network.proxy }, ignoreHTTPSErrors: true });
  const phone = await context.newPage();
  await phone.goto(`${network.app}/pair#c=${code}`);
  await phone.locator('#pair-go').click();
  await desktop.getByTestId('web-device-allow').click({ timeout: 15_000 });
  await expect.poll(() => phone.url(), { timeout: 15_000 }).toBe(`${network.app}/m/`);
  await connected(phone);
  await device(desktop).getByTestId('remote-full-terminal').check();
  return { context, phone };
}

const connected = (phone: Page) => expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 60_000 });

const signedIn = (phone: Page) => phone.evaluate(async () => (await fetch('/api/session')).status);

/** Taps the link to `port` that the newest terminal shows, and opens it on the phone. */
async function openOnPhone(phone: Page, port: number, picture?: string): Promise<Page> {
  await phone.getByTestId('mobile-tab-terminals').tap();
  await phone.getByTestId('mobile-terminal-card').filter({ hasText: /node/i }).first().tap();
  const link = phone.getByTestId('watch-screen').locator(`[data-testid="watch-link"][data-href^="http://localhost:${port}"]`).first();
  await expect(link).toBeVisible({ timeout: 60_000 });
  await link.tap();
  const open = phone.getByTestId('link-sheet-phone');
  await expect(open).toBeVisible({ timeout: 15_000 });
  if (picture) await phone.screenshot({ path: picture });
  const opening = phone.context().waitForEvent('page');
  await open.tap();
  return opening;
}

test('a Vite page opens on the phone, reloads itself, and stays apart from the app', async ({ localPage: desktop, browser }, testInfo) => {
  test.setTimeout(300_000);
  const port = await freePort();
  const root = files.file('vite');
  const asked = files.file('asked.jsonl');
  mkdirSync(root);
  writeFileSync(asked, '');
  writeFileSync(path.join(root, 'index.html'), `<!doctype html><meta name="viewport" content="width=device-width"><title>Shop</title>
<body style="font:20px system-ui;margin:2rem"><h1>My shop</h1><p id="message"></p><script type="module" src="/main.js"></script>`);
  writeFileSync(path.join(root, 'message.js'), `export const message = 'first';\n`);
  writeFileSync(path.join(root, 'main.js'), `import { message } from './message.js';
const show = (m) => { document.getElementById('message').textContent = m; };
show(message);
import.meta.hot.accept('./message.js', (now) => show(now.message));
`);
  // What the dev server is told, by every request and every live connection.
  writeFileSync(path.join(root, 'vite.config.mjs'), `import { appendFileSync } from 'node:fs';
const note = (kind, req) => appendFileSync(${JSON.stringify(asked)},
  JSON.stringify({ kind, url: req.url, host: req.headers.host, origin: req.headers.origin, cookie: req.headers.cookie ?? '' }) + '\\n');
export default { clearScreen: false, plugins: [{ name: 'note', configureServer(server) {
  server.httpServer.on('upgrade', (req) => note('socket', req));
  server.middlewares.use((req, _, next) => { note('request', req); next(); });
} }] };
`);
  await runCommand(desktop, `/x node ${vite} ${root} --port ${port} --strictPort`);
  const { context, phone } = await pairedPhone(desktop, browser);
  try {
    const page = await openOnPhone(phone, port, testInfo.outputPath('phone-link-sheet.png'));
    await expect(page.locator('#message')).toHaveText('first', { timeout: 60_000 });
    // The ticket is gone from the address.
    expect(page.url()).toBe(`${network.pages}/`);
    await expect(phone.getByTestId('phone-page-name')).toContainText(`localhost:${port} on `);
    await phone.screenshot({ path: testInfo.outputPath('phone-page-line.png') });

    // Hot reload: the text changes and the page is still the one that was loaded.
    await page.evaluate(() => { (window as any).stillHere = true; document.cookie = 'theirs=1; Path=/'; });
    writeFileSync(path.join(root, 'message.js'), `export const message = 'second';\n`);
    await expect(page.locator('#message')).toHaveText('second', { timeout: 30_000 });
    expect(await page.evaluate(() => (window as any).stillHere)).toBe(true);
    await page.screenshot({ path: testInfo.outputPath('phone-page.png') });
    await page.reload();
    await expect(page.locator('#message')).toHaveText('second');

    // Both cookies reach the relay (one name, two ports); the dev server got its own and neither of them.
    expect((await context.cookies(network.pages)).map((c) => c.name).sort()).toEqual([PAGE, SIGN_IN, 'theirs']);
    const told = readFileSync(asked, 'utf8').trim().split('\n').map((l) => JSON.parse(l) as { kind: string; host: string; origin?: string; cookie: string });
    expect(told.filter((t) => t.kind === 'socket').length).toBeGreaterThan(0);
    expect(told.filter((t) => t.cookie.includes('theirs=1')).length).toBeGreaterThan(0);
    expect(told.filter((t) => /bt_(session|page)/i.test(t.cookie))).toEqual([]);
    expect([...new Set(told.map((t) => t.host))]).toEqual([`localhost:${port}`]);
    expect([...new Set(told.map((t) => t.origin).filter(Boolean))]).toEqual([`http://localhost:${port}`]);

    // On the phone localhost is the phone.
    const lost = await context.newPage();
    expect((await lost.goto(`http://localhost:${port}/`))!.status()).toBe(502);
    await lost.close();

    // The page asks the app, with the sign-in the browser sends along: nothing is answered, and nothing done.
    const id = await phone.evaluate(async () => (await (await fetch('/api/pages')).json()).page.id as string);
    const answers = await page.evaluate(async ({ app, id }) => {
      const refused = (p: Promise<unknown>) => p.then(() => 'answered', () => 'refused');
      const socket = new Promise<string>((resolve) => {
        const ws = new WebSocket(`${app.replace('https', 'wss')}/ws`);
        ws.onopen = () => resolve('open');
        ws.onerror = () => resolve('refused');
      });
      const read = await refused(fetch(`${app}/api/session`, { credentials: 'include' }));
      await fetch(`${app}/api/pages/close`, { method: 'POST', mode: 'no-cors', credentials: 'include', body: JSON.stringify({ id }) }).catch(() => {});
      return { read, socket: await socket };
    }, { app: network.app, id });
    expect(answers).toEqual({ read: 'refused', socket: 'refused' });
    expect(await phone.evaluate(async () => (await (await fetch('/api/pages')).json()).page?.id)).toBe(id);

    // A script cannot replace the sign-in, whatever the spelling or path.
    await page.evaluate((name) => {
      for (const n of [name, name.toLowerCase(), name.toUpperCase()])
        for (const p of ['/', '/m/', '/api/']) document.cookie = `${n}=planted; Path=${p}; Secure`;
    }, SIGN_IN);
    expect(await signedIn(phone)).toBe(200);

    // Nor plant one while the phone has none: it signs in with its key.
    await context.clearCookies({ name: SIGN_IN });
    await page.evaluate((name) => { document.cookie = `${name}=planted; Path=/; Secure`; }, SIGN_IN);
    await phone.reload();
    await connected(phone);
    expect(await signedIn(phone)).toBe(200);

    // More cookies than any server takes: both addresses throw them away, and the phone is back without a press.
    // The app's own answer is what counts: any request of the phone can be the one that has them thrown away.
    const thrownAway: string[] = [];
    context.on('response', (r) => { if (r.status() === 431 && r.url().startsWith(network.app)) thrownAway.push(r.url()); });
    // A browser stores what a script writes a moment later; reading them back waits for the last one.
    await page.evaluate(() => { for (let i = 0; i < 200; i++) document.cookie = `fill${i}=${'x'.repeat(4000)}; Path=/`; return document.cookie.length; });
    await phone.reload();
    await connected(phone);
    expect(await signedIn(phone)).toBe(200);
    expect(thrownAway.length).toBeGreaterThan(0);
    expect((await context.cookies(network.app)).filter((c) => c.name.startsWith('fill'))).toEqual([]);
    // The page's own cookie went too.
    await page.goto(`${network.pages}/`);
    await expect(page.getByRole('heading')).toHaveText('This page is closed');
    await page.close();

    // Close, on the phone.
    const again = await openOnPhone(phone, port);
    await expect(again.locator('#message')).toHaveText('second', { timeout: 30_000 });
    await phone.getByTestId('phone-page-close').tap();
    await expect(phone.getByTestId('phone-page')).toHaveCount(0);
    await again.reload();
    await expect(again.getByRole('heading')).toHaveText('This page is closed');
    await expect(again.locator('body')).toContainText(`localhost:${port}`);
    await again.screenshot({ path: testInfo.outputPath('phone-page-closed.png') });
    await again.close();

    // Full terminal taken away at the computer.
    await phone.reload();
    await connected(phone);
    const last = await openOnPhone(phone, port);
    await expect(last.locator('#message')).toHaveText('second', { timeout: 30_000 });
    await desktop.screenshot({ path: testInfo.outputPath('settings-remote-access.png') });
    await device(desktop).getByTestId('remote-full-terminal').uncheck();
    await expect(async () => {
      await last.reload();
      await expect(last.getByRole('heading')).toHaveText('This page is closed', { timeout: 1_000 });
    }).toPass({ timeout: 15_000 });
  } finally {
    await context.close();
    await device(desktop).getByTestId('remote-revoke').click();
    await desktop.getByRole('button', { name: 'Close settings' }).click();
  }
});

if (nextApp) {
  test('a Next.js page opens on the phone and reloads itself', async ({ localPage: desktop, browser }) => {
    test.setTimeout(300_000);
    const port = await freePort();
    mkdirSync(path.join(nextApp, 'app'), { recursive: true });
    const write = (message: string) => writeFileSync(path.join(nextApp, 'app/message.js'), `export const message = '${message}';\n`);
    write('first');
    writeFileSync(path.join(nextApp, 'app/layout.js'), `export default function Layout({ children }) { return <html lang="en"><body>{children}</body></html>; }\n`);
    // The count is kept through a hot reload and lost by a full one.
    writeFileSync(path.join(nextApp, 'app/page.js'), `'use client';
import { useState } from 'react';
import { message } from './message';
export default function Page() {
  const [n, more] = useState(0);
  return <main><p id="message">{message}</p><button onClick={() => more(n + 1)}>{n}</button></main>;
}
`);
    await runCommand(desktop, `/x node ${path.join(nextApp, 'node_modules/next/dist/bin/next')} dev ${nextApp} -p ${port}`);
    const { context, phone } = await pairedPhone(desktop, browser);
    try {
      const page = await openOnPhone(phone, port);
      await expect(page.locator('#message')).toHaveText('first', { timeout: 120_000 });
      await expect(async () => {
        await page.getByRole('button').first().tap();
        await expect(page.getByRole('button').first()).not.toHaveText('0', { timeout: 1_000 });
      }).toPass({ timeout: 60_000 });
      const count = await page.getByRole('button').first().textContent();
      write('second');
      await expect(page.locator('#message')).toHaveText('second', { timeout: 60_000 });
      await expect(page.getByRole('button').first()).toHaveText(count!);
    } finally {
      await context.close();
      await device(desktop).getByTestId('remote-revoke').click();
      await desktop.getByRole('button', { name: 'Close settings' }).click();
    }
  });
}
