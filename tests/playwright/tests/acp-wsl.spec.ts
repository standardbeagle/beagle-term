// e2e: windows: drives WSL
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  resetAppState,
  closeAllSessions,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
  acpChatCloseBtn,
  getDefaultWslDistro,
  checkWslFixture,
  checkWslAcpAgent,
  isWindows,
} from '../fixtures';

// `/acp <cli>` on a WSL workspace runs the agent ON the WSL host, via the session server
// there. That server is a daemon started through a non-interactive `wsl.exe` invocation, so
// its PATH is not the user's: a CLI installed by a script that appends to ~/.bashrc (opencode
// puts itself in ~/.opencode/bin that way) is invisible to it, and the agent fails to launch
// on a machine where the user runs it daily. AgentExecutableResolver closes that gap; this is
// the test that proves it against a real agent rather than a mock.
test.describe.configure({ mode: 'serial' });

const AGENT = 'opencode';

test.describe('/acp on a WSL session', () => {
  let wslContext: BrowserContext;
  let wslPage: Page;
  let distro: string | null = null;
  let wslAvailable = false;
  let agentInstalled = false;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) return;
    wslAvailable = await checkWslFixture();
    if (wslAvailable) distro = await getDefaultWslDistro();
    if (!wslAvailable || !distro) return;

    // Genuine fixture check: is the agent installed on the WSL host at all? Deliberately
    // probes the INTERACTIVE shell, because that is the only place a ~/.bashrc export shows
    // up — checking a login shell would report "not installed" for a working install and
    // skip the very case this file exists to cover.
    agentInstalled = await checkWslAcpAgent(AGENT);

    // A fresh page restores every desktop earlier specs left (acp-ssh's SSH one among them) and
    // resetAppState keeps the first, which would run this /acp on the wrong host. Start from none.
    await closeAllSessions();
    wslContext = await browser.newContext();
    wslPage = await wslContext.newPage();
    try {
      await waitForSession(wslPage, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
    } catch {
      await wslContext.close();
      wslContext = undefined!;
      wslPage = undefined!;
      wslAvailable = false;
    }
  });

  test.afterAll(async () => {
    await wslContext?.close();
    // Its WSL desktop lives on the distro's daemon; leave the next page none to restore.
    if (wslContext) await closeAllSessions();
  });

  test.beforeEach(async () => {
    test.skip(!isWindows || !wslAvailable || !distro, 'WSL not available');
    test.skip(!agentInstalled, `${AGENT} is not installed in the WSL distro`);
    await resetAppState(wslPage);
  });

  test(`/acp ${AGENT} launches the agent on the WSL host`, async () => {
    test.setTimeout(120_000);

    await textarea(wslPage).fill(`/acp ${AGENT}`);
    await textarea(wslPage).press('Enter');

    await expect(acpChat(wslPage), 'ACP panel did not open').toBeVisible({ timeout: 10_000 });
    await expect(acpChatHeader(wslPage)).toContainText(AGENT);

    // The specific regression: a PATH miss surfaces here as "Failed to start ACP agent".
    // Assert on it directly so the failure names its own cause.
    await expect(
      acpChatMessages(wslPage),
      `${AGENT} could not be launched on the WSL host — most likely its bin directory is ` +
      `absent from the daemon PATH (see AgentExecutableResolver)`
    ).not.toContainText(/failed to start|not found/i, { timeout: 15_000 });

    await expect(
      acpChatHeader(wslPage),
      `${AGENT} never completed the ACP handshake on the WSL host`
    ).not.toContainText('Starting...', { timeout: 90_000 });

    await expect(acpChatInput(wslPage)).toBeEnabled({ timeout: 15_000 });

    await acpChatCloseBtn(wslPage).click();
    await expect(acpChat(wslPage)).not.toBeVisible({ timeout: 5_000 });
  });
});
