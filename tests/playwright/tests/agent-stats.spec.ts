// e2e: linux
import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, textarea, claudeChat, chatHeader } from '../fixtures';

/**
 * The agent stats strip: runtime, time blocked on you, tokens, tool calls — under the chat's
 * header, and compact on its dock card, from one tracker per chat (agent-stats.svelte.ts).
 * Driven by mock-claude.js, whose `result` records carry usage and whose `/permission` probe
 * makes one Write tool call and blocks the turn on the answer.
 */
const active = '.desktop-content:not(.hidden) ';

async function openClaude(page: Page) {
  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  await textarea(page).fill('/claude');
  await textarea(page).press('Enter');
  await expect(claudeChat(page)).toBeVisible({ timeout: 8_000 });
  await expect(chatHeader(page), 'no init from the CLI (is BEAGLE_CLAUDE_PATH the mock?)')
    .not.toContainText('Starting...', { timeout: 20_000 });
}

test.describe('agent stats', () => {
  test('the chat and its dock card show tokens, tool calls and time blocked on the user', async ({ page }) => {
    test.setTimeout(90_000);
    await openClaude(page);
    const input = page.locator(`${active}.claude-layer .input-area textarea`);
    const strip = page.locator(`${active}.claude-layer [data-testid="agent-stats"]`);

    await expect(input).toBeEnabled({ timeout: 10_000 });
    await input.fill('hello stats');
    await input.press('Enter');
    await expect(page.locator(`${active}.claude-layer .messages`)).toContainText('Echo: hello stats', { timeout: 30_000 });
    await expect(strip.locator('[data-stat="tokens"]'), 'the turn\'s usage was not counted').toContainText('↑');
    await expect(strip.locator('[data-stat="turns"]')).toHaveText('1 turn');

    // A tool call that waits on the user: counted as a tool, and the wait as the user's time.
    await input.fill('/permission');
    await input.press('Enter');
    const approve = page.locator(`${active}.claude-layer .permission-overlay .approve-btn`);
    await expect(approve).toBeVisible({ timeout: 15_000 });
    await expect(strip.locator('[data-stat="blocked"]'), 'the wait on the prompt is not shown while it lasts')
      .toBeVisible({ timeout: 5_000 });
    await page.waitForTimeout(1_200);
    await approve.click();
    await expect(page.locator(`${active}.claude-layer .messages`)).toContainText('PERMISSION: allow', { timeout: 15_000 });
    await expect(strip.locator('[data-stat="tools"]')).toContainText('1');
    await expect(strip.locator('[data-stat="blocked"]')).toContainText(/⏸ \ds/);
    await expect(strip.locator('[data-stat="turns"]')).toHaveText('2 turns');

    // Docked: the card carries the compact strip with the same numbers.
    await page.locator(`${active}.claude-layer`).getByTestId('chat-background').click();
    const card = page.locator('aside.dock-sidebar [data-testid="dock-card"][data-process-type="agent"]');
    await expect(card).toHaveCount(1, { timeout: 5_000 });
    await expect(card.locator('[data-testid="agent-stats"] [data-stat="tokens"]')).toContainText('↑');
    await expect(card.locator('[data-testid="agent-stats"] [data-stat="tools"]')).toContainText('1');
  });
});
