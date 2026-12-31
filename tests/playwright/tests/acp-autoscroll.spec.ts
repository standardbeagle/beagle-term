// e2e: linux
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';

// The agent chats stick to the end while the reader is there (stick-to-bottom.ts, in the shared
// AiChat shell): a long streamed reply keeps the end in view; scrolling up stops that and offers a
// "↓ New output" button; the button brings the reader back and following resumes.
//
// Driven by the mock ACP agent's `/stream <lines> <ms>` probe (mock-acp.js), which streams one chunk
// per line. Without the mock wired this skips; nothing after that may.
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

/** Pixels between the bottom of the viewport and the end of the transcript. */
const gapToEnd = (messages: Locator) =>
  messages.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop);

/**
 * The view follows the reply. It moves down when a frame is drawn, so lines that came since the last one can be below it
 * for a moment; a view that does not follow falls further behind with each line.
 */
const expectFollowing = (messages: Locator, message: string) =>
  expect.poll(() => gapToEnd(messages), { message, timeout: 2_000 }).toBeLessThanOrEqual(40);

async function openAcp(p: Page) {
  await textarea(p).fill('/acp');
  await textarea(p).press('Enter');
  await expect(acpChat(p), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(acpChatHeader(p), 'the ACP handshake did not complete')
    .not.toContainText('Starting...', { timeout: 20_000 });
  await expect(acpChatInput(p), 'ACP chat input never became enabled').toBeEnabled({ timeout: 10_000 });
}

test.describe('/acp stick-to-bottom', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');

  test('a long streamed reply stays at the end', async ({ localPage: page }) => {
    await openAcp(page);
    const messages = acpChatMessages(page);

    await acpChatInput(page).fill('/stream 120 25');
    await acpChatInput(page).press('Enter');

    // Mid-stream: overflowing, and still at the end.
    await expect(messages).toContainText('stream-line-40', { timeout: 30_000 });
    expect(await messages.evaluate((el) => el.scrollHeight > el.clientHeight), 'the reply should overflow').toBe(true);
    await expectFollowing(messages, 'mid-stream the view should be at the end');

    await expect(messages).toContainText('stream-line-120', { timeout: 30_000 });
    await expect.poll(() => gapToEnd(messages), { message: 'the finished reply should end in view' })
      .toBeLessThanOrEqual(40);
    await expect(page.getByTestId('chat-jump-latest')).toHaveCount(0);
  });

  test('scrolling up stops following, and the button resumes it', async ({ localPage: page }) => {
    await openAcp(page);
    const messages = acpChatMessages(page);

    await acpChatInput(page).fill('/stream 400 40');
    await acpChatInput(page).press('Enter');
    await expect(messages).toContainText('stream-line-30', { timeout: 30_000 });

    // The reader scrolls up while the reply is still streaming.
    await messages.hover();
    await page.mouse.wheel(0, -600);
    await expect.poll(() => gapToEnd(messages)).toBeGreaterThan(200);
    const parked = await messages.evaluate((el) => el.scrollTop);

    // More output arrives; the view stays where the reader put it and the button says so.
    const jump = page.getByTestId('chat-jump-latest');
    await expect(jump).toBeVisible();
    await expect(jump).toContainText('New output', { timeout: 10_000 });
    const lineNow = async () => (await messages.innerText()).match(/stream-line-(\d+)/g)?.length ?? 0;
    const before = await lineNow();
    await expect.poll(lineNow, { timeout: 15_000 }).toBeGreaterThan(before + 10);
    expect(Math.abs((await messages.evaluate((el) => el.scrollTop)) - parked),
      'the view must not move while the reader is scrolled up').toBeLessThanOrEqual(2);

    // The button brings the reader back, and following resumes for the rest of the stream.
    await jump.click();
    await expect.poll(() => gapToEnd(messages)).toBeLessThanOrEqual(40);
    await expect(jump).toHaveCount(0);
    const resumed = await lineNow();
    await expect.poll(lineNow, { timeout: 15_000 }).toBeGreaterThan(resumed + 10);
    await expectFollowing(messages, 'after the jump the view follows again');
  });

  test('sending a prompt jumps to the end', async ({ localPage: page }) => {
    await openAcp(page);
    const messages = acpChatMessages(page);

    await acpChatInput(page).fill('/stream 80 5');
    await acpChatInput(page).press('Enter');
    await expect(messages).toContainText('stream-line-80', { timeout: 30_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });

    await messages.evaluate((el) => { el.scrollTop = 0; });
    await expect(page.getByTestId('chat-jump-latest')).toBeVisible();

    await acpChatInput(page).fill('back to the end');
    await acpChatInput(page).press('Enter');
    await expect(messages).toContainText('Echo: back to the end', { timeout: 30_000 });
    await expect.poll(() => gapToEnd(messages)).toBeLessThanOrEqual(40);
    await expect(page.getByTestId('chat-jump-latest')).toHaveCount(0);
  });
});
