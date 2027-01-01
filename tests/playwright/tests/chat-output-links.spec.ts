// e2e: linux
/**
 * Links in what an agent chat shows (`/claude`, `/acp`): a web address opens where web pages open, and a file opens
 * in the viewer on the agent's host, relative to the folder the agent works in, however the agent wrote it (plain,
 * as inline code, as a markdown link). A fenced block stays as text and keeps Copy and Insert. A finished terminal's
 * recorded screen in an /acp chat links the same way.
 *
 * Both mocks answer "Echo: <message>", so the message is the reply under test. No browser is launched:
 * `browser:openExternal` is answered here.
 */
import { test, expect, type Locator, type Page } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { acpChat, claudeChat, closeAllSessions, textarea, waitForSession } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden) ';
const viewer = (page: Page) => page.locator(`${active}.overlay-layer.viewer-layer`);

let dir: TestTempDir;
let token: string;
let opened: string[];

/** The addresses the window asked the user's browser to open. */
async function recordOpened(page: Page): Promise<string[]> {
  const urls: string[] = [];
  await page.routeWebSocket(/\/ws$/, (ws) => {
    const server = ws.connectToServer();
    server.onMessage((m) => ws.send(m));
    ws.onMessage((m) => {
      const msg = (() => { try { return JSON.parse(String(m)) as { type?: string; payload?: { url?: string } }; } catch { return {}; } })();
      if (msg.type !== 'browser:openExternal') return server.send(m);
      urls.push(String(msg.payload?.url));
      ws.send(JSON.stringify({ type: 'browser:openExternal:result', payload: msg.payload }));
    });
  });
  return urls;
}

test.beforeEach(async ({ page }) => {
  token = randomUUID().slice(0, 8);
  dir = testTempDir('chat-links');
  mkdirSync(dir.file('src'));
  writeFileSync(dir.file('note.md'), `# note-${token}\n`);
  writeFileSync(dir.file('src/code.txt'), `code-${token}\nsecond\n`);
  opened = await recordOpened(page);
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
});

test.afterEach(async () => {
  await closeAllSessions().catch(() => {});
  dir.dispose();
});

async function start(page: Page, command: string, chat: Locator): Promise<void> {
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  await expect(chat, `${command} opened no chat`).toBeVisible({ timeout: 15_000 });
  await expect(chat.locator('.input-area textarea'), 'the chat never took input').toBeEnabled({ timeout: 30_000 });
}

/** Sends `text` and gives the reply that echoes it. */
async function reply(chat: Locator, text: string, marker: string): Promise<Locator> {
  const input = chat.locator('.input-area textarea');
  await input.fill(text);
  await input.press('Enter');
  const answer = chat.locator('.message.assistant:not(.streaming)').filter({ hasText: marker }).last();
  await expect(answer, 'the agent never answered').toBeVisible({ timeout: 20_000 });
  return answer;
}

async function opensInViewer(page: Page, link: Locator, contents: string): Promise<void> {
  await link.click();
  await expect(viewer(page), 'the click opened no viewer').toBeVisible({ timeout: 15_000 });
  await expect(viewer(page)).toContainText(contents, { timeout: 15_000 });
  await page.keyboard.press('Escape');
  await expect(viewer(page)).toHaveCount(0);
}

const chats = [
  { name: '/claude', command: () => `/claude ${dir.path}`, chat: claudeChat },
  { name: '/acp', command: () => '/acp', chat: acpChat },
] as const;

for (const { name, command, chat: chatOf } of chats) {
  test(`${name}: web addresses open, plain, as inline code and as markdown links`, async ({ page }) => {
    test.setTimeout(120_000);
    const chat = chatOf(page);
    await start(page, command(), chat);
    const web = `https://example.com/${token}`;
    const answer = await reply(chat, `${web}/plain and [the docs](${web}/named) and \`${web}/code\` done-${token}`, `done-${token}`);

    await answer.getByText(`${web}/plain`).click();
    await expect.poll(() => opened).toEqual([`${web}/plain`]);
    await answer.getByText('the docs').click();
    await expect.poll(() => opened).toEqual([`${web}/plain`, `${web}/named`]);
    await answer.getByText(`${web}/code`).click();
    await expect.poll(() => opened).toEqual([`${web}/plain`, `${web}/named`, `${web}/code`]);

    await answer.getByText('the docs').click({ button: 'right' });
    await expect(page.getByTestId('link-menu-copy-link')).toBeVisible();
    await page.keyboard.press('Escape');
  });

  test(`${name}: files open in the viewer, plain, as inline code and as markdown links`, async ({ page }) => {
    test.setTimeout(120_000);
    const chat = chatOf(page);
    await start(page, command(), chat);
    const note = dir.file('note.md');
    const answer = await reply(chat, `${note} and \`${note}:1\` and [the note](${note}) done-${token}`, `done-${token}`);

    await opensInViewer(page, answer.getByText(note, { exact: true }).first(), `note-${token}`);
    await opensInViewer(page, answer.getByText(`${note}:1`, { exact: true }), `note-${token}`);
    await opensInViewer(page, answer.getByText('the note', { exact: true }), `note-${token}`);

    const file = answer.getByText('the note', { exact: true });
    await file.click({ button: 'right' });
    await expect(page.getByTestId('link-menu-open-viewer')).toBeVisible();
    await expect(page.getByTestId('link-menu-copy-path')).toBeVisible();
    await page.keyboard.press('Escape');
    await file.click({ modifiers: ['Shift'] });
    await expect(page.locator(`${active}.viewer-overlay.panel`), 'Shift+click opened no panel').toContainText(`note-${token}`, { timeout: 15_000 });
    expect(page.context().pages()).toHaveLength(1);
  });

  test(`${name}: a fenced block is not linked and its Copy and Insert work`, async ({ page, context }) => {
    test.setTimeout(120_000);
    await context.grantPermissions(['clipboard-read', 'clipboard-write']);
    const chat = chatOf(page);
    await start(page, command(), chat);
    const code = `cat ${dir.file('note.md')} https://example.com/${token}`;
    const answer = await reply(chat, `block\n\n\`\`\`sh\n${code}\n\`\`\`\n\n| a | b |\n|---|---|\n| 1 | src/code.txt |\n\n$x^2$ done-${token}`, `done-${token}`);

    await expect(answer.locator('.code-block a')).toHaveCount(0);
    await expect(answer.locator('table td a.path-link')).toHaveText('src/code.txt');
    await expect(answer.locator('.katex').first()).toBeVisible();
    await answer.getByRole('button', { name: 'Copy' }).click();
    await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(code);
    await answer.getByRole('button', { name: 'Insert' }).click();
    await expect(page.locator(`${active}textarea`).filter({ hasNot: chat }).first()).toHaveValue(code, { timeout: 10_000 });
  });
}

test('/claude: a relative path is the folder the agent works in, not the terminal\'s', async ({ page }) => {
  test.setTimeout(120_000);
  const chat = claudeChat(page);
  await start(page, `/claude ${dir.path}`, chat);
  const answer = await reply(chat, `src/code.txt and [the code](src/code.txt:2) done-${token}`, `done-${token}`);
  await opensInViewer(page, answer.getByText('src/code.txt', { exact: true }), `code-${token}`);
  await opensInViewer(page, answer.getByText('the code', { exact: true }), `code-${token}`);
});

test("/acp: a finished terminal's recorded screen has working links", async ({ page }) => {
  test.setTimeout(180_000);
  const chat = acpChat(page);
  await start(page, '/acp', chat);
  const script = dir.file('print.js');
  writeFileSync(script, `console.log('see https://example.com/${token} and ${dir.file('note.md')}');\n`);
  const input = chat.locator('.input-area textarea');
  await input.fill('/term ' + JSON.stringify({ command: 'node', args: [script], ask: { title: `node ${script}`, rawInput: { command: 'node', args: [script] } } }));
  await input.press('Enter');
  await page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ }).click({ timeout: 30_000 });
  await expect(chat.locator('.message.assistant').filter({ hasText: 'TERMINAL: exit=0' }).last()).toBeVisible({ timeout: 30_000 });

  // Only a terminal that had ended when the page opened shows its recorded screen.
  await page.reload();
  await expect(chat).toBeVisible({ timeout: 30_000 });
  await chat.getByTestId('turn-fold-toggle').last().click({ timeout: 30_000 });
  await chat.locator('.row-toggle').last().click();
  const screen = chat.getByTestId('acp-terminal-screen');
  await expect(screen).toContainText(token, { timeout: 15_000 });
  await screen.getByText(`https://example.com/${token}`, { exact: true }).click();
  await expect.poll(() => opened).toEqual([`https://example.com/${token}`]);
  await opensInViewer(page, screen.getByText(dir.file('note.md'), { exact: true }), `note-${token}`);
});
