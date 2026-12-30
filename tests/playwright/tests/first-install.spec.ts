// e2e: linux
/**
 * The first connect to an SSH host that has no session server asks before anything is sent there. This backend sends
 * it unasked (BEAGLE_AUTO_REPLACE_SERVER), so the page's own socket answers for the host here; what the real backend
 * does on the host with each answer is covered by FirstInstallTests and RemoteBootstrapSequenceTests.
 */
import type { Page, WebSocketRoute } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { shoot } from '../fixtures/pictures';
import { closeAllSessions, resetAppState, runCommand, waitForSession, xtermContainer } from '../fixtures';

const HOST = 'first@install.invalid';
/** As the backend names it: the answers must go to this host, not to the address as typed. */
const KEY = `${HOST}:22`;
const SETUP = {
  kind: 'firstinstall', reason: 'the BeagleTerm helper is not installed', command: null, advice: null,
  terminal: ['ssh', HOST], sizeMb: 71
};

/** Answers for the host: each connect is refused with the question, until a yes; then it is held, "sending". */
async function hostWithoutHelper(page: Page) {
  const sent: string[] = [];
  let allowed = false;
  const reply = (ws: WebSocketRoute, type: string, payload: Record<string, unknown>) => ws.send(JSON.stringify({ type, payload }));
  await page.routeWebSocket(/\/ws$/, (ws) => {
    const server = ws.connectToServer();
    server.onMessage((m) => ws.send(m));
    ws.onMessage((m) => {
      const { type, payload } = JSON.parse(String(m)) as { type: string; payload?: Record<string, unknown> };
      const correlationId = payload?.correlationId;
      if (type === 'sm:connect' && String(m).includes('install.invalid')) {
        sent.push(allowed ? 'connect-after-yes' : 'connect');
        if (!allowed) {
          reply(ws, 'sm:error', { correlationId, error: `${HOST} needs setup`, setup: SETUP,
            connectionUri: payload!.connectionUri, connectionKey: KEY });
        }
      } else if (type === 'connection:allowInstall') {
        allowed = payload!.connectionKey === KEY;
        sent.push(type);
        const connectionKey = payload!.connectionKey;
        reply(ws, `${type}:result`, { correlationId, connectionKey, allowed });
        reply(ws, 'connection:stateChanged', {
          connectionKey, state: 'connecting', stage: 'upload', stageMessage: 'Sending 71 MB to the host…'
        });
      } else if (type === 'connection:plainSsh') {
        allowed = false;
        sent.push(type);
        // The real answer is the user's `ssh`; a shell of this computer stands in for the login shell it opens.
        reply(ws, `${type}:result`, {
          correlationId, connectionKey: payload!.connectionKey, cancelled: true, terminal: ['sh', '-c', 'echo plain-shell-here; sleep 60']
        });
      } else server.send(m);
    });
  });
  return sent;
}

test('a host without the helper is asked about, and both answers do what they say', async ({ browser }) => {
  test.setTimeout(120_000);
  const context = await browser.newContext();
  const page = await context.newPage();
  try {
    const sent = await hostWithoutHelper(page);
    await waitForSession(page, '/?auto-session');
    await resetAppState(page);
    await runCommand(page, `/workspace ${HOST}`);

    const card = page.locator('.desktop-content:not(.hidden)').getByTestId('first-install-card');
    await expect(card).toBeVisible({ timeout: 30_000 });
    await expect(card).toContainText('71 MB');
    await expect(page.getByText('Connection failed')).toHaveCount(0);
    const send = card.getByTestId('first-install-send');
    const plain = card.getByTestId('first-install-plain');
    for (const width of [390, 1440]) {
      await page.setViewportSize({ width, height: 844 });
      await expect(send).toBeInViewport({ ratio: 1 });
      await expect(plain).toBeInViewport({ ratio: 1 });
      // Neither answer is the bigger one.
      await expect.poll(async () => {
        const [a, b] = [await send.boundingBox(), await plain.boundingBox()];
        return Math.abs(a!.width - b!.width);
      }).toBeLessThan(2);
      await shoot(page, `first-install-${width}`);
    }
    expect(sent.filter((s) => s !== 'connect'), 'an answer was given for the user').toEqual([]);

    await send.click();
    const sending = page.locator('.desktop-content:not(.hidden)').getByTestId('first-install-sending');
    await expect(sending).toContainText('Sending 71 MB', { timeout: 15_000 });
    await expect(card).toHaveCount(0);
    await expect.poll(() => sent.slice(-2)).toEqual(['connection:allowInstall', 'connect-after-yes']);
    await shoot(page, 'first-install-sending');

    await sending.getByTestId('first-install-switch').click();
    await expect(xtermContainer(page).last()).toContainText('plain-shell-here', { timeout: 30_000 });
    expect(sent.at(-1)).toBe('connection:plainSsh');
    await shoot(page, 'first-install-plain');
    await expect(page.getByText('Connection failed')).toHaveCount(0);
  } finally {
    await context.close();
    // The desktop's console still points at the made-up host: the next spec's commands would go there.
    await closeAllSessions();
  }
});
