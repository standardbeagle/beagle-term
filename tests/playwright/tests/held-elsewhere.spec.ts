/**
 * "Held in another window" ends itself when it stops being true (held-elsewhere-watch.ts).
 *
 * The card is raised when the session server refuses this window a terminal, or hands it to another client. It
 * used to stand until dismissed by hand: nothing told the refused window that the other one had closed, released
 * the terminal or ended it. The daemon now says who holds every terminal to every window (`process:activity`'s
 * `held`), and the window applies that.
 *
 * Two windows here are two GUI BACKENDS on the one E2E instance — one daemon, two daemon clients — because two pages
 * on one backend share its bridge and can never hold against each other (the daemon's holder is the bridge). Window
 * A is the suite's backend; window B is a second backend the spec starts on its own port, with B's page socket
 * routed to it (`page.routeWebSocket`). That is what a second BeagleTerm window on the shared instance is.
 *
 *   1. A runs a terminal. B restores the same desktop and is refused it: B's Inbox card names the terminal.
 *   2. B takes it over from its Inbox ("Take over here"): A's Inbox gets the card, named, with Take over here.
 *   3. A takes it back from its Inbox: A's card goes, and A's terminal takes keys again.
 *   4. B takes it again, then B closes (its backend stops): A's card goes without a reload, and A's pane is live.
 */
import { test, expect, type Page, type Browser, type BrowserContext } from '@playwright/test';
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

const repo = resolve(__dirname, '../../..');
const backendPort = Number(process.env.BACKEND_PORT || '5280');
/** Window B's backend: clear of the lanes (5280..5283) and of the frontends (5273..5276). */
const secondPort = 5290 + (backendPort - 5280);
const instance = process.env.BEAGLE_E2E_INSTANCE || 'e2e';
/** A card goes within this once its condition ends: the daemon's tick is 1s, nudged on a claim or release. */
const CLEARS_WITHIN = 15_000;

let second: ChildProcess | null = null;

function startSecondBackend(): ChildProcess {
  const child = spawn('pwsh', [
    '-NoProfile', '-File', resolve(repo, 'scripts/start-backend.ps1'),
    '-Port', String(secondPort), '-NoBuild', '-IsolatedRuntime', '-Instance', instance,
  ], { cwd: repo, stdio: 'ignore', env: { ...process.env, BEAGLETERM_INSTANCE: instance } });
  return child;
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
  try {
    const r = await fetch(`http://127.0.0.1:${secondPort}/health`);
    return r.ok;
  } catch {
    return false;
  }
}

/** Opens window B: the frontend as every page gets it, its backend socket carried to the second backend. */
async function openWindowB(browser: Browser): Promise<{ context: BrowserContext; page: Page }> {
  const context = await browser.newContext();
  const page = await context.newPage();
  await installBackendSocketSeam(page);
  const { WebSocket: WS } = await import('ws');
  await page.routeWebSocket(/\/ws$/, (route) => {
    const upstream = new WS(`ws://127.0.0.1:${secondPort}`);
    const queued: string[] = [];
    upstream.on('open', () => { for (const m of queued.splice(0)) upstream.send(m); });
    upstream.on('message', (data) => route.send(data.toString()));
    upstream.on('close', () => route.close().catch(() => undefined));
    upstream.on('error', () => route.close().catch(() => undefined));
    route.onMessage((m) => {
      const text = typeof m === 'string' ? m : m.toString();
      if (upstream.readyState === WS.OPEN) upstream.send(text);
      else queued.push(text);
    });
    route.onClose(() => upstream.close());
  });
  await page.goto('/');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
  return { context, page };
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

  // Window A: the suite's backend. A terminal with a marker in it.
  const contextA = await browser.newContext();
  const a = await contextA.newPage();
  await installBackendSocketSeam(a);
  let windowB: { context: BrowserContext; page: Page } | null = null;
  try {
    await a.goto('/?auto-session');
    await expect(textarea(a)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await resetAppState(a);
    const marker = `held-${Date.now()}`;
    await textarea(a).fill('/x pwsh -NoLogo -NoProfile');
    await textarea(a).press('Enter');
    await expect(xtermContainer(a)).toBeVisible({ timeout: 20_000 });
    await expect(xtermContainer(a)).toContainText('PS', { timeout: 20_000 });
    await typeLine(a, `Write-Output "${marker}-a"`);
    await expect.poll(() => readXtermContent(a), { timeout: 15_000 }).toContain(`${marker}-a`);
    await waitForLayoutPersisted(a, (desktops) =>
      desktops.some((d) => (d.attachments ?? []).some((x) => x.kind === 'pty')));
    await openInbox(a);
    await expect(heldCards(a)).toHaveCount(0);

    // Window B: a second backend on the same instance restores the desktop and is refused the terminal.
    second = startSecondBackend();
    await expect.poll(secondBackendUp, { timeout: 120_000, message: 'the second backend never answered /health' }).toBe(true);
    windowB = await openWindowB(browser);
    const b = windowB.page;
    await openInbox(b);
    const bCard = heldCards(b).first();
    await expect(bCard, 'window B was not told the terminal is held by window A').toBeVisible({ timeout: 60_000 });
    // Named as every terminal card is: never the bare kind it used to show.
    await expect(bCard.locator('.t')).not.toHaveText(/^Session$/);
    await expect(bCard.getByTestId('inbox-dismiss')).toBeVisible();

    // 2. B takes it over from its Inbox: B's card goes, A is displaced and gets the card.
    await bCard.getByTestId('inbox-act').filter({ hasText: 'Take over here' }).click();
    await expect(heldCards(b)).toHaveCount(0, { timeout: CLEARS_WITHIN });
    const aCard = heldCards(a).first();
    await expect(aCard, 'window A was not told window B took its terminal').toBeVisible({ timeout: CLEARS_WITHIN });
    await expect(aCard.locator('.t')).not.toHaveText(/^Session$/);

    // 3. A takes it back from its Inbox: the card goes and the terminal takes keys here again.
    await aCard.getByTestId('inbox-act').filter({ hasText: 'Take over here' }).click();
    await expect(heldCards(a)).toHaveCount(0, { timeout: CLEARS_WITHIN });
    await typeLine(a, `Write-Output "${marker}-back"`);
    await expect.poll(() => readXtermContent(a), { timeout: 15_000 }).toContain(`${marker}-back`);

    // 4. B takes it once more, then B closes. A's card goes with no reload, and A's pane is attached again.
    const bCardAgain = heldCards(b).first();
    await expect(bCardAgain).toBeVisible({ timeout: CLEARS_WITHIN });
    await bCardAgain.getByTestId('inbox-act').filter({ hasText: 'Take over here' }).click();
    await expect(heldCards(a).first()).toBeVisible({ timeout: CLEARS_WITHIN });
    await windowB.context.close();
    windowB = null;
    stopSecondBackend();
    await expect(heldCards(a), 'window A\'s card stood after the window holding the terminal closed')
      .toHaveCount(0, { timeout: CLEARS_WITHIN });
    await typeLine(a, `Write-Output "${marker}-after"`);
    await expect.poll(() => readXtermContent(a), { timeout: 20_000, message: 'window A did not get its terminal back' })
      .toContain(`${marker}-after`);
  } finally {
    await windowB?.context.close().catch(() => undefined);
    stopSecondBackend();
    await contextA.close();
  }
});
