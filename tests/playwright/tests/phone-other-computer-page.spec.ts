// e2e: linux
/**
 * A localhost page of ANOTHER computer on a paired phone (docs/design/web-client/DESIGN.md, "Localhost pages"): the user's window and
 * its web host are on this computer, the terminal and its dev server on an SSH host. The phone asks this computer's web host, which has
 * to open the port on the host, through its own connection to it. Something else listens on the same port of this computer: a page
 * opened from there would look right and be wrong.
 */
import { existsSync } from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { devices, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { testTempDir, type TestTempDir } from '../fixtures/temp';
import { freePort, phoneNetwork, type PhoneNetwork } from '../fixtures/phone-network';
import {
  checkSshFixture, checkWorkspaceServer, closeAllSessions, openConnectionPicker, openSettings, removeConsoleMachines, resetAppState,
  sshFixtureSkipReason
} from '../fixtures';

const HOST = 'beagle-test-ssh';
const repo = path.resolve(__dirname, '../../..');
const webDll = ['Debug', 'Release']
  .map((c) => path.join(repo, 'src/BeagleTerm.Web/bin', c, 'net10.0/beagle-web.dll'))
  .find((p) => existsSync(p));
const wwwroot = path.join(repo, 'src/BeagleTerm/wwwroot');

let network: PhoneNetwork | undefined;
let files: TestTempDir | undefined;
let here: http.Server | undefined;

test.afterEach(async ({ localPage }) => {
  await network?.close();
  here?.close();
  files?.dispose();
  network = here = files = undefined;
  await removeConsoleMachines(localPage);
  await closeAllSessions();
});

/** The hosts under Recent in the connection picker. */
async function recentHosts(page: Page): Promise<string[]> {
  return page.evaluate(async () => {
    const { sessionStore } = (await import('/src/lib/stores/session.svelte.ts' as string)) as {
      sessionStore: { recentConnections: { sourceUri?: string | null }[] };
    };
    return sessionStore.recentConnections.map((c) => c.sourceUri ?? '');
  });
}

/** Starts `script` in a terminal of the host, over the raw bus. Returns the terminal's id. */
async function startOnHost(page: Page, uri: string, script: string): Promise<string> {
  return page.evaluate(async ({ uri, script }) => {
    const bus = (await import('/src/lib/stores/messages.ts' as string)) as {
      send: (t: string, p: unknown) => void;
      on: (t: string, h: (p: Record<string, unknown>) => void) => () => void;
    };
    const ask = (type: string, reply: string, payload: Record<string, unknown>) => new Promise<Record<string, unknown>>((resolve, reject) => {
      const correlationId = crypto.randomUUID();
      const timer = setTimeout(() => { off(); reject(new Error(`${reply} never came`)); }, 60_000);
      const off = bus.on(reply, (p) => {
        if (p.correlationId !== correlationId) return;
        clearTimeout(timer);
        off();
        resolve(p);
      });
      bus.send(type, { ...payload, correlationId });
    });
    const { sessionManagerId } = await ask('sm:connect', 'sm:connected', { connectionKind: 'ssh', connectionUri: uri, sessionKey: crypto.randomUUID() });
    const spawned = await ask('process:spawn', 'process:spawned', { sessionManagerId, command: 'sh', args: ['-c', script], cols: 100, rows: 30, usePty: true });
    return String(spawned.processId ?? spawned.sessionId);
  }, { uri, script });
}

test('a localhost link of a terminal on another computer opens that computer’s page, not the one on the same port here', async ({ localPage: desktop, browser }, testInfo) => {
  test.skip(!webDll, 'the web host add-on is not built (dotnet build src/BeagleTerm.Web)');
  test.skip(!existsSync(path.join(wwwroot, 'pair.html')), 'the frontend is not built into src/BeagleTerm/wwwroot (pnpm build)');
  test.skip(!(await checkSshFixture()) || !(await checkWorkspaceServer()), sshFixtureSkipReason());
  test.setTimeout(420_000);
  await resetAppState(desktop);

  const token = randomUUID().slice(0, 8);
  const port = await freePort();
  let askedHere = 0;
  here = http.createServer((_, res) => { askedHere++; res.end('the page of this computer'); });
  await new Promise<void>((resolve) => here!.listen(port, '127.0.0.1', resolve));

  // Connected the way a person does it. That also puts the host under Recent, one of the places the web host reads its hosts from.
  await openConnectionPicker(desktop);
  await desktop.getByTestId('host-box').fill(HOST);
  await expect(desktop.getByTestId('host-resolved')).toHaveAttribute('data-uri', /^workspace:/, { timeout: 10_000 });
  const uri = (await desktop.getByTestId('host-resolved').getAttribute('data-uri'))!;
  await desktop.getByTestId('host-box').press('Enter');
  const target = desktop.locator('.desktop-content:not(.hidden) [data-testid="console-target"]');
  await expect(target).toHaveAttribute('aria-label', new RegExp(`^Runs on ${HOST},`), { timeout: 15_000 });
  await expect(target, 'the host never connected').toHaveAttribute('data-status', 'ready', { timeout: 180_000 });
  await expect.poll(() => recentHosts(desktop), { timeout: 15_000 }).toContain(uri);
  const terminal = await startOnHost(desktop, uri, [
    `mkdir -p /tmp/page-${token}`,
    `cd /tmp/page-${token}`,
    `printf '<h1>the page of %s</h1>' "$(uname -n)-${token}" > index.html`,
    `printf 'Local: http://localhost:${port}/\\r\\n'`,
    `exec python3 -m http.server ${port} --bind 127.0.0.1`,
  ].join(' && '));

  // The web host reaches the host as the window does, with the fixture's keys. Started now, it finds the host at its first look.
  const ssh = path.resolve(__dirname, '../.ssh-test-state');
  process.env.BEAGLETERM_SSH_CONFIG ??= path.join(ssh, 'config.posix');
  process.env.BEAGLETERM_SSH_KNOWN_HOSTS ??= path.join(ssh, 'known_hosts');
  files = testTempDir('phone-other-computer');
  network = await phoneNetwork(webDll!, wwwroot, files);

  await openSettings(desktop);
  await desktop.getByRole('button', { name: /Remote access/ }).click();
  await expect(desktop.getByTestId('remote-status')).toContainText('Running', { timeout: 15_000 });
  await desktop.getByTestId('remote-pair-code').click();
  const code = /#c=([0-9a-z]{26})$/.exec((await desktop.getByTestId('remote-pair-url').textContent())!.trim())?.[1];
  expect(code).toBeTruthy();
  const context = await browser.newContext({ ...devices['iPhone 13'], proxy: { server: network.proxy }, ignoreHTTPSErrors: true });
  const paired = desktop.getByTestId('remote-device').filter({ hasText: 'iPhone' });
  try {
    const phone = await context.newPage();
    await phone.goto(`${network.app}/pair#c=${code}`);
    await phone.locator('#pair-go').click();
    await desktop.getByTestId('web-device-allow').click({ timeout: 15_000 });
    await expect.poll(() => phone.url(), { timeout: 15_000 }).toBe(`${network.app}/m/`);
    await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 60_000 });
    await paired.getByTestId('remote-full-terminal').check();

    await phone.getByTestId('mobile-tab-terminals').tap();
    const card = phone.locator(`[data-testid="mobile-terminal-card"][data-process-id$="${terminal}"]`);
    await expect(card, 'the phone never listed the host’s terminal').toBeVisible({ timeout: 90_000 });
    await card.tap();
    const link = phone.getByTestId('watch-screen').locator(`[data-testid="watch-link"][data-href^="http://localhost:${port}"]`).first();
    await expect(link).toBeVisible({ timeout: 60_000 });
    await link.tap();
    const open = phone.getByTestId('link-sheet-phone');
    await expect(open).toBeVisible({ timeout: 15_000 });
    const opening = context.waitForEvent('page');
    await open.tap();
    const page = await opening;
    await expect(page.locator('h1')).toHaveText(new RegExp(`^the page of .+-${token}$`), { timeout: 60_000 });
    expect(page.url()).toBe(`${network.pages[0]}/`);
    await expect(phone.getByTestId('phone-page-name')).toContainText(`localhost:${port} on `);
    await phone.screenshot({ path: testInfo.outputPath('phone-other-computer.png') });
    expect(askedHere, 'this computer’s own port was asked').toBe(0);
  } finally {
    // The specs after this one share the list of paired devices. Not awaited for long: a failure above stays the one reported.
    await paired.getByTestId('remote-revoke').click({ timeout: 5_000 }).catch(() => {});
    await expect.soft(paired, 'the phone is still paired').toHaveCount(0);
    await context.close();
  }
});
