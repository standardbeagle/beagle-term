// e2e: linux
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, acpChat, acpChatHeader, acpChatMessages, acpChatInput } from '../fixtures';

// The one-shot templates (/summarize, /explain, ...) in an agent chat, against the mock ACP agent,
// which echoes the prompt it received: the agent gets the expanded request, the chat shows the
// line as typed.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('one-shot templates in /acp', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  async function openAcp(p: Page) {
    await textarea(p).fill('/acp');
    await textarea(p).press('Enter');
    await expect(acpChat(p)).toBeVisible({ timeout: 8_000 });
    await expect(acpChatHeader(p)).not.toContainText('Starting...', { timeout: 20_000 });
    await expect(acpChatInput(p)).toBeEnabled({ timeout: 10_000 });
  }

  test('a template is offered, sent expanded and shown as typed', async ({ localPage: page }) => {
    await openAcp(page);
    await acpChatInput(page).fill('/sum');
    await expect(acpChat(page).locator('.slash-popover')).toContainText('/summarize', { timeout: 5_000 });
    await acpChat(page).screenshot({ path: 'test-results/pr-shots/one-shot-menu.png' }).catch(() => undefined);

    await acpChatInput(page).fill('/explain ENOENT');
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText('Echo: You are a clear technical explainer', { timeout: 15_000 });
    await expect(acpChatMessages(page).locator('.message.user').last()).toContainText('/explain ENOENT');
    await acpChat(page).screenshot({ path: 'test-results/pr-shots/one-shot-answer.png' }).catch(() => undefined);
  });
});
