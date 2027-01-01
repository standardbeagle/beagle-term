// e2e: windows: local shell or ConPTY terminal
/**
 * "Held in another window" ends itself when it stops being true (held-elsewhere-watch.ts).
 *
 * The card is raised when the session server refuses this window a terminal, or hands it to another client. It
 * used to stand until dismissed by hand: nothing told the refused window that the other one had closed, released
 * the terminal or ended it. The daemon now says who holds every terminal to every window (`process:activity`'s
 * `held`), and the window applies that.
 *
 * The two windows are two GUI BACKENDS on the one E2E instance: one daemon, two daemon clients. Two pages on one
 * backend share its bridge, and the daemon's holder IS the bridge, so they can never hold against each other. Window
 * A is the suite's backend and its page. Window B is a second backend the spec starts on its own port, driven over
 * its WebSocket as a page drives it (`process:attach`): a page of B cannot restore A's desktop, because B is refused
 * A's PowerShell session the same way ("another client holds this session") and never reaches the terminal.
 *
 *   1. A runs a terminal. B takes it over: A's Inbox card appears, named, with Take over here and Dismiss.
 *   2. A takes it back from its Inbox: the card goes, and A's terminal takes keys again.
 *   3. B takes it again, then B closes (its backend stops): A's card goes without a reload, and A's pane is live.
 *      bctl reaches A again: B, started last, had the instance's control socket.
 */
import { test, expect, type Page } from '@playwright/test';
import { spawn, spawnSync, type ChildProcess } from 'node:child_process';
import { resolve } from 'node:path';
import {
  closeAllSessions,
  resetAppState,
  textarea,
  desktopSidebar,
  xtermContainer,
  focusXterm,
  readXtermContent,
  isWindows,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';
import { backendWsOptions } from '../fixtures/dev-token';
import { buildBctl } from '../fixtures/bctl';

const repo = resolve(__dirname, '../../..');
const backendPort = Number(process.env.BACKEND_PORT || '5280');
/** Window B's backend: clear of the lanes (5280..5283) and of the frontends (5273..5276). */
const secondPort = 5290 + (backendPort - 5280);
const instance = process.env.BEAGLE_E2E_INSTANCE || 'e2e';
/** A card goes within this once its condition ends: the daemon's tick is 1s, nudged on a claim or release. */
const CLEARS_WITHIN = 15_000;

let second: ChildProcess | null = null;

function startSecondBackend(): ChildProcess {
  return spawn('pwsh', [
    '-NoProfile', '-File', resolve(repo, 'scripts/start-backend.ps1'),
    '-Port', String(secondPort), '-NoBuild', '-IsolatedRuntime', '-Instance', instance,
  ], { cwd: repo, stdio: 'ignore', env: { ...process.env, BEAGLETERM_INSTANCE: instance } });
}

function stopSecondBackend(): void {
  const child = second;
  second = null;
  if (!child?.pid) return;
  // Windows does not take a process's children with it: the dotnet host under pwsh would live on and keep holding.
  if (isWindows) spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
  else child.kill('SIGKILL');
}

async function secondBackendUp(): Promise<boolean> {
  const http = await import('node:http');
  return new Promise<boolean>((done) => {
    const req = http.get({ host: '127.0.0.1', port: secondPort, path: '/health', timeout: 3_000 }, (res) => {
      res.resume();
      done(res.statusCode === 200);
    });
    req.on('error', () => done(false));
    req.on('timeout', () => { req.destroy(); done(false); });
  });
}

/** What `bctl status` says went wrong, or '' when a window answered on the instance's control socket. */
function bctlStatusError(): string {
  const env: NodeJS.ProcessEnv = { ...process.env, BEAGLETERM_INSTANCE: instance, UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e' };
  // The window this run was started from, if any, is not the one asked.
  delete env.BEAGLE_CONTROL_SOCKET;
  delete env.BEAGLE_CONTROL_KEY;
  const run = spawnSync(buildBctl(), ['status'], { env, encoding: 'utf8', timeout: 20_000 });
  return run.status === 0 ? '' : run.stderr || String(run.error ?? `exit ${run.status}`);
}

type Frame = { type: string; payload: Record<string, unknown> };
type BackendSocket = Awaited<ReturnType<typeof backendSocket>>;

/** A backend's socket, spoken to as a page speaks to it: `{type, payload}` frames. */
async function backendSocket(port: number) {
  const { WebSocket: WS } = await import('ws');
  const ws = new WS(`ws://127.0.0.1:${port}`, backendWsOptions(String(port)));
  const frames: Frame[] = [];
  ws.on('message', (data) => {
    try { frames.push(JSON.parse(data.toString()) as Frame); } catch { /* not a frame */ }
  });
  await new Promise<void>((done, fail) => { ws.once('open', () => done()); ws.once('error', fail); });
  return {
    send: (type: string, payload: Record<string, unknown>) => ws.send(JSON.stringify({ type, payload })),
    /** The first frame since `from` that matches. */
    async next(match: (f: Frame) => boolean, from: number, what: string): Promise<Frame> {
      await expect.poll(() => frames.slice(from).some(match), { timeout: 30_000, message: what }).toBe(true);
      return frames.slice(from).find(match)!;
    },
    get count() { return frames.length; },
    close: () => ws.close(),
  };
}

interface Terminal { processId: string; sessionManagerId?: string }

/** The daemon id and manager of the terminal whose command line carries `marker`, as the host lists it. */
async function findTerminal(port: number, marker: string): Promise<Terminal> {
  const sock = await backendSocket(port);
  try {
    let found: Terminal | undefined;
    await expect.poll(async () => {
      const correlationId = `held-${Math.random()}`;
      const from = sock.count;
      sock.send('process:listActivity', { correlationId });
      const reply = await sock.next((f) => f.type === 'process:listActivity:result' && f.payload.correlationId === correlationId,
        from, 'process:listActivity was not answered');
      const rows = (reply.payload.processes ?? []) as Array<Terminal & { commandLine?: string }>;
      found = rows.find((r) => (r.commandLine ?? '').includes(marker));
      return !!found;
    }, { timeout: 30_000, message: `no terminal lists ${marker}` }).toBe(true);
    return found!;
  } finally {
    sock.close();
  }
}

/**
 * Makes B's backend a window to the daemon, as its page does on load (`surface:list` carries `window: true`). Until
 * then it is a plain client, and the daemon tells a plain client that a window holds the terminal and never which
 * client does (OwnershipGuard.HolderData) — so it could not name the holder a takeover must name.
 */
async function declareWindow(sock: BackendSocket, t: Terminal): Promise<void> {
  const correlationId = `held-${Math.random()}`;
  const from = sock.count;
  sock.send('surface:list', { correlationId, sessionManagerId: t.sessionManagerId });
  const reply = await sock.next((f) => (f.type === 'surface:list:result' || f.type === 'surface:list:error')
    && f.payload.correlationId === correlationId, from, 'surface:list was not answered');
  expect(reply.type, `window B could not declare itself: ${JSON.stringify(reply.payload)}`).toBe('surface:list:result');
}

/**
 * Window B takes the terminal: an attach with no takeover is refused and names the holder, and one naming that
 * holder is answered — the same two steps a window's Take over is.
 */
async function takeOverFromB(sock: BackendSocket, t: Terminal): Promise<void> {
  const ask = async (takeover?: string) => {
    const correlationId = `held-${Math.random()}`;
    const from = sock.count;
    sock.send('process:attach', {
      processId: t.processId, sessionManagerId: t.sessionManagerId, correlationId, cols: 80, rows: 24,
      ...(takeover ? { takeover } : {})
    });
    return sock.next((f) => (f.type === 'process:attached' && f.payload.processId === t.processId)
      || (f.type === 'process:error' && f.payload.correlationId === correlationId), from, 'process:attach was not answered');
  };
  const first = await ask();
  if (first.type === 'process:attached') return;
  const holder = first.payload.holderClientId as string | undefined;
  expect(holder, `the refusal named no holder: ${JSON.stringify(first.payload)}`).toBeTruthy();
  const again = await ask(holder);
  expect(again.type, `the named takeover was refused: ${JSON.stringify(again.payload)}`).toBe('process:attached');
}

async function openInbox(page: Page): Promise<void> {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

/** The Inbox's "held in another window" cards. */
const heldCards = (page: Page) =>
  desktopSidebar(page).locator('[data-testid="inbox-needs"] li.card[data-kind="return"]')
    .filter({ hasText: 'held in another window' });

async function typeLine(page: Page, line: string): Promise<void> {
  await focusXterm(page);
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

test.describe.configure({ mode: 'serial' });

test.beforeAll(async () => {
  test.skip(spawnSync('pwsh', ['-NoProfile', '-Command', 'exit 0']).status !== 0, 'pwsh is needed to start a second backend');
});

test.afterAll(() => {
  stopSecondBackend();
});

test('a "held in another window" card names its terminal, follows takeovers, and goes when the other window closes', async ({ browser }) => {
  test.setTimeout(300_000);
  await closeAllSessions();

  const context = await browser.newContext();
  const a = await context.newPage();
  await installBackendSocketSeam(a);
  let b: BackendSocket | null = null;
  try {
    // Window A: a terminal whose command line the host can find it by.
    await a.goto('/?auto-session');
    await expect(textarea(a)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await resetAppState(a);
    const marker = `held${Date.now()}`;
    await textarea(a).fill(`/x pwsh -NoLogo -NoProfile -NoExit -Command "Write-Output ${marker}-start"`);
    await textarea(a).press('Enter');
    await expect(xtermContainer(a)).toBeVisible({ timeout: 20_000 });
    await expect.poll(() => readXtermContent(a), { timeout: 20_000 }).toContain(`${marker}-start`);
    await waitForLayoutPersisted(a, (desktops) =>
      desktops.some((d) => (d.attachments ?? []).some((x) => x.kind === 'pty')));
    const terminal = await findTerminal(backendPort, marker);
    await openInbox(a);
    await expect(heldCards(a)).toHaveCount(0);

    expect(bctlStatusError()).toBe('');

    // 1. Window B (a second backend on the same instance) takes the terminal: A is told, and its card is named.
    second = startSecondBackend();
    await expect.poll(secondBackendUp, { timeout: 120_000, message: 'the second backend never answered /health' }).toBe(true);
    b = await backendSocket(secondPort);
    await declareWindow(b, terminal);
    await takeOverFromB(b, terminal);
    const card = heldCards(a).first();
    await expect(card, 'window A was not told window B took its terminal').toBeVisible({ timeout: CLEARS_WITHIN });
    // Named as every terminal card is: never the bare kind it used to show.
    await expect(card.locator('.t')).not.toHaveText(/^\s*Session\s*$/);
    await expect(card.getByTestId('inbox-clear')).toBeVisible();
    await expect(card.getByTestId('inbox-act')).toHaveText('Take over here');

    // 2. A takes it back from its Inbox: the card goes and the terminal takes keys here again.
    await card.getByTestId('inbox-act').click();
    await expect(heldCards(a)).toHaveCount(0, { timeout: CLEARS_WITHIN });
    await typeLine(a, `Write-Output "${marker}-back"`);
    await expect.poll(() => readXtermContent(a), { timeout: 15_000 }).toContain(`${marker}-back`);

    // 3. B takes it once more, then B closes. A's card goes with no reload, and A's pane is attached again.
    await takeOverFromB(b, terminal);
    await expect(heldCards(a).first()).toBeVisible({ timeout: CLEARS_WITHIN });
    b.close();
    b = null;
    stopSecondBackend();
    await expect(heldCards(a), 'window A\'s card stood after the window holding the terminal closed')
      .toHaveCount(0, { timeout: CLEARS_WITHIN });
    await typeLine(a, `Write-Output "${marker}-after"`);
    await expect.poll(() => readXtermContent(a), { timeout: 20_000, message: 'window A did not get its terminal back' })
      .toContain(`${marker}-after`);
    await expect.poll(bctlStatusError, { timeout: 30_000, message: 'bctl did not reach window A after window B closed' }).toBe('');
  } finally {
    b?.close();
    stopSecondBackend();
    await context.close();
  }
});
