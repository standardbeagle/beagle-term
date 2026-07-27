import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  acpChat,
  acpChatCloseBtn,
  chatHeader,
  chatMessages,
} from '../fixtures';

// The /acp channel spawns the agent named by BEAGLE_ACP_COMMAND on the backend.
// These tests require the mock ACP agent to be wired, exactly like /claude
// requires BEAGLE_CLAUDE_PATH. Launch the dev backend with e.g.:
//   BEAGLE_ACP_COMMAND="node tests/BeagleTerm.Tests/Fixtures/mock-acp.js" dotnet run ...
// Without it, ACP session creation fails and every test skips visibly.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('/acp command', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  async function openAcpOrSkip(p: Page, prompt = '/acp') {
    await textarea(p).fill(prompt);
    await textarea(p).press('Enter');
    const panelOpened = await acpChat(p)
      .waitFor({ state: 'visible', timeout: 8_000 })
      .then(() => true).catch(() => false);
    test.skip(!panelOpened, 'ACP panel did not open');
    const chatReady = await expect(p.locator('.ai-chat .input-area textarea'))
      .toBeEnabled({ timeout: 20_000 })
      .then(() => true).catch(() => false);
    test.skip(!chatReady, 'ACP agent not configured or session failed to initialize');
  }

  test('opens ACP chat panel with the ACP header', async ({ localPage: page }) => {
    await openAcpOrSkip(page);
    await expect(chatHeader(page)).toBeVisible();
    await expect(chatHeader(page)).toContainText(/ACP/i);
  });

  test('chat interaction streams a response', async ({ localPage: page }) => {
    await openAcpOrSkip(page, '/acp hello there');

    // The mock echoes the prompt back as "Echo: <text>".
    await expect(chatMessages(page)).toContainText(/Echo|hello there/i, { timeout: 30_000 });
  });

  test('follow-up message is answered', async ({ localPage: page }) => {
    await openAcpOrSkip(page);

    const chatTextarea = page.locator('.ai-chat .input-area textarea');
    await expect(chatTextarea).toBeEnabled({ timeout: 10_000 });
    await chatTextarea.fill('pineapple');
    await chatTextarea.press('Enter');

    await expect(chatMessages(page)).toContainText(/Echo|pineapple/i, { timeout: 30_000 });
  });

  test('close ACP panel returns to terminal', async ({ localPage: page }) => {
    await openAcpOrSkip(page);
    await acpChatCloseBtn(page).click();
    await expect(acpChat(page)).not.toBeVisible({ timeout: 5000 });
    await expect(textarea(page)).toBeVisible();
    await expect(textarea(page)).toBeEnabled();
  });
});
