// e2e: linux
/**
 * The phone's `/acp` agent chat (Agent chats scope): the phone WATCHES a chat the desktop holds — never takes it — and
 * both show the same conversation live. A prompt sent from the phone shows on the desktop as the user's; a permission
 * request answered on the phone is put away on the desktop; a prompt typed while a turn runs waits in the phone's
 * queue and is sent when the turn ends; Stop ends the running turn.
 *
 * Against the mock ACP agent (BEAGLE_ACP_COMMAND, `tests/BeagleTerm.Tests/Fixtures/mock-acp.js`): `/permission`
 * blocks its turn on a permission request, which is what keeps a turn running long enough to queue behind and stop.
 * The phone is the mobile shell on the dev backend's `/ws`; `?scopes=chats` gives it the Agent chats scope a paired
 * device is granted in Settings › Remote access (the web host's gate is covered by `AgentChatGateTests`).
 * Screenshots go to test-results/pr-shots/ for the PR.
 */

import { devices, type Browser, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, acpChat, acpChatHeader, acpChatMessages, acpChatInput } from '../fixtures';

const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined, search = ''): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto(`/m/${search}`);
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

const shot = (p: Page, name: string) => p.screenshot({ path: `test-results/pr-shots/${name}.png` }).catch(() => undefined);

test.describe('mobile /acp chat', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');
  test.setTimeout(240_000);

  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });

  test('the phone watches the desktop’s chat live: prompt, permission, queue, Stop', async ({ localPage: page, browser, baseURL }) => {
    // The desktop's chat, with a first exchange the phone will read back.
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
    await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 20_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 10_000 });
    await acpChatInput(page).fill('hello from the desk');
    await acpChatInput(page).press('Enter');
    await expect(acpChatMessages(page)).toContainText('Echo: hello from the desk', { timeout: 15_000 });

    const phone = await openPhone(browser, baseURL, '?scopes=chats');
    try {
      await phone.getByTestId('mobile-tab-chats').tap();
      const row = phone.locator('[data-testid="mobile-chat-row"]:not([data-state="disconnected"])').first();
      await expect(row, 'the desktop’s chat was not listed on the phone').toBeVisible({ timeout: 30_000 });
      await shot(phone, 'mobile-acp-chat-list');
      await row.tap();

      const chat = phone.getByTestId('chat-view');
      const messages = chat.getByTestId('chat-messages');
      await expect(chat).toBeVisible();
      // The conversation so far, read back.
      await expect(messages).toContainText('hello from the desk', { timeout: 15_000 });
      await expect(messages).toContainText('Echo: hello from the desk');
      await expect(chat).toHaveAttribute('data-state', 'ready', { timeout: 15_000 });

      // A prompt from the phone: answered on both, and shown on the desktop as the user's.
      await chat.getByTestId('chat-input').fill('from the phone');
      await chat.getByTestId('chat-send').tap();
      await expect(messages).toContainText('Echo: from the phone', { timeout: 15_000 });
      await expect(acpChatMessages(page)).toContainText('from the phone', { timeout: 15_000 });
      await expect(acpChatMessages(page)).toContainText('Echo: from the phone');
      await shot(phone, 'mobile-acp-chat-streamed');

      // The agent asks; both show the question; a prompt typed now waits in the phone's queue.
      await chat.getByTestId('chat-input').fill('/permission');
      await chat.getByTestId('chat-send').tap();
      const question = chat.getByTestId('chat-question');
      await expect(question, 'the permission request did not reach the phone').toBeVisible({ timeout: 15_000 });
      await expect(chat).toHaveAttribute('data-state', 'needs-input');
      const deskCard = page.locator('.acp-layer .acp-permission-card');
      await expect(deskCard, 'the desktop did not show the request').toBeVisible({ timeout: 15_000 });

      await chat.getByTestId('chat-input').fill('queued while it asks');
      await expect(chat.getByTestId('chat-send')).toHaveText('Queue');
      await chat.getByTestId('chat-send').tap();
      await expect(chat.getByTestId('chat-queued')).toHaveCount(1);
      await shot(phone, 'mobile-acp-chat-permission-queue');

      // Answered on the phone: the desktop's card goes, the turn ends, and the queued prompt goes out.
      await question.locator('[data-testid="chat-permission-option"][data-option-id="allow"]').tap();
      await expect(deskCard, 'the desktop kept a question the phone answered').toHaveCount(0, { timeout: 15_000 });
      await expect(messages).toContainText('PERMISSION: ', { timeout: 15_000 });
      await expect(messages).toContainText('Echo: queued while it asks', { timeout: 20_000 });
      await expect(chat.getByTestId('chat-queued')).toHaveCount(0);
      await expect(acpChatMessages(page)).toContainText('Echo: queued while it asks', { timeout: 15_000 });

      // Stop ends a running turn.
      await chat.getByTestId('chat-input').fill('/permission');
      await chat.getByTestId('chat-send').tap();
      await expect(question).toBeVisible({ timeout: 15_000 });
      await expect(chat.getByTestId('chat-stop')).toBeVisible();
      await chat.getByTestId('chat-stop').tap();
      await expect(chat, 'Stop did not end the turn').not.toHaveAttribute('data-busy', /.*/, { timeout: 20_000 });
      await expect(question).toHaveCount(0);
      await shot(phone, 'mobile-acp-chat-stopped');

      await chat.getByTestId('chat-back').tap();
      await expect(phone.getByTestId('mobile-chats')).toBeVisible();
    } catch (error) {
      console.log(`[mobile acp chat] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
    }
  });

  test('a command the agent runs shows its output on the phone, and Stop there ends it on both', async ({ localPage: page, browser, baseURL }) => {
    await textarea(page).fill('/acp');
    await textarea(page).press('Enter');
    await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
    await expect(acpChatInput(page)).toBeEnabled({ timeout: 20_000 });
    // The mock's `/term` probe: asks, runs the command through terminal/create, waits for it (acp-terminal.spec.ts).
    const ticker = { command: 'node', args: ['-e', "let i=0;setInterval(()=>console.log('tick-'+(i++)),250)"] };
    await acpChatInput(page).fill('/term ' + JSON.stringify(ticker));
    await acpChatInput(page).press('Enter');

    const phone = await openPhone(browser, baseURL, '?scopes=chats');
    try {
      await phone.getByTestId('mobile-tab-chats').tap();
      // Other specs leave chats behind; this one is the one that asks.
      const row = phone.locator('[data-testid="mobile-chat-row"][data-state="needs-input"]').first();
      await expect(row).toBeVisible({ timeout: 30_000 });
      await row.tap();
      const chat = phone.getByTestId('chat-view');
      await chat.getByTestId('chat-question').locator('[data-option-id^="allow"]').first().tap();

      const term = chat.getByTestId('chat-terminal');
      await expect(term, 'the phone shows no terminal block').toBeVisible({ timeout: 30_000 });
      await expect(term).toHaveAttribute('data-state', 'running');
      const output = term.getByTestId('chat-terminal-output');
      await expect(output, 'no output reached the phone').toContainText('tick-3', { timeout: 20_000 });
      const lastTick = async () => Math.max(...[...(await output.innerText()).matchAll(/tick-(\d+)/g)].map((m) => Number(m[1])));
      const before = await lastTick();
      await expect.poll(lastTick, { message: 'the output is not live', timeout: 15_000 }).toBeGreaterThan(before);
      await expect(chat).toHaveAttribute('data-state', 'working');
      await shot(phone, 'mobile-acp-terminal-running');

      // The chat's settings, with the permission level (#341), open beside the running command.
      await chat.getByTestId('chat-settings-toggle').tap();
      const level = chat.getByTestId('mobile-permission');
      await expect(level, 'the permission level is not in the chat settings').toBeVisible();
      await expect(level).toHaveAttribute('data-level', /^(ask|accept-edits|review|allow-all)$/);
      await expect(level.getByTestId('mobile-permission-level')).toHaveCount(4);
      await expect(term).toHaveAttribute('data-state', 'running');
      await expect(term.getByTestId('chat-terminal-stop')).toBeVisible();
      await shot(phone, 'mobile-acp-terminal-settings');
      await chat.getByTestId('chat-settings-toggle').tap();

      await term.getByTestId('chat-terminal-stop').tap();
      await expect(term, 'Stop did not end the command').toHaveAttribute('data-state', 'exited', { timeout: 20_000 });
      await expect(output, 'the output went away with the command').toContainText('tick-');
      await expect(chat.getByTestId('chat-messages')).toContainText('TERMINAL: exit=', { timeout: 15_000 });
      await shot(phone, 'mobile-acp-terminal-stopped');
      // The desktop's live block heard it too.
      await expect(acpChat(page).locator('[data-testid="acp-terminal"][data-state="running"]')).toHaveCount(0, { timeout: 15_000 });
      await expect(acpChatMessages(page)).toContainText('TERMINAL: exit=');
    } finally {
      await phone.context().close();
    }
  });

  test('without the Agent chats scope the tab says how to turn it on', async ({ browser, baseURL }) => {
    const phone = await openPhone(browser, baseURL);
    try {
      await phone.getByTestId('mobile-tab-chats').tap();
      await expect(phone.getByTestId('mobile-chats')).toBeVisible();
      await expect(phone.getByTestId('mobile-chats-off')).toContainText('Agent chats');
    } finally {
      await phone.context().close();
    }
  });
});
