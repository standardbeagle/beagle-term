// e2e: windows: not yet tried on Linux
/**
 * A window hears every host it is connected to, because it is connected and not because a tab is there
 * (AGENTS.md, "A window hears every host it is connected to"): a window whose only tab is on an SSH host shows the question a program on this
 * computer asks, also one asked before the page loaded, and the user's answer reaches that program.
 *
 * The program is an operation of this computer's own session server, started with bctl from outside the window, so
 * nothing of it is on a desktop. Each order of connects, reloads and drops is the model's
 * (tests/Statewalk/models/window-subscription.kdl); this shows the page and two daemons together.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { checkSshFixture, checkWorkspaceServer, closeAllSessions, desktopSidebar, isWindows, sshFixtureSkipReason, waitForSession } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';
import { E2E_INSTANCE } from '../fixtures/remote-layout';
import { pickOption } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const HOST = 'workspace://testuser@beagle-test-ssh';

/** Asks, waits for the answer, and writes both to `said` beside it. */
const ASKER = `
const { execFileSync } = require('node:child_process');
const { appendFileSync } = require('node:fs');
const [bctl, said, title] = process.argv.slice(2);
const say = (line) => appendFileSync(said, line + '\\n');
const run = (...args) => execFileSync(bctl, args, { encoding: 'utf8' }).trim();
try {
  const id = run('notice', 'post', '--kind', 'action', '--title', title, '--summary', 'The build is ready.', '--option', 'ship=Ship it', '--option', 'hold=Hold it');
  say('asked');
  say('heard ' + run('notice', 'wait', id, '--timeout', '10m'));
} catch (e) { say('failed ' + (e.stderr || e.message)); }
`;

let dir = '';
let bctl = '';
let ready = false;
const operations: string[] = [];

/** bctl against this computer's e2e session server, not as a terminal of it. */
function run(...args: string[]): string {
  const { BEAGLE_PROCESS_TOKEN: _t, BEAGLE_PROCESS_ID: _p, ...env } = process.env;
  return execFileSync(bctl, args, {
    encoding: 'utf8', timeout: 60_000, stdio: 'pipe',
    env: { ...env, BEAGLETERM_INSTANCE: E2E_INSTANCE, UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e' }
  });
}

/** Starts a program on this computer that asks `title`; resolves once it has asked. */
async function ask(title: string): Promise<() => string> {
  const file = join(dir, `said-${randomUUID().slice(0, 8)}`);
  const said = () => { try { return readFileSync(file, 'utf8'); } catch { return ''; } };
  operations.push((JSON.parse(run('op', 'start', '--', process.execPath, join(dir, 'ask.cjs'), bctl, file, title)) as { operationId: string }).operationId);
  await expect.poll(said, { timeout: 60_000, message: 'the program on this computer never asked' }).toContain('asked');
  return said;
}

/** The window with its only tab on the SSH host, loaded with nothing of this computer on it. */
async function openOnHostOnly(page: Page): Promise<void> {
  await closeAllSessions();
  await installBackendSocketSeam(page);
  await waitForSession(page, `/?auto-session=${encodeURIComponent(HOST)}`);
  await waitForLayoutPersisted(page);
  await load(page);
}

async function load(page: Page): Promise<void> {
  await page.goto('/');
  await waitForRestoreSettled(page, 120_000);
  const here = await page.evaluate(async () => {
    const m = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as { sessionManagerStore: { managersOn(key: string): unknown[] } };
    return m.sessionManagerStore.managersOn('local').length;
  });
  expect(here, 'the window has a session on this computer, so this would prove nothing').toBe(0);
}

async function openFromInbox(page: Page, title: string): Promise<void> {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  const item = desktopSidebar(page).getByTestId('inbox-lens').getByText(title).first();
  await expect(item, 'the question of a program on this computer never reached the window').toBeVisible({ timeout: 30_000 });
  await item.click();
}

async function answer(page: Page, title: string, choice: string): Promise<void> {
  const card = page.locator('[data-testid="post-card"]').filter({ hasText: title }).first();
  await expect(card).toBeVisible({ timeout: 15_000 });
  await pickOption(card.locator(`[data-testid="post-question"] [data-option="${choice}"]`));
  await card.getByTestId('post-send').click();
}

test.beforeAll(async () => {
  ready = (await checkSshFixture()) && (await checkWorkspaceServer());
  if (!ready) return;
  test.setTimeout(240_000);
  dir = mkdtempSync(join(e2eTmpdir(), 'beagle-hears-'));
  bctl = join(dir, isWindows ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe' });
  writeFileSync(join(dir, 'ask.cjs'), ASKER);
});

test.afterEach(async () => {
  for (const id of operations.splice(0)) { try { run('op', 'cancel', id); } catch { /* it ended by itself */ } }
  await closeAllSessions().catch(() => {});
});

test.afterAll(() => {
  if (dir) rmSync(dir, { recursive: true, force: true });
});

test('a window with a tab on another host only shows a question asked on this computer, and its answer arrives', async ({ page }) => {
  test.skip(!ready, sshFixtureSkipReason());
  test.setTimeout(420_000);
  await openOnHostOnly(page);
  const token = randomUUID().slice(0, 6);

  // Asked while the window is open.
  const first = `Ship build ${token}?`;
  const heardFirst = await ask(first);
  await openFromInbox(page, first);
  await answer(page, first, 'hold');
  await expect.poll(heardFirst, { timeout: 30_000, message: 'the program never heard the answer' }).toContain('heard hold');

  // Asked before the page loaded: it is caught up from the stored list.
  await page.goto('about:blank');
  const second = `Publish build ${token}?`;
  const heardSecond = await ask(second);
  await load(page);
  await openFromInbox(page, second);
  await answer(page, second, 'ship');
  await expect.poll(heardSecond, { timeout: 30_000, message: 'the program never heard the answer' }).toContain('heard ship');
});
