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
import { closeSync, existsSync, mkdtempSync, openSync, readSync, rmSync, statSync, truncateSync, writeFileSync, appendFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { devices, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { openSettings, runCommand } from '../fixtures';

const repo = path.resolve(__dirname, '../../..');
const webDll = ['Debug', 'Release']
  .map((c) => path.join(repo, 'src/BeagleTerm.Web/bin', c, 'net10.0/beagle-web.dll'))
  .find((p) => existsSync(p));
const wwwroot = path.join(repo, 'src/BeagleTerm/wwwroot');
const port = 5390 + Math.floor(Math.random() * 400);
const origin = `http://127.0.0.1:${port}`;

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

async function openRemoteAccess(page: Page) {
  await openSettings(page);
  await page.getByRole('button', { name: /Remote access/ }).click();
  await expect(page.getByTestId('remote-status')).toContainText('Running', { timeout: 15_000 });
}

async function closeSettings(page: Page) {
  await page.getByRole('button', { name: 'Close settings' }).click();
  await expect(page.getByRole('dialog', { name: 'Settings' })).toHaveCount(0);
}

test('a phone pairs with a code, is allowed on the desktop, and a revoked phone is cut off', async ({ localPage: desktop, browser }) => {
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

  const phoneContext = await browser.newContext({ ...devices['iPhone 13'] });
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

    // A file far above what a page could be sent before (50 MB), saved by the browser itself: sparse, with a mark at each end.
    const dir = mkdtempSync(path.join(tmpdir(), 'beagle-save-'));
    try {
      const big = path.join(dir, 'big file.bin');
      const size = 120 * 1024 * 1024;
      writeFileSync(big, 'first');
      truncateSync(big, size);
      appendFileSync(big, 'last!');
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
      const saved = await download.path();
      expect(statSync(saved).size).toBe(size + 5);
      const end = Buffer.alloc(5);
      const fd = openSync(saved, 'r');
      readSync(fd, end, 0, 5, size);
      closeSync(fd);
      expect(end.toString()).toBe('last!');
      await expect(sheet.getByTestId('mobile-files-status')).toHaveAttribute('data-kind', 'done', { timeout: 15_000 });
    } finally {
      rmSync(dir, { recursive: true, force: true });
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
    await closeSettings(desktop);
  }
});
