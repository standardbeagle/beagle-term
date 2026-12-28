// e2e: linux
/**
 * A message of a /claude chat in its own thread (docs/design/chat-threads.md), against the mock CLI, in a real git
 * project.
 *
 * What it proves through the real window: Alt+Enter while a turn runs starts a second chat at once, in a copy of the
 * project on its own branch; the message is answered there and never here; the chat stays in front and lists the
 * thread; Open shows it; and "Stop and send here" sends the message to this chat and keeps the copy. When the thread is
 * done, the chat shows what it said and changed, and "Tell this chat" lets Claude know with the next message. A waiting
 * message the judge calls separate is marked, moves by itself once the project is set to that, and stays when it is off.
 * With the hint switched on, text still being typed is checked too.
 */
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea, claudeChat, unfoldActiveDesktop } from '../fixtures';
import type { TestTempDir } from '../fixtures/temp';

/** The chat on screen. A thread's chat stays mounted behind it, hidden, and matches the same selectors. */
const front = (p: Page) => claudeChat(p).filter({ visible: true });

/** The taskbar tabs of the chats on this desktop, in the order they were opened. */
const agentTabs = (p: Page) => p.locator('.children[data-active] [data-testid="process-row"][data-process-type="agent"]');

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

// The chats end with their test: they run in its folder and the copies beside it, and Windows removes no folder a process
// runs in. This comes before the `tempDir` fixture removes them.
test.afterEach(async ({ localPage }) => {
  // The reset ends the chats it finds rows for, and a folded desktop shows none.
  if (await localPage.locator('[role="treeitem"][aria-selected="true"][aria-expanded="false"]').count()) await unfoldActiveDesktop(localPage);
  await resetAppState(localPage);
});

/** A project in the test's own directory; its copies are made beside it, so they go with it. */
function project(dir: TestTempDir): string {
  const repo = dir.file('app');
  mkdirSync(repo);
  const git = (...args: string[]) => execFileSync('git', ['-C', repo, '-c', 'user.name=Test', '-c', 'user.email=test@example.com', ...args]);
  git('init', '-q', '-b', 'main');
  writeFileSync(join(repo, 'a.txt'), 'one\n');
  git('add', 'a.txt');
  git('commit', '-q', '-m', 'first');
  writeFileSync(join(repo, 'a.txt'), 'changed\n');
  return repo;
}

async function openClaudeIn(p: Page, folder: string) {
  await runCommand(p, `cd '${folder}'`);
  await textarea(p).fill('/claude');
  await textarea(p).press('Enter');
  await expect(front(p), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(front(p).locator('.chat-header'), 'the CLI never sent its init').not.toContainText('Starting...', { timeout: 20_000 });
}

async function say(p: Page, text: string, key = 'Enter') {
  const input = front(p).locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 10_000 });
  await input.fill(text);
  await input.press(key);
}

/** The worktrees made of the project, by their paths from its parent folder: they are in one folder beside it. */
const copies = (repo: string) => {
  const folder = join(dirname(repo), '.worktrees');
  return existsSync(folder) ? readdirSync(folder).filter((n) => n.startsWith(`${basename(repo)}-thread-`)).map((n) => join('.worktrees', n)) : [];
};

test('Alt+Enter answers a message in its own chat, in its own copy of the project', async ({ localPage: page, tempDir }) => {
  const repo = project(tempDir);
  await openClaudeIn(page, repo);
  await say(page, '/hang');
  await expect(front(page).getByTestId('chat-stop')).toBeVisible({ timeout: 15_000 });

  await say(page, 'something else', 'Alt+Enter');

  const thread = front(page).getByTestId('chat-thread');
  await expect(thread, 'the chat in front lists its thread').toHaveCount(1, { timeout: 30_000 });
  await expect(thread).toContainText('something else');
  await expect(thread, 'the copy starts at the last commit').toContainText('without your 1 uncommitted file');
  await expect(front(page).getByTestId('chat-stop'), 'this chat still runs its own turn').toBeVisible();
  await expect(front(page).locator('.messages')).not.toContainText('something else');
  expect(copies(repo)).toHaveLength(1);

  await thread.getByRole('button', { name: /^Open: / }).click();
  await expect(front(page).locator('.messages'), 'the message was answered in the thread').toContainText('Echo: something else', { timeout: 20_000 });
  await expect(front(page).getByTestId('chat-thread'), 'this is the thread, not the chat').toHaveCount(0);
});

test('Stop and send here sends the message to this chat, and the copy stays', async ({ localPage: page, tempDir }) => {
  const repo = project(tempDir);
  await openClaudeIn(page, repo);
  await say(page, 'after all', 'Alt+Enter');
  const thread = front(page).getByTestId('chat-thread');
  await expect(thread).toHaveCount(1, { timeout: 30_000 });
  await expect(front(page).locator('.messages')).not.toContainText('after all');

  await thread.getByRole('button', { name: /^Stop and send here: / }).click();

  await expect(front(page).locator('.messages'), 'answered here now').toContainText('Echo: after all', { timeout: 20_000 });
  await expect(thread).toHaveCount(0);
  expect(copies(repo)).toHaveLength(1);
});

test('a finished thread shows its result here, and Claude hears of it with the next message', async ({ localPage: page, tempDir }) => {
  const repo = project(tempDir);
  await openClaudeIn(page, repo);
  await say(page, 'side work', 'Alt+Enter');
  const result = front(page).getByTestId('chat-thread-result');
  await expect(result, 'the thread finished').toContainText('Echo: side work', { timeout: 30_000 });
  await expect(result).toContainText('No files changed.');

  // The mock CLI edits nothing, so the test does; the next turn's end reads the folder again.
  const [copy] = copies(repo);
  writeFileSync(join(dirname(repo), copy, 'a.txt'), 'done in the thread\n');
  await front(page).getByTestId('chat-thread').getByRole('button', { name: /^Open: / }).click();
  await expect(front(page).locator('.messages')).toContainText('Echo: side work', { timeout: 20_000 });
  await say(page, 'go on');
  await expect(front(page).locator('.messages')).toContainText('Echo: go on', { timeout: 20_000 });
  // The taskbar tab of the first chat brings it back.
  await agentTabs(page).first().click();

  await expect(result).toContainText('1 file changed on branch thread/', { timeout: 20_000 });
  await result.getByRole('button', { name: /^Review changes: / }).click();
  const diff = page.getByTestId('chat-thread-diff');
  await expect(diff).toContainText('+done in the thread', { timeout: 20_000 });
  await page.keyboard.press('Escape');
  await expect(diff).toHaveCount(0);

  await result.getByRole('button', { name: /^Tell this chat: / }).click();
  await expect(result).toContainText('Claude will be told with your next message');
  await expect(front(page).locator('.messages'), 'telling sends nothing').not.toContainText('Echo:');
  await say(page, 'what next');
  await expect(front(page).locator('.messages'), 'Claude got the lines with the message').toContainText('[A separate thread finished: side work', { timeout: 20_000 });
  await expect(result).toContainText('Claude was told');
});

test('a separate message is marked, or moves by itself, as the project says', async ({ localPage: page, tempDir }) => {
  const repo = project(tempDir);
  await openClaudeIn(page, repo);
  const mode = front(page).getByTestId('thread-mode');
  await expect(mode, 'the host has a judge, and it asks first').toHaveValue('ask', { timeout: 20_000 });
  await say(page, 'fix the login form');
  await expect(front(page).locator('.messages')).toContainText('Echo: fix the login form', { timeout: 20_000 });
  await say(page, '/hang');
  await expect(front(page).getByTestId('chat-stop')).toBeVisible({ timeout: 15_000 });

  await say(page, 'first separate piece of work');
  const waiting = front(page).getByTestId('chat-queue-item');
  await expect(waiting, 'marked, and nothing moved').toContainText('Looks separate: Separate work', { timeout: 30_000 });
  expect(copies(repo)).toHaveLength(0);
  await waiting.getByRole('button', { name: /^Keep here: / }).click();
  await expect(waiting).not.toContainText('Looks separate');

  await mode.selectOption('auto');
  await expect(mode).toHaveValue('auto');
  await say(page, 'second separate piece of work');
  const thread = front(page).getByTestId('chat-thread');
  await expect(thread, 'it moved by itself').toContainText('second separate piece of work', { timeout: 30_000 });
  await expect(waiting, 'the message kept here still waits').toHaveCount(1);
  await expect(waiting).toContainText('first separate piece of work');
  await expect(front(page).getByTestId('chat-stop'), 'this chat still runs its own turn').toBeVisible();
  expect(copies(repo)).toHaveLength(1);

  await mode.selectOption('off');
  await expect(mode).toHaveValue('off');
  await front(page).getByTestId('chat-stop').click();
  await front(page).getByTestId('chat-queue-resume').click(); // Stop pauses what waits
  await expect(front(page).locator('.messages'), 'the kept message was sent here').toContainText('Echo: first separate piece of work', { timeout: 20_000 });
  await expect(front(page).locator('.messages')).not.toContainText('Echo: second separate piece of work');
});

/** The switch in Settings > Shell. */
const hintWhileTyping = (p: Page, on: boolean) => p.evaluate(async (value) => {
  const m = (await import('/src/lib/stores/settings.svelte.ts' as string)) as { settingsStore: { setClaudeThreadHint(on: boolean): void } };
  m.settingsStore.setClaudeThreadHint(value);
}, on);

test('typing something separate shows the hint, and Alt+Enter follows it', async ({ localPage: page, tempDir }) => {
  const repo = project(tempDir);
  await openClaudeIn(page, repo);
  await expect(front(page).getByTestId('thread-mode')).toBeVisible({ timeout: 20_000 });
  await say(page, 'fix the login form');
  await expect(front(page).locator('.messages')).toContainText('Echo: fix the login form', { timeout: 20_000 });
  await hintWhileTyping(page, true);
  try {
    const input = front(page).locator('.input-area textarea');
    const hint = front(page).getByTestId('thread-hint');
    await input.fill('a separate piece of work for later');
    await expect(hint).toContainText('Looks separate: Separate work', { timeout: 30_000 });
    expect(copies(repo), 'a hint moves nothing').toHaveLength(0);
    await input.fill('a');
    await expect(hint, 'it goes when the text changes').toHaveCount(0);
    await input.fill('a separate piece of work for later');
    await expect(hint).toBeVisible({ timeout: 30_000 });
    await input.press('Alt+Enter');
    await expect(front(page).getByTestId('chat-thread')).toContainText('a separate piece of work for later', { timeout: 30_000 });
    await expect(hint).toHaveCount(0);
    expect(copies(repo)).toHaveLength(1);
  } finally {
    await hintWhileTyping(page, false);
  }
});
