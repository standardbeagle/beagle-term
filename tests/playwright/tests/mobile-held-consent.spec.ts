// e2e: windows: local shell or ConPTY terminal
/**
 * "Type anyway" is asked once per terminal per signed-in phone, not before every key (the web host's
 * HeldTerminalGrants): a paired phone types into an agent's terminal the desktop window has open, is asked once,
 * types several more times without being asked, keeps the grant across a page reload — and after the device is
 * revoked and paired again, is asked again. The desktop window keeps the terminal and shows every key.
 *
 * This needs the REAL web host: on the dev transport the phone shares the desktop window's connection, so the
 * terminal is never "held by another window" there. The spec starts the e2e instance's `beagle-web` on loopback, as
 * web-pairing.spec.ts does, and skips, saying why, when the add-on or the built pages are not there. The phone is a
 * 390x844 context; the agent is the mock behind a launcher named `claude` (mobile-terminal.spec.ts).
 */
import { spawn, type ChildProcess } from 'node:child_process';
import { existsSync, mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import path, { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Browser, BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeAllSessions, resetAppState, runCommand, isWindows, openSettings } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const repo = path.resolve(__dirname, '../../..');
const webDll = ['Debug', 'Release']
  .map((c) => path.join(repo, 'src/BeagleTerm.Web/bin', c, 'net10.0/beagle-web.dll'))
  .find((p) => existsSync(p));
const wwwroot = path.join(repo, 'src/BeagleTerm/wwwroot');
const port = 5390 + Math.floor(Math.random() * 400);
const origin = `http://127.0.0.1:${port}`;
const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-agent-prompt.js');

let web: ChildProcess | null = null;

test.describe.configure({ mode: 'serial' });

test.beforeAll(async () => {
  test.skip(!webDll, 'the web host add-on is not built (dotnet build src/BeagleTerm.Web)');
  test.skip(!existsSync(path.join(wwwroot, 'pair.html')), 'the frontend is not built into src/BeagleTerm/wwwroot (pnpm build)');
  test.skip(!existsSync(path.join(wwwroot, 'mobile.html')), 'the phone app is not built into src/BeagleTerm/wwwroot (pnpm build)');
  web = spawn('dotnet', [webDll!, '--port', String(port), '--wwwroot', wwwroot], {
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

function writeLauncher(token: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-held-consent-${token}-`));
  if (isWindows) {
    const p = join(dir, 'claude.cmd');
    writeFileSync(p, `@node "${MOCK}" ${token}\r\n`);
    return p;
  }
  const p = join(dir, 'claude');
  writeFileSync(p, `#!/bin/sh\nexec node '${MOCK}' ${token}\n`);
  chmodSync(p, 0o755);
  return p;
}

async function desktopText(page: Page, token: string): Promise<string> {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const term = el.__beagleXterm;
      if (!term) continue;
      let text = '';
      for (let i = 0; i < term.buffer.active.length; i++) text += (term.buffer.active.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(`agent-${tok}`)) return text;
    }
    return '';
  }, { tok: token, active: ACTIVE });
}

const enters = async (page: Page, token: string) => ((await desktopText(page, token)).match(/ENTER:/g) ?? []).length;

async function openRemoteAccess(page: Page) {
  await openSettings(page);
  await page.getByRole('button', { name: /Remote access/ }).click();
  await expect(page.getByTestId('remote-status')).toContainText('Running', { timeout: 15_000 });
}

async function closeSettings(page: Page) {
  await page.getByRole('button', { name: 'Close settings' }).click();
  await expect(page.getByRole('dialog', { name: 'Settings' })).toHaveCount(0);
}

/** Pairs a fresh 390x844 phone named `label` (the desktop allows it) and leaves it on the phone app. */
async function pairPhone(desktop: Page, browser: Browser, label: string): Promise<{ context: BrowserContext; phone: Page }> {
  await openRemoteAccess(desktop);
  await desktop.getByTestId('remote-pair-code').click();
  const url = (await desktop.getByTestId('remote-pair-url').textContent())!.trim();
  const code = /#c=([0-9a-z]{26})$/.exec(url)?.[1];
  expect(code, url).toBeTruthy();
  const context = await browser.newContext({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 3 });
  const phone = await context.newPage();
  await phone.goto(`${origin}/pair#c=${code}`);
  await phone.locator('#pair-label').fill(label);
  await phone.locator('#pair-go').click();
  await expect(desktop.getByTestId('web-device-approval')).toBeVisible({ timeout: 15_000 });
  await desktop.getByTestId('web-device-allow').click();
  await expect(desktop.getByTestId('web-device-approval')).toHaveCount(0);
  await closeSettings(desktop);
  await expect.poll(() => phone.url(), { timeout: 15_000 }).toBe(`${origin}/m/`);
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return { context, phone };
}

async function openAgent(phone: Page) {
  const row = phone.locator('[data-testid="mobile-row"][data-row-key^="term:"]').filter({ hasText: /claude/i }).first();
  await expect(row, 'the agent’s terminal never reached the phone’s inbox').toBeVisible({ timeout: 45_000 });
  await row.getByTestId('mobile-open-terminal').tap();
  const view = phone.getByTestId('terminal-view');
  await expect(view.getByTestId('watch-screen')).toContainText(`agent-`, { timeout: 30_000 });
  return view;
}

// The desktop is the worker's shared page, which outlives spec files: a chat an earlier spec opened on it
// (inline-pty-and-detach-survival's /claude, say) is still in front, and the command input below is then disabled
// ("A chat is in front …"). Every other spec on this page starts from resetAppState for exactly that reason; so does
// this one. It also re-establishes the page's session if an earlier spec's closeAllSessions ended it.
test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('the phone is asked once per terminal to type while the desktop has it open, and again after revocation', async ({ localPage: desktop, browser }, testInfo) => {
  test.setTimeout(300_000);
  const token = randomUUID().slice(0, 8);
  await runCommand(desktop, `/x ${writeLauncher(token).replace(/\\/g, '/')}`);
  await expect.poll(() => desktopText(desktop, token), { timeout: 30_000 }).toContain('Do you want to proceed?');

  let { context, phone } = await pairPhone(desktop, browser, `held-${token}`);
  try {
    let view = await openAgent(phone);
    const status = () => view.getByTestId('terminal-status');
    const typeAnyway = () => view.getByTestId('terminal-type-anyway');
    const enter = () => view.locator('[data-testid="terminal-key"][data-key="enter"]');
    let asked = 0;

    // ---- the first entry: the desktop window holds it, so the phone asks ------------------------------------
    // Bounded before the tap: a tap on an answer that never renders waits for the whole test timeout (no actionTimeout).
    const answer = view.getByTestId('terminal-answer').first();
    await expect(answer, 'the phone offered no quick answer for the menu on screen').toBeVisible({ timeout: 15_000 });
    await answer.tap();
    await expect(status()).toHaveAttribute('data-kind', 'refused', { timeout: 15_000 });
    await expect(typeAnyway()).toBeVisible();
    asked++;
    await phone.screenshot({ path: testInfo.outputPath('held-asked.png') });
    await typeAnyway().tap();
    await expect.poll(() => desktopText(desktop, token), { timeout: 15_000 }).toContain('ANSWER:1');

    // ---- several more entries: not asked, and the desktop shows each ----------------------------------------
    for (let i = 1; i <= 3; i++) {
      await enter().tap();
      await expect(status()).toHaveAttribute('data-kind', 'sent', { timeout: 15_000 });
      await expect(status()).toContainText('has it open too');
      await expect(typeAnyway()).toHaveCount(0);
      await expect.poll(() => enters(desktop, token), { timeout: 15_000 }).toBe(i);
    }

    // ---- a reload is the same signed-in session: still not asked ---------------------------------------------
    await phone.reload();
    await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
    view = await openAgent(phone);
    await enter().tap();
    await expect(status()).toHaveAttribute('data-kind', 'sent', { timeout: 15_000 });
    await expect(typeAnyway()).toHaveCount(0);
    await expect.poll(() => enters(desktop, token), { timeout: 15_000 }).toBe(4);
    expect(asked).toBe(1);

    // ---- revoked, then paired again: asked again ----------------------------------------------------------------
    await openRemoteAccess(desktop);
    await desktop.getByTestId('remote-device').filter({ hasText: `held-${token}` }).getByTestId('remote-revoke').click();
    await closeSettings(desktop);
    await context.close();

    ({ context, phone } = await pairPhone(desktop, browser, `again-${token}`));
    view = await openAgent(phone);
    await enter().tap();
    await expect(status()).toHaveAttribute('data-kind', 'refused', { timeout: 15_000 });
    await expect(typeAnyway()).toBeVisible();
    await phone.screenshot({ path: testInfo.outputPath('held-asked-again.png') });
    expect(await enters(desktop, token), 'a revoked grant still typed').toBe(4);
    await typeAnyway().tap();
    await expect.poll(() => enters(desktop, token), { timeout: 15_000 }).toBe(5);
  } catch (error) {
    console.log(`[held consent] desktop:\n${(await desktopText(desktop, token)).slice(-1500)}`);
    console.log(`[held consent] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-1500)}`);
    throw error;
  } finally {
    await context.close().catch(() => {});
    // The agent ran on the worker's shared desktop: end it, or the next spec's phone opens this answered terminal
    // from its inbox instead of its own (the first mobile-keybar run failed exactly so, on "Loading the screen").
    await closeAllSessions();
  }
});
