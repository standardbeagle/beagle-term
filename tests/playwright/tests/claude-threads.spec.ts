// e2e: linux
/**
 * A message of a /claude chat in its own thread (docs/design/chat-threads.md), against the mock CLI, in a real git
 * project.
 *
 * What it proves through the real window: Alt+Enter while a turn runs starts a second chat at once, in a copy of the
 * project on its own branch; the message is answered there and never here; the chat stays in front and lists the
 * thread; Open shows it; and "Stop and send here" sends the message to this chat and keeps the copy.
 */
import { execFileSync } from 'node:child_process';
import { mkdirSync, readdirSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea, claudeChat } from '../fixtures';
import type { TestTempDir } from '../fixtures/temp';

/** The chat on screen. A thread's chat stays mounted behind it, hidden, and matches the same selectors. */
const front = (p: Page) => claudeChat(p).filter({ visible: true });

test.beforeEach(async ({ localPage }) => {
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

const copies = (repo: string) => readdirSync(dirname(repo)).filter((n) => n.startsWith(`${basename(repo)}-thread-`));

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
