import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  acpChat,
  acpChatCloseBtn,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';

// The /acp channel attaches a two-way ACP pipe to whichever CLI is named after the command.
// These tests need a deterministic agent on the other end, so they run against the mock ACP
// agent named by BEAGLE_ACP_COMMAND — exactly as the /claude specs need BEAGLE_CLAUDE_PATH.
// Launch the dev backend with e.g.:
//   BEAGLE_ACP_COMMAND="node tests/BeagleTerm.Tests/Fixtures/mock-acp.js" dotnet run ...
//
// That variable being unset is a fixture gap and may skip. Nothing after it may: every
// assertion below fails loudly. The previous version of this file fed each failed assertion
// to test.skip(), so a broken /acp reported as "agent not configured" and the channel went
// unverified — the same defect that hid the /claude regression for months.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('/acp command', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  /** Opens an ACP session and waits until the agent has completed the ACP handshake. */
  async function openAcp(p: Page, command = '/acp') {
    await textarea(p).fill(command);
    await textarea(p).press('Enter');

    await expect(acpChat(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });

    // The panel starts at "Starting..." and only leaves it once acp:created arrives, i.e.
    // after initialize + session/new have both succeeded. Assert on the status directly so a
    // failed handshake reports as a failed handshake.
    await expect(
      acpChatHeader(p),
      'ACP agent never left "Starting..." — the handshake did not complete'
    ).not.toContainText('Starting...', { timeout: 20_000 });

    await expect(
      acpChatInput(p),
      'ACP chat input never became enabled'
    ).toBeEnabled({ timeout: 10_000 });
  }

  test('opens ACP chat panel with the ACP header', async ({ localPage: page }) => {
    await openAcp(page);
    await expect(acpChatHeader(page)).toBeVisible();
    await expect(acpChatHeader(page)).toContainText(/ACP/i);
  });

  test('chat interaction streams a response', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('hello there');
    await acpChatInput(page).press('Enter');

    // The mock echoes the prompt back as "Echo: <text>".
    await expect(
      acpChatMessages(page),
      'the agent produced no response to the first message'
    ).toContainText(/Echo|hello there/i, { timeout: 30_000 });
  });

  test('follow-up message is answered', async ({ localPage: page }) => {
    await openAcp(page);

    await acpChatInput(page).fill('pineapple');
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText(/Echo|pineapple/i, { timeout: 30_000 });

    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
    await acpChatInput(page).fill('second question');
    await acpChatInput(page).press('Enter');
    await expect(
      acpChatMessages(page),
      'the session did not survive to a second turn'
    ).toContainText(/second question/i, { timeout: 30_000 });
  });

  // The point of `/acp <cli>`: the text after the command names the CLI the pipe attaches to.
  // It used to be parsed as an initial *prompt* and dropped at three separate frontend layers,
  // so `/acp opencode` silently ran the default agent and sent it the word "opencode".
  test('names the agent from the text after /acp', async ({ localPage: page }) => {
    // Name the mock explicitly rather than relying on the BEAGLE_ACP_COMMAND fallback: that is
    // what proves `command` survived the trip to the backend.
    await openAcp(page, `/acp ${ACP_MOCK}`);

    // The header carries the CLI name, so a session started against the wrong agent is visible.
    const agentName = ACP_MOCK!.trim().split(/\s+/)[0].split(/[\\/]/).pop()!.replace(/\.\w+$/, '');
    await expect(
      acpChatHeader(page),
      `header should name the agent that was launched (${agentName})`
    ).toContainText(new RegExp(agentName, 'i'));

    await acpChatInput(page).fill('ping');
    await acpChatInput(page).press('Enter');
    await expect(
      acpChatMessages(page),
      'the explicitly named agent did not respond'
    ).toContainText(/Echo|ping/i, { timeout: 30_000 });
  });

  test('an unknown agent reports an error instead of hanging', async ({ localPage: page }) => {
    await textarea(page).fill('/acp beagle-no-such-acp-agent');
    await textarea(page).press('Enter');

    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });

    // A CLI that cannot be launched must surface as an error. Sitting on "Starting..." forever
    // is the failure mode this whole exercise exists to prevent.
    await expect(
      acpChatHeader(page),
      'a launch failure left the panel hanging with no error in the status'
    ).toContainText(/error|failed|exited/i, { timeout: 30_000 });

    // ...and the reason reaches the transcript, not just a one-word status.
    await expect(
      acpChatMessages(page),
      'the launch failure gave no explanation'
    ).toContainText(/failed to start|not found|exited/i, { timeout: 10_000 });

    // The header still names the agent that failed, so the user can see which one it was.
    await expect(acpChatHeader(page)).toContainText('beagle-no-such-acp-agent');
  });

  test('close ACP panel returns to terminal', async ({ localPage: page }) => {
    await openAcp(page);
    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5000 });
    await expect(textarea(page)).toBeVisible();
    await expect(textarea(page)).toBeEnabled();
  });
});
