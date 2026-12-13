/**
 * A /claude chat hands over to a terminal and comes back (design §4.5, D8), against the mock CLI
 * (`fixtures/mock-claude.js`): in a terminal, with neither stream-json nor --print, the mock runs a line-mode
 * stand-in for the interactive CLI — it names the conversation it resumed, echoes each line ("You said: …"),
 * answers /rewind and exits on /exit.
 *
 * What it proves through the real window: "Open in terminal" ends the chat's CLI and opens `claude --resume`
 * beside the chat; the chat shows "Continuing in a terminal" with Back to chat disabled while the terminal
 * lives; once the terminal exits Back to chat is enabled, and the chat comes back with its transcript and
 * continues the same conversation.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState, textarea, claudeChat, chatHeader, chatMessages, typeInXterm, readXtermContent
} from '../fixtures';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function openClaude(p: Page) {
  await textarea(p).fill('/claude');
  await textarea(p).press('Enter');
  await expect(claudeChat(p), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(chatHeader(p), 'the CLI never sent its init').not.toContainText('Starting...', { timeout: 20_000 });
  await expect(p.locator('.input-area textarea'), 'Claude chat input never became enabled').toBeEnabled({ timeout: 10_000 });
}

async function say(p: Page, text: string) {
  const input = claudeChat(p).locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 10_000 });
  await input.fill(text);
  await input.press('Enter');
}

const openInTerminal = (p: Page) => claudeChat(p).getByTestId('claude-open-terminal');
const backToChat = (p: Page) => claudeChat(p).getByTestId('restart-recovered');

test('hands over to a terminal for /rewind and comes back', async ({ localPage: page }) => {
  await openClaude(page);
  await say(page, 'before-terminal');
  await expect(chatMessages(page)).toContainText('Echo: before-terminal', { timeout: 15_000 });

  await expect(openInTerminal(page), 'Open in terminal is enabled once the conversation exists').toBeEnabled({ timeout: 10_000 });
  await openInTerminal(page).click();

  // The chat stands aside with its notice; Back to chat waits for the terminal.
  await expect(claudeChat(page)).toContainText('Continuing in a terminal', { timeout: 20_000 });
  await expect(backToChat(page)).toHaveText('Back to chat');
  await expect(backToChat(page)).toBeDisabled();

  // The terminal beside the chat resumed the same conversation.
  await expect.poll(() => readXtermContent(page), { timeout: 20_000, message: 'the terminal resumed the conversation' })
    .toContain('(resumed)');
  await typeInXterm(page, '/rewind');
  await expect.poll(() => readXtermContent(page), { timeout: 10_000 }).toContain('Rewound');
  await typeInXterm(page, '/exit');

  // The daemon says the terminal exited: Back to chat is enabled.
  await expect(backToChat(page), 'Back to chat after the terminal exited').toBeEnabled({ timeout: 20_000 });
  await backToChat(page).click();

  // The chat is back, with its transcript, and the conversation goes on.
  await expect(chatMessages(page)).toContainText('Echo: before-terminal', { timeout: 20_000 });
  await expect(chatMessages(page)).toContainText('Continued in a terminal', { timeout: 20_000 });
  await expect(chatMessages(page)).not.toContainText('could not resume the conversation');
  await say(page, 'after-terminal');
  await expect(chatMessages(page)).toContainText('Echo: after-terminal', { timeout: 15_000 });
});
