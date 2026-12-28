// e2e: linux
/**
 * What answering a paused agent costs (docs/features/prompt-cache-warning.md): a /claude chat whose conversation file says that the
 * model last replied three hours ago with a large context has the line beside its message field, and a question it asks has it in
 * the side panel, the Inbox and on the phone. A chat that replied just now has none of them.
 *
 * The agent is mock-claude, which keeps its conversations where the app's CLAUDE_CONFIG_DIR says (`.mock-claude-keeps`) and writes
 * the reply `/usage` describes there. The question is asked by the chat's own process with `bctl surface ask`, as in mobile-inbox.spec.ts.
 */
import { devices, type Browser, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { test, expect } from '../fixtures/shared';
import { claudeChat, desktopSidebar, resetAppState, runCommand, textarea } from '../fixtures';

test.skip(!process.env.CLAUDE_CONFIG_DIR, 'the app was not started with a Claude folder of its own (scripts/run-e2e-linux.ps1 does)');

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;
const LINE = 'Paused 3 h. Answering re-reads about 180k tokens.';

const chat = (p: Page) => claudeChat(p).filter({ visible: true });
const input = (p: Page) => chat(p).locator('.input-area textarea');

async function openClaude(p: Page, dir: string): Promise<void> {
  writeFileSync(join(dir, '.mock-claude-keeps'), '');
  await runCommand(p, `cd '${dir}'`);
  await textarea(p).fill('/claude');
  await textarea(p).press('Enter');
  await expect(chat(p)).toBeVisible({ timeout: 8_000 });
  await expect(chat(p).locator('.chat-header')).not.toContainText('Starting...', { timeout: 20_000 });
}

async function say(p: Page, text: string): Promise<void> {
  await expect(input(p)).toBeEnabled({ timeout: 10_000 });
  await input(p).fill(text);
  await input(p).press('Enter');
}

async function replied(p: Page, tokens: number, minutesAgo: number): Promise<void> {
  await say(p, `/usage ${JSON.stringify({ tokens, minutesAgo })}`);
  await expect(chat(p).locator('.messages')).toContainText(`Echo: usage ${tokens}`, { timeout: 20_000 });
}

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const phone = await (await browser.newContext({ ...iphone, baseURL })).newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

function bctlIn(dir: string): string {
  const bc = join(dir, 'bctl');
  execFileSync('go', ['build', '-o', bc, '.'], { cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe' });
  return bc;
}

/** The chat asks, and waits; its question opened in the side panel from the window's Inbox, and its row on the phone. */
async function ask(p: Page, phone: Page, bc: string) {
  const id = `cache-${randomUUID().slice(0, 8)}`;
  await say(p, `/run ${JSON.stringify({ cmd: [bc, 'surface', 'ask', id, 'Ship the migration?', '--title', `Review ${id}`, '--wait', '120'] })}`);
  const row = phone.locator(`[data-testid="mobile-row"][data-surface-id="${id}"]`);
  await expect(row).toBeVisible({ timeout: 45_000 });
  await desktopSidebar(p).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
  await desktopSidebar(p).locator(`[data-testid="inbox-needs"] [data-inbox-key$=":${id}"]`).click();
  const panel = p.getByTestId('notice-column');
  await expect(panel).toContainText(`Review ${id}`, { timeout: 15_000 });
  return { row, panel };
}

test.beforeEach(async ({ localPage }) => {
  test.setTimeout(240_000);
  await resetAppState(localPage);
});
test.afterEach(async ({ localPage }) => { await resetAppState(localPage); });

test('an agent that rested past its cache says what an answer costs, in the chat, the side panel and on the phone', async ({ localPage: page, tempDir, browser, baseURL }, testInfo) => {
  const shoot = async (p: Page, name: string) => {
    const path = testInfo.outputPath(`${name}.png`);
    await p.screenshot({ path });
    await testInfo.attach(name, { path, contentType: 'image/png' });
  };
  const bc = bctlIn(tempDir.path);
  await openClaude(page, tempDir.path);
  await replied(page, 180_000, 180);
  await expect(chat(page).getByTestId('prompt-cache-note')).toContainText(LINE, { timeout: 45_000 });
  await shoot(page, 'chat');

  const phone = await openPhone(browser, baseURL);
  try {
    const { row, panel } = await ask(page, phone, bc);
    await expect(panel.getByTestId('prompt-cache-note')).toContainText(LINE);
    await expect(row.getByTestId('prompt-cache-note')).toContainText(LINE);
    await shoot(page, 'side-panel');
    await shoot(phone, 'phone');

    // A warning, not a gate: one press answers, and the reply that follows makes the cache warm again.
    await row.getByRole('button', { name: 'Approve' }).tap();
    await expect(chat(page).locator('.messages')).toContainText('RUN: exit=0', { timeout: 60_000 });
    await replied(page, 181_000, 0);
    await expect(chat(page).getByTestId('prompt-cache-note')).toHaveCount(0, { timeout: 45_000 });
  } finally {
    await phone.context().close();
  }
});

test('an agent with a warm cache says nothing', async ({ localPage: page, tempDir, browser, baseURL }) => {
  const bc = bctlIn(tempDir.path);
  await openClaude(page, tempDir.path);
  // The line comes first, so that its absence later is the warm cache's doing.
  await replied(page, 180_000, 180);
  await expect(chat(page).getByTestId('prompt-cache-note')).toBeVisible({ timeout: 45_000 });
  await replied(page, 180_000, 1);
  await expect(chat(page).getByTestId('prompt-cache-note')).toHaveCount(0, { timeout: 45_000 });

  const phone = await openPhone(browser, baseURL);
  try {
    const { row, panel } = await ask(page, phone, bc);
    await expect(panel.getByTestId('prompt-cache-note')).toHaveCount(0);
    await expect(row.getByTestId('prompt-cache-note')).toHaveCount(0);
    await row.getByRole('button', { name: 'Approve' }).tap();
    await expect(chat(page).locator('.messages')).toContainText('RUN: exit=0', { timeout: 60_000 });
  } finally {
    await phone.context().close();
  }
});
