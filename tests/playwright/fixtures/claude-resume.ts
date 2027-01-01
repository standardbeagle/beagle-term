/**
 * The journeys of the resume list of a /claude chat, run on this computer (claude-resume-list.spec.ts) and on an SSH host
 * (claude-resume-list-ssh.spec.ts), against a mock CLI that keeps its conversations as the real one does, in a real git project.
 *
 * What they prove through the real window: a closed chat comes back with its messages and goes on, in place of an
 * empty chat that asked; `/claude --resume` and `--continue` do it from the prompt;
 * a finished thread goes on in its own worktree; when that worktree was removed the user says where to go on, and nothing
 * starts before; a conversation that is open is gone to, also on another desktop, and never opened twice; a copy goes on in a
 * new worktree and leaves the original as it was; and one that cannot be resumed says so and opens nothing.
 */
import type { Page } from '@playwright/test';
import { test, expect } from './shared';
import { addDesktop, claudeChat, runCommand, tabs, textarea } from './index';
import { shellWord } from './host-script';

/** Where a journey runs. Files are looked at with a shell there, so that both places are asked the same way. */
export interface ResumePlace {
  /** The machine a new desktop is made on; absent: this computer. */
  uri?: string;
  /** Runs a POSIX script there and returns what it printed. */
  sh(script: string): string;
  /** The folder the CLI keeps its conversations in, as a word of a script. */
  projects: string;
  /** The page, with a terminal of that machine in front, and an empty folder on it. */
  open(): Promise<{ page: Page; dir: string }>;
}

const front = (p: Page) => claudeChat(p).filter({ visible: true });
const messages = (p: Page) => front(p).locator('.messages');
const agentTabs = (p: Page) => p.locator('.children[data-active] [data-testid="process-row"][data-process-type="agent"]');
const list = (p: Page) => p.getByTestId('claude-resume-list');
const rows = (p: Page) => list(p).getByTestId('resume-row');

async function openClaude(p: Page) {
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

async function talk(p: Page, text: string) {
  await say(p, text);
  await expect(messages(p)).toContainText(`Echo: ${text}`, { timeout: 20_000 });
}

/** Ends the chat in front with its CLI: Ctrl+C twice, Ctrl let go between the two. */
async function endChat(p: Page) {
  const before = await agentTabs(p).count();
  const input = front(p).locator('.input-area textarea');
  await expect(front(p).getByTestId('chat-stop'), 'its turn is over: Ctrl+C would only stop it').toHaveCount(0, { timeout: 10_000 });
  await input.focus();
  await p.keyboard.press('Control+c');
  await expect(front(p).getByTestId('chat-ctrl-c-hint')).toBeVisible();
  await p.keyboard.press('Control+c');
  await expect(agentTabs(p), 'the chat did not end').toHaveCount(before - 1, { timeout: 15_000 });
}

export function resumeListJourneys(place: ResumePlace): void {
  const { sh } = place;
  const git = (repo: string, args: string) => sh(`git -C ${shellWord(repo)} -c user.name=Test -c user.email=test@example.com ${args}`);
  const exists = (path: string) => sh(`if [ -e ${shellWord(path)} ]; then echo yes; fi`) === 'yes';

  /** A git project with one commit; the mock keeps its conversations where there is such a file. */
  function project(dir: string): string {
    const repo = `${dir}/app`;
    sh(`git init -q -b main ${shellWord(repo)}; touch ${shellWord(`${repo}/.mock-claude-keeps`)}`);
    git(repo, 'add .');
    git(repo, 'commit -q -m first');
    return repo;
  }

  /** The worktrees made of it: in one folder beside the project. */
  const copies = (repo: string) => sh(`ls -d ${shellWord(repo.replace(/[^/]+$/, '.worktrees/$&'))}-thread-* 2>/dev/null || true`).split('\n').filter(Boolean);

  /** The conversations kept for one folder: the text of each file. */
  function kept(folder: string): string[] {
    const dir = `${place.projects}/${shellWord(folder.replace(/[^a-zA-Z0-9]/g, '-'))}`;
    return sh(`for f in ${dir}/*.jsonl; do if [ -f "$f" ]; then cat "$f"; echo ==end==; fi; done`)
      .split('==end==').map((text) => text.trim()).filter(Boolean);
  }

  /** A chat with a finished thread, whose chat was ended; the thread's folder. */
  async function endedThread(p: Page, repo: string): Promise<string> {
    await openClaude(p);
    await talk(p, 'the main work');
    await say(p, 'side work', 'Alt+Enter');
    await expect(front(p).getByTestId('chat-thread-result')).toContainText('Echo: side work', { timeout: 30_000 });
    await front(p).getByTestId('chat-thread').getByRole('button', { name: /^Open: / }).click();
    await expect(messages(p)).toContainText('Echo: side work', { timeout: 20_000 });
    await endChat(p);
    await agentTabs(p).first().click();
    await expect(messages(p)).toContainText('Echo: the main work');
    const [copy] = copies(repo);
    return copy;
  }

  test('a closed chat comes back with its messages, in place of the empty one that asked', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    await openClaude(page);
    await talk(page, 'remember the parser');
    await endChat(page);

    await openClaude(page);
    await front(page).getByTestId('claude-resume-entry').click();
    await expect(rows(page)).toHaveCount(1, { timeout: 20_000 });
    await expect(rows(page)).toContainText('remember the parser');
    await expect(rows(page)).toContainText('main');
    await expect(rows(page).getByTestId('resume-state')).toHaveText('Closed');
    await rows(page).locator('.row').click();

    await expect(list(page)).toHaveCount(0, { timeout: 30_000 });
    await expect(messages(page), 'the earlier messages are on screen').toContainText('Echo: remember the parser', { timeout: 20_000 });
    await expect(messages(page), 'it was in no terminal').toContainText('Resumed here.');
    await expect(messages(page)).not.toContainText('in a terminal');
    await talk(page, 'and go on');
    await expect(agentTabs(page), 'nothing was ever said in the asking chat').toHaveCount(1);
    expect(kept(repo), 'it went on in the same conversation').toHaveLength(1);
    expect(kept(repo)[0]).toContain('Echo: and go on');
  });

  test('the prompt opens them too: found, looked at, renamed, copied and continued', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    await openClaude(page);
    await talk(page, 'remember the parser');
    await endChat(page);
    const type = async (line: string) => { await textarea(page).fill(line); await textarea(page).press('Enter'); };

    await type('/claude --colour blue');
    await expect(page.getByText(/does not know the option --colour/), 'an unknown option is refused').toBeVisible({ timeout: 10_000 });
    await expect(agentTabs(page), 'and starts nothing').toHaveCount(0);

    await type('/claude --resume parser');
    await expect(rows(page)).toHaveCount(1, { timeout: 20_000 });
    await expect(agentTabs(page), 'the list needs no chat').toHaveCount(0);
    await rows(page).getByTestId('resume-details').click();
    await expect(page.getByTestId('resume-preview')).toContainText('Echo: remember the parser', { timeout: 20_000 });
    const before = kept(repo);
    await page.getByTestId('resume-rename').click();
    await page.getByTestId('resume-name').fill('My own name');
    await page.getByTestId('resume-name').press('Enter');
    await expect(rows(page).locator('.title')).toHaveText('My own name', { timeout: 20_000 });
    expect(kept(repo), "Claude's file was not written").toEqual(before);

    await page.getByTestId('resume-fork').click();
    await expect(messages(page)).toContainText('Echo: remember the parser', { timeout: 30_000 });
    await talk(page, 'only in the copy');
    expect(copies(repo), 'no worktree was made').toHaveLength(0);
    expect(kept(repo), 'two conversations in one folder').toHaveLength(2);
    expect(kept(repo), 'the original was not written to').toContain(before[0]);
    await endChat(page);

    await type('/claude --continue');
    await expect(messages(page), 'the newest one goes on').toContainText('Echo: only in the copy', { timeout: 30_000 });
    await expect(list(page)).toHaveCount(0);
    await talk(page, 'and on');
    expect(kept(repo)).toHaveLength(2);
  });

  test('a finished thread is under its chat, and goes on in its own worktree', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    const copy = await endedThread(page, repo);

    await say(page, '/resume');
    const thread = rows(page).filter({ hasText: 'side work' });
    await expect(thread).toHaveAttribute('data-depth', '1', { timeout: 20_000 });
    await expect(rows(page).filter({ hasText: 'the main work' }).getByTestId('resume-state')).toHaveText('Open in a chat');
    await thread.locator('.row').click();

    await expect(messages(page)).toContainText('Echo: side work', { timeout: 30_000 });
    await talk(page, 'more of it');
    const [conversation] = kept(copy);
    expect(conversation).toContain('Echo: more of it');
    expect(conversation.trim().split('\n').map((l) => (JSON.parse(l) as { cwd: string }).cwd), 'it works in its own folder').toEqual(Array(4).fill(copy));
  });

  test('when the worktree was removed, the user says where it goes on', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    const copy = await endedThread(page, repo);
    git(repo, `worktree remove --force ${shellWord(copy)}`);

    await say(page, '/resume side');
    await expect(rows(page), 'the list was searched').toHaveCount(1, { timeout: 20_000 });
    await expect(rows(page)).toContainText('(folder gone)');
    await rows(page).locator('.row').click();
    const gone = page.getByTestId('resume-gone');
    await expect(gone).toContainText(copy, { timeout: 20_000 });
    await expect(gone.getByRole('button', { name: /In the project folder/ })).toBeVisible();
    expect(exists(copy), 'nothing was made before the user chose').toBe(false);
    await expect(agentTabs(page)).toHaveCount(1);

    await gone.getByRole('button', { name: /Make the worktree again on thread\// }).click();
    await expect(messages(page)).toContainText('Echo: side work', { timeout: 30_000 });
    await talk(page, 'back again');
    expect(git(copy, 'branch --show-current')).toMatch(/^thread\//);
    expect(kept(copy)[0]).toContain('Echo: back again');
  });

  test('one that is open is gone to, also on another desktop, and never opened twice', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    await openClaude(page);
    await talk(page, 'on the first desktop');
    await addDesktop(page, place.uri);
    await runCommand(page, `cd '${repo}'`);
    await openClaude(page);

    await say(page, '/resume first desktop');
    await expect(rows(page).getByTestId('resume-state')).toHaveText('Open in a chat', { timeout: 20_000 });
    await rows(page).locator('.row').click();

    await expect(tabs(page).first(), 'its desktop came to the front').toHaveClass(/active/, { timeout: 20_000 });
    await expect(messages(page)).toContainText('Echo: on the first desktop');
    await expect(agentTabs(page), 'no second chat on it').toHaveCount(1);
    await talk(page, 'still the same one');
    expect(kept(repo)).toHaveLength(1);
  });

  test('a copy goes on in a new worktree, and the original stays as it was', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    await openClaude(page);
    await talk(page, 'the original');
    const before = kept(repo);

    await say(page, '/resume');
    await rows(page).getByTestId('resume-copy').click();
    await expect.poll(() => copies(repo).length, { timeout: 30_000 }).toBe(1);
    await expect(list(page)).toHaveCount(0, { timeout: 30_000 });
    await expect(messages(page), 'it knows the conversation so far').toContainText('Echo: the original', { timeout: 20_000 });
    await talk(page, 'only in the copy');

    const [copy] = copies(repo);
    expect(kept(copy)[0]).toContain('Echo: only in the copy');
    expect(kept(repo), 'the original was not written to').toEqual(before);
    await agentTabs(page).first().click();
    await expect(messages(page)).not.toContainText('only in the copy');
    await talk(page, 'and the original goes on');
  });

  test('one that cannot be resumed says so, and nothing is opened in its place', async () => {
    const { page, dir } = await place.open();
    const repo = project(dir);
    await runCommand(page, `cd '${repo}'`);
    await openClaude(page);
    await talk(page, 'mock: do not resume');
    await endChat(page);
    await openClaude(page);

    await say(page, '/resume');
    await rows(page).locator('.row').click();
    await expect(page.getByTestId('resume-failure')).toContainText('Claude could not resume this conversation', { timeout: 30_000 });
    await expect(rows(page), 'the list is still there').toHaveCount(1);
    await expect(agentTabs(page), 'no other chat was opened').toHaveCount(1);
    await page.keyboard.press('Escape');

    await say(page, '/resume 99999999-2222-4333-8444-555555555555');
    await expect(page.getByTestId('resume-failure')).toContainText('no such Claude conversation', { timeout: 20_000 });
    await expect(agentTabs(page)).toHaveCount(1);
  });
}
