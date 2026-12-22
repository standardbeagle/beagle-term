// e2e: windows: not yet tried on Linux
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';

// What an ACP agent can do beyond chatting, end to end against the mock agent: a boolean setting
// in the header, a question asked mid-turn (elicitation), compaction shown as it happens with the
// Compact button that sends the agent's own /compact, and the turn's token counts.
// Each step also saves a screenshot under test-results/pr-shots/ for the PR.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;
const shot = (p: Page, name: string) =>
  acpChat(p).screenshot({ path: `test-results/pr-shots/${name}.png` }).catch(() => undefined);

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test.describe('/acp agent features', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  async function openAcp(p: Page) {
    await textarea(p).fill('/acp');
    await textarea(p).press('Enter');
    await expect(acpChat(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
    await expect(acpChatHeader(p)).not.toContainText('Starting...', { timeout: 20_000 });
    await expect(acpChatInput(p)).toBeEnabled({ timeout: 10_000 });
  }

  async function say(p: Page, text: string) {
    await expect(acpChatInput(p)).toBeEnabled({ timeout: 15_000 });
    await acpChatInput(p).fill(text);
    await acpChatInput(p).press('Enter');
  }

  test('a boolean setting the agent reports is a toggle in the header', async ({ localPage: page }) => {
    await openAcp(page);
    const toggle = acpChatHeader(page).locator('[data-testid="acp-setting-fast-mode"] input[type="checkbox"]');
    await expect(toggle, 'the fast-mode toggle was not shown').toBeVisible({ timeout: 10_000 });
    await expect(toggle).not.toBeChecked();
    await shot(page, 'settings-toggle');
    await toggle.check();
    // The agent answers with its full list; the header follows it.
    await expect(toggle).toBeChecked({ timeout: 10_000 });
  });

  test("the agent's question is asked in the chat and the answer reaches the agent", async ({ localPage: page }) => {
    await openAcp(page);
    await say(page, '/question');
    const card = acpChat(page).locator('[data-testid="acp-question"]');
    await expect(card, 'the question card did not appear').toBeVisible({ timeout: 15_000 });
    await expect(card).toContainText('Which color?');
    await shot(page, 'question-card');

    await card.getByText('Blue', { exact: true }).click();
    await card.locator('[data-testid="acp-question-submit"]').click();
    await expect(acpChatMessages(page)).toContainText('QUESTION: {"action":"accept","content":{"color":"Blue"}}', { timeout: 15_000 });
    await expect(card).toHaveCount(0);
  });

  test('Compact appears for an agent that offers /compact, and the compaction is shown', async ({ localPage: page }) => {
    await openAcp(page);
    const compact = acpChatHeader(page).locator('[data-testid="chat-compact"]');
    await expect(compact).toHaveCount(0);

    await say(page, '/commands');
    await expect(acpChatMessages(page)).toContainText('COMMANDS: sent', { timeout: 15_000 });
    await expect(compact, 'Compact did not appear once the agent advertised /compact').toBeVisible({ timeout: 10_000 });

    await compact.click();
    const line = acpChatMessages(page).locator('.message.system', { hasText: 'Conversation compacted' });
    await expect(line, 'the compaction was not shown').toHaveCount(1, { timeout: 15_000 });
    await expect(acpChatMessages(page)).not.toContainText('MOCK SUMMARY');

    // The turn's token counts come from its result.
    await expect(acpChat(page).locator('[data-stat="tokens"]')).toContainText('↑', { timeout: 10_000 });
    await shot(page, 'compaction-usage');
  });
});
