// e2e: windows: not yet tried on Linux
/**
 * The daemon-owned prompt queue of a /claude chat (design §6.1, D2b), against the mock CLI
 * (`fixtures/mock-claude.js`): `/slow <ms>` holds a turn open and ends it normally, `/hang` holds one
 * only an interrupt ends, `/fail` ends one with an error result.
 *
 * What it proves through the real window: Enter mid-turn queues (a chip, a count), the DAEMON sends the
 * queued prompt when the turn's result arrives (shown as the user's message, answered by the CLI);
 * Ctrl+Enter interrupts the running turn and sends once it has ended; a failed turn pauses the queue
 * until Continue; and the queue is still there after a reload (the daemon holds it, not the page).
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, claudeChat, chatHeader, chatMessages } from '../fixtures';
import { waitForLayoutPersisted, countAttachments } from '../fixtures/layout-signals';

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

async function say(p: Page, text: string, modifier?: 'Control') {
  const input = claudeChat(p).locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 10_000 });
  await input.fill(text);
  await input.press(modifier ? `${modifier}+Enter` : 'Enter');
}

const chips = (p: Page) => claudeChat(p).getByTestId('chat-queue-item');
const stop = (p: Page) => claudeChat(p).getByTestId('chat-stop');

test('Enter mid-turn queues; the daemon sends it when the turn ends', async ({ localPage: page }) => {
  await openClaude(page);

  await say(page, '/slow 4000');
  await expect(stop(page), 'the slow turn never showed as running').toBeVisible({ timeout: 15_000 });

  await say(page, 'queued-one');
  await expect(chips(page), 'the queued prompt is a chip').toHaveCount(1, { timeout: 10_000 });
  await expect(chips(page).first()).toContainText('queued-one');
  await expect(claudeChat(page).getByTestId('chat-queued-count')).toContainText('1 queued');
  // Not written to the CLI while the turn runs.
  await expect(chatMessages(page)).not.toContainText('Echo: queued-one');

  await expect(chatMessages(page), 'the slow turn ends').toContainText('Slow: done', { timeout: 15_000 });
  await expect(chatMessages(page), 'the daemon sent the queued prompt').toContainText('Echo: queued-one', { timeout: 15_000 });
  await expect(chips(page)).toHaveCount(0);
  await expect(claudeChat(page).getByTestId('chat-queued-count')).toHaveCount(0);
  // The sent prompt shows as the user's own message, before its answer.
  const text = await chatMessages(page).innerText();
  expect(text.indexOf('queued-one')).toBeLessThan(text.indexOf('Echo: queued-one'));
});

test('Ctrl+Enter interrupts the turn and sends once it has ended', async ({ localPage: page }) => {
  await openClaude(page);

  await say(page, '/hang');
  await expect(stop(page), 'the hanging turn never showed as running').toBeVisible({ timeout: 15_000 });

  await say(page, 'urgent', 'Control');
  await expect(chatMessages(page), 'the interrupting prompt was sent and answered').toContainText('Echo: urgent', { timeout: 20_000 });
  await expect(chips(page)).toHaveCount(0);
  await expect(claudeChat(page).getByTestId('chat-queue-paused')).toHaveCount(0);
});

test('a failed turn pauses the queue until Continue', async ({ localPage: page }) => {
  await openClaude(page);

  await say(page, '/slow 3000');
  await expect(stop(page)).toBeVisible({ timeout: 15_000 });
  await say(page, '/fail');
  await say(page, 'after-failure');
  await expect(chips(page)).toHaveCount(2, { timeout: 10_000 });

  await expect(claudeChat(page).getByTestId('chat-queue-paused'), 'the failed turn paused the queue')
    .toBeVisible({ timeout: 20_000 });
  await expect(chips(page)).toHaveCount(1);
  await expect(chatMessages(page)).not.toContainText('Echo: after-failure');

  await claudeChat(page).getByTestId('chat-queue-resume').click();
  await expect(chatMessages(page), 'Continue sent the rest').toContainText('Echo: after-failure', { timeout: 15_000 });
  await expect(chips(page)).toHaveCount(0);
});

test('chips: Remove and Send now act on the daemon\'s queue, and it survives a reload', async ({ localPage: page }) => {
  await openClaude(page);

  await say(page, '/hang');
  await expect(stop(page)).toBeVisible({ timeout: 15_000 });
  await say(page, 'keep-me');
  await say(page, 'drop-me');
  await expect(chips(page)).toHaveCount(2, { timeout: 10_000 });

  await claudeChat(page).getByRole('button', { name: 'Remove: drop-me' }).click();
  await expect(chips(page)).toHaveCount(1, { timeout: 10_000 });

  // The daemon holds the queue: a reload brings it back with the chat. The reload goes to '/'
  // (the restore path), never `page.reload()`: the worker page's URL carries `?auto-session`,
  // which re-runs on load and opens a fresh PowerShell tab in front of the restored desktop, so
  // the restored chat stays parked (in the DOM, hidden) behind it. The chat's layout record must
  // have landed first, or there is nothing for restore to bring back.
  await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'claude') > 0);
  await page.goto('/');
  await expect(claudeChat(page), 'the chat came back after the reload').toBeVisible({ timeout: 30_000 });
  await expect(chips(page), 'the queue came back with it').toHaveCount(1, { timeout: 20_000 });
  await expect(chips(page).first()).toContainText('keep-me');

  // Send now interrupts the hanging turn and sends the chip.
  await claudeChat(page).getByRole('button', { name: 'Send now: keep-me' }).click();
  await expect(chatMessages(page), 'Send now sent it').toContainText('Echo: keep-me', { timeout: 20_000 });
  await expect(chips(page)).toHaveCount(0);
});
