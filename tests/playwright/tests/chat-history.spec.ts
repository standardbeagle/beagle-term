// e2e: linux
/**
 * A chat of more than 8 MB, in both agent panels: after a reload its end is there at once, and scrolling up brings the rest, the
 * first message included, out of the record the session server keeps (its archive too: 8 MB is what stays in the live file).
 */
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, acpChat, acpChatHeader, acpChatMessages, acpChatInput, claudeChat, chatHeader, chatMessages } from '../fixtures';
import { waitForLayoutPersisted } from '../fixtures/layout-signals';

const TURNS = 12;
const TURN_KB = 900;

interface Panel { command: string; chat(p: Page): Locator; header(p: Page): Locator; messages(p: Page): Locator; input(p: Page): Locator }

const panels: Record<string, Panel> = {
  '/claude': { command: '/claude', chat: claudeChat, header: chatHeader, messages: chatMessages, input: (p) => claudeChat(p).locator('.input-area textarea') },
  '/acp': { command: '/acp', chat: acpChat, header: acpChatHeader, messages: acpChatMessages, input: acpChatInput }
};

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

for (const [name, panel] of Object.entries(panels)) {
  test(`${name}: a chat of more than 8 MB is read back to its first message after a reload`, async ({ localPage: page }) => {
    test.skip(name === '/acp' && !process.env.BEAGLE_ACP_COMMAND, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');
    test.setTimeout(180_000);
    await textarea(page).fill(panel.command);
    await textarea(page).press('Enter');
    await expect(panel.chat(page)).toBeVisible({ timeout: 8_000 });
    await expect(panel.header(page), 'the agent never answered').not.toContainText('Starting...', { timeout: 20_000 });

    const messages = panel.messages(page);
    for (let n = 1; n <= TURNS; n++) {
      await expect(panel.input(page)).toBeEnabled({ timeout: 20_000 });
      await panel.input(page).fill(`/bulk ${TURN_KB} ${n}`);
      await panel.input(page).press('Enter');
      await expect(messages).toContainText(`Bulk ${n} done.`, { timeout: 30_000 });
    }

    await waitForLayoutPersisted(page);
    await page.reload();
    await expect(messages, 'the end of the chat is there first').toContainText(`Bulk ${TURNS} done.`, { timeout: 30_000 });

    const prompts = messages.locator('.message.user');
    const first = prompts.filter({ hasText: new RegExp(`/bulk ${TURN_KB} 1(?!\\d)`) });
    await messages.hover();
    await expect(async () => {
      await page.mouse.wheel(0, -4_000);
      await expect(first).toBeVisible({ timeout: 500 });
    }).toPass({ timeout: 60_000 });

    await expect(page.getByTestId('chat-older'), 'nothing is left to read').toHaveCount(0);
    const said = (await prompts.allInnerTexts()).map((t) => /\/bulk \d+ (\d+)/.exec(t)?.[1]).filter(Boolean).map(Number);
    expect(said, 'each once, in order').toEqual(Array.from({ length: TURNS }, (_, i) => i + 1));
  });
}
