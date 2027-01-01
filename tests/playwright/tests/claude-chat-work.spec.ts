// e2e: linux
/**
 * What a /claude chat shows of Claude's work, through the real window and daemon, against the mock CLI
 * (`fixtures/mock-claude.js`): the answer while it is written, every tool call and subagent in its place, an answer that
 * was cut off, and the same after a reload, when the window rebuilds the chat from what the daemon kept.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, claudeChat, chatHeader, chatMessages } from '../fixtures';
import { waitForLayoutPersisted } from '../fixtures/layout-signals';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function openClaude(p: Page) {
  await textarea(p).fill('/claude');
  await textarea(p).press('Enter');
  await expect(claudeChat(p), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(chatHeader(p), 'the CLI never answered').not.toContainText('Starting...', { timeout: 20_000 });
}

async function say(p: Page, text: string, modifier?: 'Control') {
  const input = claudeChat(p).locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 10_000 });
  await input.fill(text);
  await input.press(modifier ? `${modifier}+Enter` : 'Enter');
}

const work = (p: Page) => chatMessages(p).getByTestId('chat-work');
const interrupted = (p: Page) => chatMessages(p).getByTestId('chat-interrupted');

test('the work stays in the chat, opens on demand, and is there after a reload', async ({ localPage: page }) => {
  await openClaude(page);
  await say(page, '/work');
  await expect(chatMessages(page)).toContainText('A $55 order with FOLD10 drops to $49.50.', { timeout: 15_000 });

  const seesTheWork = async () => {
    // A thought, an edit, two commands and two subagents, whose own calls are folded into them.
    await expect(work(page)).toHaveCount(6);
    await expect(work(page).nth(1)).toContainText('+1 −1');
    await expect(work(page).nth(2)).toHaveAttribute('data-state', 'failed');
    await expect(work(page).nth(4)).toContainText('read the cart');
    await expect(work(page).nth(4)).toContainText('Report of read');
  };
  await seesTheWork();

  await work(page).nth(1).getByRole('button').click();
  await expect(work(page).nth(1)).toContainText('+return price * quantity');

  await claudeChat(page).locator('.input-area textarea').press('Control+o');
  await expect(work(page), 'the calls of the subagents are open too').toHaveCount(8);
  await expect(work(page).nth(3)).not.toContainText('commit 60');
  await work(page).nth(3).getByRole('button', { name: 'Show all 60 lines' }).click();
  await expect(work(page).nth(3)).toContainText('commit 60');
  await claudeChat(page).locator('.input-area textarea').press('Control+o');
  await seesTheWork();

  await waitForLayoutPersisted(page);
  await page.reload();
  await expect(claudeChat(page)).toBeVisible({ timeout: 20_000 });
  await seesTheWork();
});

test('the header says what the chat does at any width', async ({ localPage: page }) => {
  await openClaude(page);
  await say(page, 'hello');
  await expect(chatMessages(page)).toContainText('Echo: hello', { timeout: 15_000 });
  const chat = claudeChat(page);
  const cut = () => chat.locator('[data-testid="chat-status"], [data-testid="chat-place-name"], [data-testid="chat-place-branch"]')
    .evaluateAll((all) => all.filter((e) => e.scrollWidth > e.clientWidth && getComputedStyle(e).display !== 'inline').map((e) => e.textContent));
  const size = page.viewportSize()!;
  try {
    for (const width of [1440, 700]) {
      await page.setViewportSize({ width, height: 900 });
      await expect(chat.getByTestId('chat-status')).toBeVisible();
      expect(await cut(), `cut off at ${width} px`).toEqual([]);
      const [status, close, tools] = await Promise.all(['chat-status', 'chat-close', 'chat-tools'].map((id) => chat.getByTestId(id).boundingBox()));
      expect(Math.abs(status!.y - close!.y), 'the status is on the first row').toBeLessThan(12);
      if (width === 1440) expect(tools!.height, 'which holds all of them').toBeLessThan(40);
      expect(tools!.y, 'the tools have a row of their own').toBeGreaterThan(status!.y + status!.height - 1);
    }
  } finally {
    await page.setViewportSize(size); // the page is every spec's
  }
});

test('an answer is there while it is written, and says so when it is overtaken', async ({ localPage: page }) => {
  await openClaude(page);
  await say(page, '/write 50');
  await expect(chatMessages(page)).toContainText('until all of it is there.', { timeout: 15_000 });
  await expect(interrupted(page)).toHaveCount(0);

  await say(page, '/write 1000');
  await expect(chatMessages(page).locator('.message.assistant').nth(1)).toContainText('This answer is', { timeout: 15_000 });
  await say(page, 'urgent', 'Control');
  await expect(chatMessages(page)).toContainText('Echo: urgent', { timeout: 20_000 });
  await expect(interrupted(page)).toHaveCount(1);
  await expect(chatMessages(page).locator('.message.assistant').nth(1)).not.toContainText('all of it is there');
  await expect(chatMessages(page).locator('.message-usage'), 'the first answer and the last have figures').toHaveCount(2);
});

test('an unsent message and earlier prompts are there after a reload, and Claude starts as the line says', async ({ localPage: page }) => {
  await textarea(page).fill('/claude --effort huge');
  await textarea(page).press('Enter');
  await expect(page.getByText('--effort needs one of low, medium, high, xhigh, max')).toBeVisible();
  await expect(claudeChat(page), 'nothing started').toHaveCount(0);

  await textarea(page).fill('/claude --model opus --add-dir /usr/share');
  await textarea(page).press('Enter');
  const chat = claudeChat(page);
  await expect(chat).toBeVisible({ timeout: 8_000 });
  await expect(chat.getByTestId('claude-extra-folders')).toContainText('/usr/share', { timeout: 20_000 });

  const box = chat.locator('.input-area textarea');
  await say(page, 'the quince prompt');
  await expect(chatMessages(page)).toContainText('Echo: the quince prompt', { timeout: 15_000 });
  await box.fill('half a question');
  await waitForLayoutPersisted(page);
  await page.reload();
  await expect(box).toHaveValue('half a question', { timeout: 20_000 });

  const height = async () => (await box.boundingBox())!.height;
  const oneLine = await height();
  await box.fill('one\ntwo\nthree');
  expect(await height(), 'as high as its text').toBeGreaterThan(oneLine);
  await say(page, 'one\ntwo\nthree');
  await expect(chatMessages(page)).toContainText('Echo: one', { timeout: 15_000 });
  expect(await height(), 'and one line again once it is sent').toBe(oneLine);

  await box.press('ArrowUp');
  await expect(box).toHaveValue('one\ntwo\nthree');
  await box.press('ArrowUp');
  await expect(box).toHaveValue('the quince prompt');
  // The search covers every chat's prompts, also those an earlier spec sent: a word only this one uses.
  await box.fill('quince');
  await box.press('Control+r');
  await expect(chat.getByRole('listbox', { name: 'Earlier prompts' }).getByRole('option')).toHaveText(['the quince prompt']);
  await box.press('Escape');
  await expect(box).toHaveValue('quince');
});
