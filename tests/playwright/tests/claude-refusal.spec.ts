// e2e: linux and windows: starts a .cmd program there
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, claudeChat, chatHeader, chatMessages } from '../fixtures';
import { waitForLayoutPersisted, countAttachments } from '../fixtures/layout-signals';

/**
 * A /claude chat whose message Claude refuses (docs/features/ai-integration.md), against the mock CLI and the fake sign-in and browser of
 * claude-accounts.spec.ts: signed out, it signs in on the chat's host and the message goes by itself; out of its limit, it goes by itself
 * only when that was chosen, also after a reload. No account, no network and no real browser.
 */
const dir = path.resolve(__dirname, '..', '.fake-claude', process.env.BEAGLE_E2E_INSTANCE ?? 'e2e');
const folder = process.env.CLAUDE_CONFIG_DIR ?? 'default';
const SHOTS = process.env.BEAGLE_E2E_SHOTS;
const ME = 'work@example.com';

const write = (name: string, value: unknown) => fs.writeFileSync(path.join(dir, name), JSON.stringify(value));
const clean = () => { for (const f of ['opened.log', 'profiles.json', 'usage.json', 'limit.json']) fs.rmSync(path.join(dir, f), { force: true }); };
const shot = async (page: Page, name: string) => { if (SHOTS) await page.screenshot({ path: path.join(SHOTS, `${name}.png`) }); };

test.beforeEach(async ({ localPage }) => {
  fs.mkdirSync(path.join(dir, 'chrome-data'), { recursive: true });
  clean();
  write('signed-in.json', { [folder]: ME });
  await resetAppState(localPage);
});
test.afterAll(clean);

async function openClaude(p: Page) {
  await textarea(p).fill('/claude');
  await textarea(p).press('Enter');
  await expect(claudeChat(p), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(chatHeader(p), 'the CLI never sent its init').not.toContainText('Starting...', { timeout: 20_000 });
}

async function say(p: Page, text: string) {
  const input = claudeChat(p).locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 10_000 });
  await input.fill(text);
  await input.press('Enter');
}

const answers = (p: Page) => chatMessages(p).getByText('Answered: hello', { exact: true });

test('signed out: one press and one Authorize, and the message is answered', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  write('signed-in.json', {});
  await openClaude(page);
  await say(page, '/account hello');
  await expect(chatHeader(page)).toContainText('Signed out', { timeout: 15_000 });
  await expect(claudeChat(page).getByTestId('chat-queue-item')).toContainText('/account hello');
  await shot(page, 'signed-out');

  // Nobody presses Authorize: the chat waits, and can be told not to.
  await claudeChat(page).getByTestId('chat-sign-in').click();
  await expect(claudeChat(page).getByTestId('chat-refusal')).toContainText('Finish signing in', { timeout: 30_000 });
  await expect.poll(() => fs.existsSync(path.join(dir, 'opened.log')), { timeout: 30_000 }).toBe(true);
  await shot(page, 'signing-in');
  await claudeChat(page).getByTestId('chat-sign-in-cancel').click();
  await expect(claudeChat(page).getByTestId('chat-sign-in')).toBeVisible({ timeout: 30_000 });
  await expect(answers(page)).toHaveCount(0);

  write('profiles.json', { 'the default browser': ME });
  await claudeChat(page).getByTestId('chat-sign-in').click();
  await expect(answers(page)).toHaveCount(1, { timeout: 30_000 });
  await expect(claudeChat(page).getByTestId('chat-refusal')).toHaveCount(0);
  await expect(chatHeader(page)).not.toContainText('Signed out');
  await shot(page, 'signed-in');
});

test('limit reached: it goes by itself then, when that was chosen, also after a reload', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  await openClaude(page);
  await waitForLayoutPersisted(page, (d) => countAttachments(d, 'claude') === 1, 'the Claude chat never reached the persisted layout');
  write('limit.json', { until: Date.now() + 20_000 });
  await say(page, '/account hello');
  await expect(chatHeader(page)).toContainText(/Limit reached until .*\d/, { timeout: 15_000 });
  await shot(page, 'limit');
  await claudeChat(page).getByTestId('chat-limit-go-on').click();
  await expect(claudeChat(page).getByTestId('chat-limit-cancel')).toBeVisible({ timeout: 10_000 });
  await shot(page, 'limit-goes-on');

  // To '/', the restore path: the worker page's own address opens a new session in front of the chat.
  await page.goto('/');
  await expect(claudeChat(page)).toBeVisible({ timeout: 30_000 });
  await expect(claudeChat(page).getByTestId('chat-limit-cancel')).toBeVisible({ timeout: 30_000 });
  await expect(chatHeader(page)).toContainText('Limit reached until');
  // The end, and the half minute the clocks of two computers may differ by.
  await expect(answers(page)).toHaveCount(1, { timeout: 90_000 });
  await expect(claudeChat(page).getByTestId('chat-refusal')).toHaveCount(0);
});

test('limit reached: without the choice nothing is sent, and Continue sends it', async ({ localPage: page }) => {
  test.setTimeout(150_000);
  await openClaude(page);
  write('limit.json', { until: Date.now() + 5_000 });
  await say(page, '/account hello');
  await expect(chatHeader(page)).toContainText('Limit reached until', { timeout: 15_000 });
  await claudeChat(page).getByTestId('chat-limit-go-on').click();
  await claudeChat(page).getByTestId('chat-limit-cancel').click();
  await expect(claudeChat(page).getByTestId('chat-queue-paused')).toContainText("limit is over", { timeout: 90_000 });
  await expect(chatHeader(page)).not.toContainText('Limit reached');
  await expect(answers(page)).toHaveCount(0);
  await shot(page, 'limit-over');
  await claudeChat(page).getByTestId('chat-queue-resume').click();
  await expect(answers(page)).toHaveCount(1, { timeout: 15_000 });
});
