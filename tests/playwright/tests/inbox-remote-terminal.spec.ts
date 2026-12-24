// e2e: linux
/**
 * A terminal on ANOTHER host, in a session this window never connected to, has a dialog open: what the backlog leaves
 * when it starts an agent there and the agent stops at a sign-in. Its Inbox entry says so and opens it, with the
 * keyboard in it. Pressing it used to do nothing but advise a new tab, which could not help: a new tab is a new session.
 *
 * The program is a few lines of sh: no agent may run here (inbox-asks.spec.ts says why).
 */
import { randomUUID } from 'node:crypto';
import type { Page, TestInfo } from '@playwright/test';
import { test, expect } from '@playwright/test';
import { addDesktop, checkSshFixture, checkWorkspaceServer, closeAllSessions, desktopSidebar, sshFixtureSkipReason, tabs, waitForSession } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

const HOST = 'workspace://testuser@beagle-test-ssh';
const ACTIVE = '.desktop-content:not(.hidden)';

let page: Page | undefined;
test.afterEach(async () => {
  await page?.context().close();
  page = undefined;
  await closeAllSessions();
});

/**
 * Starts the program on the host in a session of its own, connected over the raw bus so that no store of this page
 * learns it, and records it on no desktop. Returns the terminal's id and its session's.
 */
async function spawnInOwnSession(page: Page, uri: string, script: string): Promise<{ processId: string; sessionManagerId: string }> {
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
    const connected = await ask('sm:connect', 'sm:connected', { connectionKind: 'ssh', connectionUri: uri, sessionKey: crypto.randomUUID() });
    const sessionManagerId = String(connected.sessionManagerId);
    const spawned = await ask('process:spawn', 'process:spawned',
      { sessionManagerId, command: 'sh', args: ['-c', script], cols: 100, rows: 30, usePty: true });
    return { processId: String(spawned.processId ?? spawned.sessionId), sessionManagerId };
  }, { uri, script });
}

async function shoot(page: Page, info: TestInfo, name: string): Promise<void> {
  const path = info.outputPath(`${name}.png`);
  await page.screenshot({ path });
  await info.attach(name, { path, contentType: 'image/png' });
}

test('an entry for a terminal on another host, in a session this window does not have, opens it with the keyboard in it', async ({ browser }, info) => {
  test.skip(!(await checkSshFixture()) || !(await checkWorkspaceServer()), sshFixtureSkipReason());
  test.setTimeout(300_000);
  await closeAllSessions();
  page = await (await browser.newContext({ viewport: { width: 1400, height: 900 } })).newPage();
  await installBackendSocketSeam(page);
  await waitForSession(page, '/?auto-session');
  // Connected to the host, and looking at a desktop of this computer.
  await addDesktop(page, HOST, 120_000);
  await tabs(page).nth(0).click();
  await expect(tabs(page).nth(0)).toHaveClass(/active/);

  const token = randomUUID().slice(0, 8);
  const msg = Buffer.from('dialog open').toString('base64');
  const { processId, sessionManagerId } = await spawnInOwnSession(page, HOST, [
    `printf '\\033]7501;state=blocked:app=signer:msg=${msg}\\033\\\\'`,
    `printf 'STAND-IN ${token} on %s\\r\\n' "$(uname -n)"`,
    'read answer',
    `printf '\\033]7501;state=working:app=signer\\033\\\\ANSWERED:%s\\r\\n' "$answer"`,
    'sleep 600',
  ].join('; '));
  const known = await page.evaluate(async (id) => {
    const m = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as { sessionManagerStore: { getSessionManager(id: string): unknown } };
    return !!m.sessionManagerStore.getSessionManager(id);
  }, sessionManagerId);
  expect(known, 'the page must not know the terminal\'s session, or this proves nothing').toBe(false);

  await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
  const card = desktopSidebar(page).locator('[data-testid="inbox-needs"] [data-kind="unplaced"]')
    .filter({ hasText: 'A dialog is open in this terminal' });
  await expect(card, 'the Inbox never raised it').toHaveCount(1, { timeout: 60_000 });
  await shoot(page, info, 'remote-entry');

  // By keyboard: the entry's button has the focus and Enter presses it, as a mouse or a finger would.
  await card.getByTestId('inbox-act').focus();
  await page.keyboard.press('Enter');
  const terminal = page.locator(`${ACTIVE} .xterm`).filter({ hasText: `STAND-IN ${token}` });
  await expect(terminal, 'the terminal never came on screen').toHaveCount(1, { timeout: 60_000 });
  await expect(terminal.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 10_000 });
  await expect(terminal, 'opening it answered it').not.toContainText('ANSWERED');
  await shoot(page, info, 'remote-terminal-open');

  await page.keyboard.type('yes');
  await page.keyboard.press('Enter');
  await expect(terminal).toContainText('ANSWERED:yes', { timeout: 15_000 });
  await expect(card).toHaveCount(0, { timeout: 30_000 });

  // It is one terminal, on this desktop, and its host is recorded with it: a reload brings it back from there.
  await waitForLayoutPersisted(page);
  await page.goto('/');
  await expect(page.locator('.xterm').filter({ hasText: `STAND-IN ${token}` })).toHaveCount(1, { timeout: 120_000 });
  const again = await page.evaluate(async (id) => {
    const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { locateDaemonProcess(id: string): unknown } };
    return !!m.desktopStore.locateDaemonProcess(id);
  }, processId);
  expect(again).toBe(true);
});
