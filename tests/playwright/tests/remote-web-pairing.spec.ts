// e2e: windows: drives WSL
/**
 * "Window pairs it remotely" (docs/design/web-client/DESIGN.md, "Pairing from another computer"): a web host on a
 * computer with no desktop window registers with that computer's session server, and the user's desktop window —
 * attached there as its local window — lists it in Settings → Remote access, shows its pairing code, and is where
 * that web host's "Allow this device?" card appears and is answered.
 *
 * The other computer is the WSL distro under test, and its web host is `fixtures/wsl/fake-web-host.ps1`, which speaks
 * exactly the web host's part of the protocol to the distro's real session server (register, answer the code
 * request, ask about a device). Everything on this side is real: the distro's daemon, the GUI backend's relay, and
 * the page. The web host's own HTTP side and its home connection are unit-tested (RemotePairingFlowTests,
 * HomeDaemonTests).
 */
import { spawn, type ChildProcess } from 'node:child_process';
import path from 'node:path';
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { waitForSession, closeAllSessions, getDefaultWslDistro, checkWslFixture, isWindows, openSettings } from '../fixtures';

const script = path.resolve(__dirname, '../fixtures/wsl/fake-web-host.ps1');
const origin = 'https://fake-web-host.e2e-tailnet.ts.net:8443';
const instance = process.env.BEAGLE_E2E_INSTANCE ?? process.env.BEAGLETERM_INSTANCE ?? 'e2e';

test.describe.configure({ mode: 'serial' });

let distro: string | null = null;
let context: BrowserContext | undefined;
let page: Page | undefined;
let host: ChildProcess | null = null;
const said: string[] = [];

/** Waits for the fake web host to print a line starting with `prefix`, and returns the rest of it. */
async function heard(prefix: string, timeout = 60_000): Promise<string> {
  let found: string | undefined;
  await expect
    .poll(() => (found = said.find((l) => l === prefix || l.startsWith(prefix + ' '))) ?? null, { timeout, message: `"${prefix}" from the fake web host; it said: ${said.join(' | ')}` })
    .not.toBeNull();
  return found!.slice(prefix.length).trim();
}

test.beforeAll(async ({ browser }) => {
  test.setTimeout(240_000);
  if (!isWindows || !(await checkWslFixture())) return;
  distro = await getDefaultWslDistro();
  if (!distro) return;
  await closeAllSessions();
  context = await browser.newContext();
  page = await context.newPage();
  await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
});

test.afterAll(async () => {
  host?.kill();
  host = null;
  if (distro) {
    // The bracket form, so the pattern does not match the shell that runs it (AGENTS.md).
    spawn('wsl', ['-d', distro, '--', 'pkill', '-f', '[f]ake-web-host.ps1'], { stdio: 'ignore' });
  }
  await context?.close();
});

test('the window lists a web host on the WSL computer, shows its code, and answers its new-device card', async () => {
  test.skip(!isWindows || !distro || !page, 'needs WSL with pwsh in the distro (scripts/setup-e2e-wsl-distro.ps1)');
  test.setTimeout(240_000);
  const desktop = page!;

  host = spawn('wsl', ['-d', distro!, '--', 'bash', '-c',
    `exec pwsh -NoProfile -File "$(wslpath -u '${script.replace(/'/g, "'\\''")}')" -Instance '${instance}' -Origin '${origin}'`],
    { stdio: ['ignore', 'pipe', 'pipe'] });
  let partial = '';
  host.stdout!.on('data', (chunk: Buffer) => {
    partial += chunk.toString('utf8');
    const lines = partial.split(/\r?\n/);
    partial = lines.pop() ?? '';
    said.push(...lines.map((l) => l.trim()).filter((l) => l.length > 0));
  });
  host.stderr!.on('data', (chunk: Buffer) => said.push('stderr: ' + chunk.toString('utf8').trim()));
  await heard('registered');

  // Settings → Remote access lists it, by the WSL computer's name and the address a phone reaches it at.
  await openSettings(desktop);
  await desktop.getByRole('button', { name: /Remote access/ }).click();
  const row = desktop.getByTestId('remote-other-host').filter({ hasText: origin.replace('https://', '') });
  await expect(row).toBeVisible({ timeout: 30_000 });
  await expect(row).toContainText(distro!);

  // Its pairing code, through the distro's session server, drawn as a QR on the web host's own address.
  await row.getByTestId('remote-other-pair-code').click();
  const code = await heard('code');
  await expect(row.getByTestId('remote-other-pair-url')).toHaveText(`${origin}/pair#c=${code}`);

  // The web host asks about a device: the card is this window's, names the WSL computer, and its Allow is the answer.
  await heard('asked');
  const card = desktop.getByTestId('web-device-approval');
  await expect(card).toBeVisible({ timeout: 30_000 });
  await expect(desktop.getByTestId('web-device-host')).toContainText(distro!);
  await expect(desktop.getByTestId('web-device-fingerprint')).toHaveText('E2EA-B2CD');
  await desktop.getByTestId('web-device-allow').click();
  await expect(card).toHaveCount(0);
  expect(await heard('outcome')).toBe('allowed');

  // The allowed phone is listed under that web host, with the same checkboxes as this computer's devices, and Start
  // agents is granted from here (Settings re-reads every 5s): the WSL computer's web host is told to set it.
  const phone = row.getByTestId('remote-other-device').filter({ hasText: 'E2E phone' });
  await expect(phone).toBeVisible({ timeout: 30_000 });
  const agents = phone.getByTestId('remote-other-start-agents');
  await expect(agents).not.toBeChecked();
  await agents.check();
  expect(await heard('scope agents')).toBe('true');
  await expect(phone.getByTestId('remote-other-start-agents')).toBeChecked();

  await desktop.getByRole('button', { name: 'Close settings' }).click();
});
