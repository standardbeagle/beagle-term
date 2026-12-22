// e2e: linux
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  resetAppState,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
  acpChatCloseBtn,
  localAcpAgentInstalled,
  checkSshFixture,
  runCommand,
  executionOutput,
} from '../fixtures';

// `/acp <cli>` against a real agent, on the LOCAL session and over SSH.
//
// The local case is not redundant with acp.spec.ts: that one runs the mock agent, which is
// always on PATH because it is invoked as `node <path>`. This one runs an agent installed the
// way users install them — into a directory the backend process never inherited. On Windows
// %USERPROFILE%\.opencode\bin is in the User PATH but not the process PATH, because a process
// takes its PATH at creation and the install came later. See AgentExecutableResolver.
test.describe.configure({ mode: 'serial' });

const AGENT = 'opencode';

test.describe(`/acp ${AGENT} on the local session`, () => {
  const installed = localAcpAgentInstalled(AGENT);

  test.beforeEach(async ({ localPage }) => {
    test.skip(!installed, `${AGENT} is not installed on this host`);
    await resetAppState(localPage);
  });

  test(`launches ${AGENT} from a directory outside the inherited PATH`, async ({ localPage: page }) => {
    test.setTimeout(120_000);

    await textarea(page).fill(`/acp ${AGENT}`);
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 10_000 });
    await expect(acpChatHeader(page)).toContainText(AGENT);

    await expect(
      acpChatMessages(page),
      `${AGENT} could not be launched — its bin directory is most likely absent from the ` +
      `backend's inherited PATH (see AgentExecutableResolver)`
    ).not.toContainText(/failed to start|not found/i, { timeout: 15_000 });

    await expect(
      acpChatHeader(page),
      `${AGENT} never completed the ACP handshake`
    ).not.toContainText('Starting...', { timeout: 90_000 });

    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5_000 });
  });
});
