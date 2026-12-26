// e2e: linux
/**
 * W3 pairing end to end (docs/design/web-client/W3-contract.md): the desktop window shows a pairing code, an
 * iPhone-13 context opens it, the desktop's card shows the same fingerprint and is allowed, the phone signs in
 * with its device key and opens the socket — and Revoke in Settings cuts that socket off with 4403.
 *
 * The web host is the optional add-on, so this spec starts it itself (the e2e instance's `beagle-web`, on
 * loopback, sharing the backend's database and daemon) and skips, saying why, when the add-on or the built
 * pair page is not there. Tailscale is not involved: the pairing URL is the loopback one with no tailnet and the
 * tailnet name on a machine on one, and the phone opens its code on loopback either way.
 */
import { spawn, type ChildProcess } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { closeSync, createReadStream, existsSync, ftruncateSync, openSync, writeFileSync, writeSync } from 'node:fs';
import http from 'node:http';
import net, { type AddressInfo } from 'node:net';
import path from 'node:path';
import { devices, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { testTempDir } from '../fixtures/temp';
import { openSettings, runCommand } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';

const repo = path.resolve(__dirname, '../../..');
const webDll = ['Debug', 'Release']
  .map((c) => path.join(repo, 'src/BeagleTerm.Web/bin', c, 'net10.0/beagle-web.dll'))
  .find((p) => existsSync(p));
const wwwroot = path.join(repo, 'src/BeagleTerm/wwwroot');
const port = 5390 + Math.floor(Math.random() * 400);
const origin = `http://127.0.0.1:${port}`;

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

let web: ChildProcess | null = null;

test.describe.configure({ mode: 'serial' });

test.beforeAll(async () => {
  test.skip(!webDll, 'the web host add-on is not built (dotnet build src/BeagleTerm.Web)');
  test.skip(!existsSync(path.join(wwwroot, 'pair.html')), 'the frontend is not built into src/BeagleTerm/wwwroot (pnpm build)');
  web = spawn('dotnet', [webDll!, '--port', String(port), '--wwwroot', wwwroot], {
    // The backend's own instance AND its UID, which SocketPathBuilder names the runtime directory by: web.sock
    // lives there, and a web host bound under this runner's UID was found (web.json is not under it) but never
    // reached, so Settings could make no pairing code. Same default as the other specs that talk to the daemon.
    env: {
      ...process.env,
      BEAGLETERM_INSTANCE: process.env.BEAGLE_E2E_INSTANCE ?? process.env.BEAGLETERM_INSTANCE ?? 'e2e',
      UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e',
    },
    stdio: 'ignore'
  });
  await expect
    .poll(async () => (await fetch(`${origin}/pair`).catch(() => null))?.status ?? 0, { timeout: 30_000 })
    .toBe(200);
});

test.afterAll(async () => {
  web?.kill();
  web = null;
});

/**
 * The phone's network: an HTTP proxy that cuts the connection of the first file it carries after `cutAfter` bytes. The
 * page's own address stays the web host's, so cookies and the host's origin rules are the real ones. Nothing else on the
 * computer is reachable through it: what the page needs from another port of 127.0.0.1 a real phone never gets.
 */
async function flakyNetwork(cutAfter: number) {
  const files: { range?: string; ifRange?: string; status?: number; contentRange?: string }[] = [];
  const server = http.createServer((req, res) => {
    const to = new URL(req.url!);
    if (to.port !== String(port)) return void res.destroy();
    const file = to.pathname.startsWith('/api/files/download/file/') ? {} as (typeof files)[number] : null;
    if (file) {
      file.range = req.headers.range;
      file.ifRange = req.headers['if-range'] as string | undefined;
      files.push(file);
    }
    const cut = file && files.length === 1;
    const up = http.request({ host: to.hostname, port: to.port, method: req.method, path: to.pathname + to.search, headers: req.headers }, (from) => {
      if (file) {
        file.status = from.statusCode;
        file.contentRange = from.headers['content-range'];
      }
      res.writeHead(from.statusCode!, from.rawHeaders);
      let passed = 0;
      from.on('data', (chunk: Buffer) => {
        passed += chunk.length;
        if (cut && passed > cutAfter) {
          up.destroy();
          res.destroy();
        }
      });
      from.on('error', () => res.destroy());
      from.pipe(res);
    });
    up.on('error', () => res.destroy());
    res.on('close', () => up.destroy());
    req.pipe(up);
  });
  // The live socket.
  server.on('connect', (req, client: net.Socket, head: Buffer) => {
    const [host, to] = req.url!.split(':');
    if (to !== String(port)) return void client.destroy();
    const up = net.connect(Number(to), host, () => {
      client.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      up.write(head);
      up.pipe(client).pipe(up);
    });
    up.on('error', () => client.destroy());
    client.on('error', () => up.destroy());
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return {
    files,
    address: `http://127.0.0.1:${(server.address() as AddressInfo).port}`,
    close: () => {
      server.close();
      server.closeAllConnections();
    }
  };
}

async function sha256(file: string): Promise<string> {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file)) hash.update(chunk as Buffer);
  return hash.digest('hex');
}

async function openRemoteAccess(page: Page) {
  await openSettings(page);
  await page.getByRole('button', { name: /Remote access/ }).click();
  await expect(page.getByTestId('remote-status')).toContainText('Running', { timeout: 15_000 });
}

async function closeSettings(page: Page) {
  await page.getByRole('button', { name: 'Close settings' }).click();
  await expect(page.getByRole('dialog', { name: 'Settings' })).toHaveCount(0);
}

test('a phone pairs with a code, is allowed on the desktop, and a revoked phone is cut off', async ({ localPage: desktop, browser }, testInfo) => {
  test.setTimeout(180_000);
  // A real terminal, for the paired phone's list.
  await runCommand(desktop, '/x node -i');
  await expect(desktop.locator('.desktop-content:not(.hidden) .xterm').last()).toContainText('Welcome to Node.js', { timeout: 30_000 });
  await openRemoteAccess(desktop);
  await desktop.getByTestId('remote-pair-code').click();
  const url = (await desktop.getByTestId('remote-pair-url').textContent())!.trim();
  // The loopback origin with no tailnet; on a machine on one, the tailnet's HTTPS name (tailscale serve).
  // Either way the code is in the fragment, and the phone here opens it on the loopback host this spec runs.
  const pairing = new RegExp(`^(?:${origin.replace(/[.]/g, '\\.')}|https://[a-z0-9.-]+(?::\\d+)?)/pair#c=([0-9a-z]{26})$`).exec(url);
  expect(pairing, url).not.toBeNull();
  const local = `${origin}/pair#c=${pairing![1]}`;

  const network = await flakyNetwork(40 * 1024 * 1024);
  const phoneContext = await browser.newContext({ ...devices['iPhone 13'], proxy: { server: network.address } });
  try {
    const phone = await phoneContext.newPage();
    await phone.goto(local);
    // The code is read once and dropped from the address bar before anything else.
    await expect.poll(() => phone.url()).toBe(`${origin}/pair`);
    await expect(phone.locator('#pair-label')).toHaveValue('iPhone');
    await phone.locator('#pair-go').click();

    // Both screens show one fingerprint; the desktop's card is what lets the phone in.
    const phoneFingerprint = phone.locator('#pair-fingerprint');
    await expect(phoneFingerprint).toHaveText(/^[0-9A-Z]{4}-[0-9A-Z]{4}$/, { timeout: 15_000 });
    const card = desktop.getByTestId('web-device-approval');
    await expect(card).toBeVisible({ timeout: 15_000 });
    await expect(desktop.getByTestId('web-device-fingerprint')).toHaveText((await phoneFingerprint.textContent())!);
    await desktop.getByTestId('web-device-allow').click();
    await expect(card).toHaveCount(0);

    await expect.poll(() => phone.url(), { timeout: 15_000 }).toBe(`${origin}/m/`);
    // The page the paired phone lands on is the working inbox: linked, with the desktop's terminal in its list.
    await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
    await phone.getByTestId('mobile-tab-terminals').tap();
    await expect(phone.getByTestId('mobile-terminal-card').filter({ hasText: 'node' }).first()).toBeVisible({ timeout: 30_000 });

    const session = await phone.evaluate(async () => (await fetch('/api/session')).json());
    expect(session.scopes).toEqual(['observe', 'respond']);

    // A message with a picture in it: drawn on the phone, under the web host's own policy.
    const note = testTempDir('picture-note');
    try {
      const token = randomUUID().slice(0, 8);
      const svg = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="320" height="200"><rect width="320" height="200" fill="teal"/></svg>');
      const body = note.file('body.md');
      writeFileSync(body, `Before.\n\n![a teal board](data:image/svg+xml;base64,${svg.toString('base64')})\n`);
      await closeSettings(desktop);
      // From a terminal that stays: a question whose terminal has ended is done, and is not drawn whole.
      // It asks: the phone's inbox lists only what asks something.
      const post = `& ${psQuote(buildBctl())} notice post --kind action --title ${psQuote(`Is this board right, ${token}?`)} --file ${psQuote(body)}`;
      await runCommand(desktop, `/x pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(post, 'utf16le').toString('base64')}`);
      await phone.getByTestId('mobile-tab-inbox').tap();
      const picture = phone.getByTestId('mobile-row').filter({ hasText: token }).getByRole('img', { name: 'a teal board' });
      await expect.poll(() => picture.evaluate((el) => (el as HTMLImageElement).naturalWidth), { timeout: 30_000 }).toBe(320);
      await picture.scrollIntoViewIfNeeded();
      await phone.screenshot({ path: testInfo.outputPath('phone-picture-in-message.png') });
      await phone.getByTestId('mobile-tab-terminals').tap();
      await openRemoteAccess(desktop);
    } finally {
      note.dispose();
    }

    // A file far above what a page could be sent before (50 MB), saved by the browser itself while its
    // connection is lost a third of the way: sparse, with its own mark in every MB, so a part in the wrong place would show.
    const dir = testTempDir('save');
    try {
      const big = dir.file('big file.bin');
      const size = 120 * 1024 * 1024;
      const fd = openSync(big, 'w');
      ftruncateSync(fd, size);
      for (let at = 0; at < size; at += 1024 * 1024) writeSync(fd, `at ${at}`, at);
      writeSync(fd, 'last!', size);
      closeSync(fd);
      await desktop.getByTestId('remote-device').filter({ hasText: 'iPhone' }).getByTestId('remote-files').check();
      await phone.getByTestId('mobile-terminal-card').filter({ hasText: 'node' }).first().tap();
      await phone.getByTestId('terminal-files').tap();
      const sheet = phone.getByTestId('mobile-files-sheet');
      await sheet.getByTestId('mobile-files-path').fill(big);
      const downloading = phone.waitForEvent('download', { timeout: 30_000 });
      await sheet.getByTestId('mobile-files-download').tap();
      const download = await downloading;
      expect(download.suggestedFilename()).toBe('big file.bin');
      expect(download.url()).not.toContain('token');
      expect(await sha256(await download.path())).toBe(await sha256(big));
      // The browser went on by itself: the second request asked for the rest of the version it had, and got just that.
      expect(network.files.map((f) => f.status)).toEqual([200, 206]);
      expect(network.files[1].range).toMatch(/^bytes=[1-9]\d*-$/);
      expect(network.files[1].ifRange).toMatch(/^"[^"]+"$/);
      expect(network.files[1].contentRange).toMatch(new RegExp(`^bytes [1-9]\\d*-${size + 4}/${size + 5}$`));
      await expect(sheet.getByTestId('mobile-files-status')).toHaveAttribute('data-kind', 'done', { timeout: 15_000 });
    } finally {
      dir.dispose();
    }

    // The cookie is HttpOnly: the page never sees it, the socket still carries it.
    expect(await phone.evaluate(() => document.cookie)).toBe('');
    await phone.evaluate(
      () =>
        new Promise<void>((resolve, reject) => {
          const ws = new WebSocket(`ws://${location.host}/ws`);
          (window as any).__closed = new Promise<number>((r) => ws.addEventListener('close', (e) => r(e.code)));
          ws.addEventListener('open', () => resolve());
          ws.addEventListener('error', () => reject(new Error('socket refused')));
        })
    );

    const row = desktop.getByTestId('remote-device').filter({ hasText: 'iPhone' });
    await expect(row).toBeVisible({ timeout: 15_000 });
    await row.getByTestId('remote-revoke').click();
    expect(await phone.evaluate(() => (window as any).__closed)).toBe(4403);
    expect((await phone.evaluate(async () => (await fetch('/api/session')).status))).toBe(401);
    await expect(row).toHaveCount(0);
  } finally {
    await phoneContext.close();
    network.close();
    // Only if it is open: after a failure elsewhere, waiting for it would hide that failure.
    if (await desktop.getByRole('button', { name: 'Close settings' }).isVisible()) await closeSettings(desktop);
  }
});
