// e2e: windows: drives WSL
import { test, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { WebSocket as WsType } from 'ws';
import {
  waitForSession,
  runCommand,
  assertTextOutput,
  textarea,
  tabs,
  checkSshFixture,
} from '../fixtures';
import { backendWsOptions } from '../fixtures/dev-token';

/**
 * BeagleTerm on Windows must not depend on WSL. During a WSL service outage (wsl.exe hangs on every call) the
 * app has to load, run local commands, connect to SSH hosts, and say precisely what is wrong with WSL — within
 * seconds, not after a 60-180s stage budget — with a retry on the tab.
 *
 * The backend-e2e start script points `BEAGLE_TEST_WSL_EXE` at a control file (`@<TEMP>\beagleterm-<instance>-
 * fake-wsl.txt`, re-read on every invocation). With the file absent every wsl.exe call is the real one; this
 * spec writes a fake that never answers into it, and deletes it afterwards, so the box's own WSL is never
 * touched and every other spec sees the real thing. Windows only: there is no wsl.exe anywhere else.
 */

const INSTANCE = process.env.BEAGLE_E2E_INSTANCE || 'e2e';
const CONTROL_FILE = join(tmpdir(), `beagleterm-${INSTANCE}-fake-wsl.txt`);
const BACKEND_WS = `ws://127.0.0.1:${process.env.BACKEND_PORT || '5280'}`;
const SSH_URI = 'workspace://testuser@beagle-test-ssh-ed25519';
/** The probe's budget is 5s; a connect that reaches wsl.exe is re-checked after 10s of silence. */
const WSL_VERDICT_BUDGET_MS = 30_000;

let fakeDir = '';

function useFakeWsl(script: string): void {
  const exe = join(fakeDir, `wsl-${Date.now()}.cmd`);
  writeFileSync(exe, script.replace(/\n/g, '\r\n'));
  writeFileSync(CONTROL_FILE, exe);
}

/** A wsl.exe that never answers: the WSL service hung, as it was on the tablet. */
const HANGING_WSL = '@echo off\nping -n 100000 127.0.0.1 >nul\n';

async function openBackendWs(): Promise<WsType> {
  const wsModule = await import('ws');
  const WS = wsModule.WebSocket || wsModule.default;
  return await new Promise<WsType>((resolve, reject) => {
    const ws = new WS(BACKEND_WS, backendWsOptions()) as unknown as WsType;
    const timer = setTimeout(() => reject(new Error(`backend WebSocket ${BACKEND_WS} did not open`)), 5_000);
    ws.on('open', () => { clearTimeout(timer); resolve(ws); });
    ws.on('error', (e) => { clearTimeout(timer); reject(e); });
  });
}

/** One request over the backend socket, answered by the first message of `replyType` carrying its correlation id. */
async function request(ws: WsType, type: string, payload: Record<string, unknown>, replyType: string, budgetMs: number)
  : Promise<Record<string, any>> {
  const correlationId = `wsl-hung-${Math.random().toString(36).slice(2)}`;
  return await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      ws.off('message', onMessage);
      reject(new Error(`${type}: no ${replyType} within ${budgetMs}ms`));
    }, budgetMs);
    const onMessage = (data: unknown) => {
      const msg = JSON.parse(String(data));
      if (msg?.type !== replyType || msg?.payload?.correlationId !== correlationId) return;
      clearTimeout(timer);
      ws.off('message', onMessage);
      resolve(msg.payload);
    };
    ws.on('message', onMessage);
    ws.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
  });
}

/**
 * Waits until the backend meets the fake. It rightly believes the real WSL's last "available" for 3 s
 * (WslHealth.FreshFor), and a spec that used WSL can have ended just before this one.
 */
async function untilWslHangs(): Promise<void> {
  const ws = await openBackendWs();
  try {
    await expect.poll(async () => {
      const reply = await request(ws, 'connections:list', {}, 'connections:list:result', 15_000);
      return reply.wslPending ? 'pending' : String(reply.wsl?.state);
    }, { message: `the backend still reaches the real WSL: does it read ${CONTROL_FILE}?`, timeout: 20_000 })
      .toMatch(/^(pending|not-responding)$/);
  } finally {
    ws.close();
  }
}

test.describe('a hung WSL costs only WSL', () => {
  test.skip(process.platform !== 'win32', 'wsl.exe exists only on Windows');
  test.describe.configure({ mode: 'serial' });

  test.beforeAll(async () => {
    fakeDir = mkdtempSync(join(tmpdir(), 'beagle-fake-wsl-'));
    useFakeWsl(HANGING_WSL);
    await untilWslHangs();
  });

  test.afterAll(async () => {
    rmSync(CONTROL_FILE, { force: true });
    // Ask the real WSL again now, so the next spec does not inherit this one's "not responding" verdict.
    const ws = await openBackendWs().catch(() => null);
    if (ws) {
      await request(ws, 'profile:detect-wsl', {}, 'profile:wsl:result', 30_000).catch(() => undefined);
      ws.close();
    }
    if (fakeDir) rmSync(fakeDir, { recursive: true, force: true });
  });

  test('the connection list answers at once, SSH hosts included, and says WSL is pending', async () => {
    const ws = await openBackendWs();
    try {
      const started = Date.now();
      const reply = await request(ws, 'connections:list', {}, 'connections:list:result', 15_000);
      const elapsed = Date.now() - started;

      // It used to wait for wsl.exe before listing SSH hosts: with WSL hung the picker showed no SSH host either.
      expect(reply.connections[0].kind).toBe('local');
      if (await checkSshFixture()) {
        // An SSH entry is named by its config alias; its `uri` carries the block's resolved HostName and port
        // (`workspace://testuser@127.0.0.1:2226`), which never spells the alias.
        expect(reply.connections.some((c: { kind?: string; name?: string }) =>
          c.kind === 'workspace' && c.name?.startsWith('beagle-test-ssh'))).toBe(true);
      }
      // Either WSL is still being asked (pending), or it has already been found not to respond.
      if (!reply.wslPending) expect(reply.wsl?.state).toBe('not-responding');
      expect(elapsed, 'the list waited for the hung WSL').toBeLessThan(10_000);
    } finally {
      ws.close();
    }
  });

  test('the app loads and a local PowerShell command runs', async ({ page }) => {
    await waitForSession(page, '/?auto-session');
    await runCommand(page, 'Write-Output "local-$(6*7)-ok"');
    await assertTextOutput(page, 'local-42-ok');
  });

  test('an SSH host connects and runs a command while WSL is hung', async ({ page }) => {
    test.setTimeout(180_000);
    test.skip(!(await checkSshFixture()), 'SSH Docker fixture not running — run `tman fixtures`');

    // Keep a WSL connect in flight beside it — the outage state the tablet was in.
    const ws = await openBackendWs();
    try {
      ws.send(JSON.stringify({ type: 'workspace:openTab', payload: { host: 'wsl://beagle-e2e-hung', correlationId: 'hung-wsl-tab' } }));

      await waitForSession(page, `/?auto-session=${encodeURIComponent(SSH_URI)}`);
      await runCommand(page, '[System.Environment]::OSVersion.Platform');
      await assertTextOutput(page, 'Unix');
    } finally {
      ws.close();
    }
  });

  test('a WSL tab says WSL is not responding, with a retry, within seconds', async ({ page }) => {
    test.setTimeout(WSL_VERDICT_BUDGET_MS + 60_000);
    await waitForSession(page, '/?auto-session');
    await openTypedConnection(page, 'wsl://beagle-e2e-hung');

    await expect(textarea(page)).toHaveAttribute('placeholder', /WSL isn't responding — wsl\.exe didn't answer in \d+(\.\d+)?s/,
      { timeout: WSL_VERDICT_BUDGET_MS });
    await expect(page.locator('.desktop-content:not(.hidden) [data-testid="connect-retry"]')).toBeVisible();
    // The local session on the first desktop is untouched by it.
    await tabs(page).first().click();
    await runCommand(page, 'Write-Output "still-$(6*7)"');
    await assertTextOutput(page, 'still-42');
  });
});

/**
 * Opens a new desktop on `uri` and a terminal on that host in it, as fixtures/index.ts addDesktop does. The rail's "+"
 * makes a desktop on this computer (a machine typed there joins the current console instead), so the desktop is made
 * the way "New desktop on …" makes it. Its host does not answer, so it stays empty, and the host is typed into its
 * command field: that opens the terminal which says why it can't connect.
 */
async function openTypedConnection(page: Page, uri: string): Promise<void> {
  const desktopTabs = tabs(page);
  const before = await desktopTabs.count();
  await page.evaluate(async (u) => {
    const m = (await import('/src/lib/stores/host-desktops.svelte.ts' as string)) as { hostDesktopsStore: { createOn(uri: string): string } };
    m.hostDesktopsStore.createOn(u);
  }, uri);
  await expect(desktopTabs).toHaveCount(before + 1, { timeout: 10_000 });
  await desktopTabs.nth(before).click();
  const field = page.locator('.desktop-content:not(.hidden) .autocomplete-input');
  await expect(field).toBeVisible({ timeout: 10_000 });
  await field.fill(uri);
  await field.press('Enter');
}
