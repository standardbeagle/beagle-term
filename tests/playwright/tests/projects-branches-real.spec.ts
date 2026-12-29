// e2e: linux
/**
 * Work left on branches, against the real session server and a real repository with a remote: the project says which branches are not on
 * main and that nothing new starts, one is dropped for a reason and is gone here and on the remote with its commits kept, and for the
 * other an agent's task goes into the queue. What is merged is not listed. bctl reads the same list.
 *
 * BEAGLE_E2E_CLIP=<folder> records it with captions, at a pace a person can follow.
 */
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { buildBctl } from '../fixtures/bctl';
import { closeDockedProcesses, resetAppState, runCommand, waitForSession } from '../fixtures/index';

const CLIP = process.env.BEAGLE_E2E_CLIP;

const ask = <T>(page: Page, type: string, payload: Record<string, unknown> = {}) => page.evaluate(async ({ type, payload }) => {
  const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as { request: (t: string, p: unknown, o: unknown) => Promise<unknown> };
  return request(type, payload, { timeoutMs: 60_000 });
}, { type, payload }) as Promise<T>;

type Branch = { name: string; tip: string; standing: string };
type Item = { id: string; title: string; project: string; settlesBranches: boolean };

const THREE_DAYS_AGO = () => new Date(Date.now() - 3 * 24 * 3600_000);

function git(dir: string, ...args: string[]): string {
  const at = THREE_DAYS_AGO().toISOString();
  return execFileSync('git', ['-C', dir, '-c', 'user.name=Sam', '-c', 'user.email=sam@example.com', '-c', 'commit.gpgsign=false', ...args],
    { encoding: 'utf8', env: { ...process.env, GIT_AUTHOR_DATE: at, GIT_COMMITTER_DATE: at } }).trim();
}

/** A checkout with a remote and three branches of three days ago: one merged, one pushed, one in a worktree with a file nobody committed. */
function makeRepository(root: string, name: string) {
  const [remote, repo, tree] = [`${root}/${name}.git`, `${root}/${name}`, `${root}/${name}-search`];
  const commit = (dir: string, file: string, message: string) => {
    fs.writeFileSync(`${dir}/${file}`, `${message}\n`);
    git(dir, 'add', file);
    git(dir, 'commit', '-q', '-m', message);
  };
  fs.mkdirSync(root, { recursive: true });
  git(root, 'init', '-q', '--bare', '-b', 'main', remote);
  git(root, 'clone', '-q', remote, repo);
  git(repo, 'checkout', '-q', '-B', 'main');
  commit(repo, 'README.md', 'Start');
  git(repo, 'checkout', '-q', '-b', 'fix/login-text');
  commit(repo, 'login.txt', 'Clearer login text');
  git(repo, 'push', '-q', 'origin', 'fix/login-text');
  git(repo, 'checkout', '-q', 'main');
  git(repo, 'merge', '-q', '--no-ff', '-m', 'Merge the login text', 'fix/login-text');
  git(repo, 'push', '-q', '-u', 'origin', 'main');
  git(repo, 'checkout', '-q', '-b', 'try/dark-theme');
  commit(repo, 'theme.txt', 'Try a dark theme');
  git(repo, 'push', '-q', 'origin', 'try/dark-theme');
  git(repo, 'checkout', '-q', 'main');
  git(repo, 'worktree', 'add', '-q', '-b', 'feat/search', tree);
  commit(tree, 'search.txt', 'Search in all projects');
  fs.writeFileSync(`${tree}/notes.txt`, 'not committed\n');
  fs.utimesSync(`${tree}/notes.txt`, THREE_DAYS_AGO(), THREE_DAYS_AGO());
  return { remote, repo, tree };
}

/** Words under the picture, and time to read them; nothing without a recording. */
async function say(page: Page, text: string, seconds = 6) {
  if (!CLIP) return;
  await page.evaluate((text) => {
    const id = 'e2e-caption';
    const el = document.getElementById(id) ?? document.body.appendChild(Object.assign(document.createElement('div'), { id }));
    el.style.cssText = 'position:fixed;left:50%;bottom:28px;transform:translateX(-50%);z-index:2147483647;max-width:78%;padding:12px 20px;border-radius:10px;background:#0b1512;color:#fff;font:600 21px/1.35 system-ui;text-align:center;pointer-events:none;box-shadow:0 4px 24px #0009';
    el.textContent = text;
  }, text);
  await page.waitForTimeout(seconds * 1000);
}
/** A film for other people does not name the machine it was made on. */
const hideHost = (page: Page) => page.addInitScript((name) => {
  const hide = () => {
    const texts = document.createTreeWalker(document.documentElement, NodeFilter.SHOW_TEXT);
    for (let t = texts.nextNode(); t; t = texts.nextNode()) if (t.nodeValue?.includes(name)) t.nodeValue = t.nodeValue.replaceAll(name, 'workbench');
  };
  new MutationObserver(hide).observe(document, { childList: true, subtree: true, characterData: true });
}, os.hostname());
const shot = async (page: Page, name: string) => { if (CLIP) await page.screenshot({ path: `${CLIP}/${name}.png` }); };

async function openProject(page: Page, name: string): Promise<Locator> {
  await page.getByRole('tab', { name: /^Projects/ }).click();
  await page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }).click();
  const frame = page.getByTestId('plan-frame');
  await frame.getByTestId('plan-project-name').filter({ hasText: name }).first().click({ timeout: 60_000 });
  return frame.getByTestId('project-branches');
}

test('work left on branches is shown, dropped on record, or given to an agent', async ({ localPage, browser, baseURL, tempDir }) => {
  test.setTimeout(300_000);
  await resetAppState(localPage);
  const project = CLIP ? 'orchard' : `orchard-${randomUUID().slice(0, 8)}`;
  const { remote, repo, tree } = makeRepository(tempDir.file('work'), project);
  const mine = async (page: Page) => (await ask<{ items: Item[] }>(page, 'backlog:list')).items.filter((i) => i.project.includes(project));
  let page = localPage;
  // A paused backlog starts no agent, whatever is put into it.
  await ask(localPage, 'backlog:pause');
  try {
    const { item } = await ask<{ item: Item }>(localPage, 'backlog:add', { cwd: repo, agent: 'agy', prompt: 'Add an export button' });
    const left = async () => (await ask<{ branches: Branch[] }>(localPage, 'backlog:branches', { project: item.project })).branches;
    expect((await left()).map((b) => `${b.name} ${b.standing}`).sort()).toEqual(['feat/search leftover', 'try/dark-theme leftover']);
    // Both were there before this server first looked at the project: one item for the two, put in by itself.
    await expect.poll(async () => (await mine(localPage)).filter((i) => i.settlesBranches).length, { timeout: 60_000 }).toBe(1);
    await runCommand(localPage, `& '${buildBctl()}' branches list --project '${repo}'`);
    const said = localPage.locator('.desktop-content:not(.hidden) .execution-block').last();
    await expect(said).toContainText('feat/search', { timeout: 30_000 });
    await expect(said).toContainText('last changed');

    const context = CLIP ? await browser.newContext({ baseURL, viewport: { width: 1280, height: 800 }, recordVideo: { dir: CLIP, size: { width: 1280, height: 800 } } }) : null;
    try {
      if (context) {
        page = await context.newPage();
        await hideHost(page);
        await waitForSession(page, '/');
      }
      const list = await openProject(page, project);
      const row = (name: string) => list.getByTestId('branch').filter({ hasText: name });
      await expect(row('feat/search')).toContainText('1 commit, 1 file not committed, changed 3 days ago, by Sam', { timeout: 60_000 });
      await expect(list.getByTestId('branch')).toHaveCount(2);
      await expect(list.getByTestId('branches-hold')).toContainText('Nothing new starts in this project');
      await expect(list.getByTestId('branches-being-settled')).toBeVisible();
      await list.scrollIntoViewIfNeeded();
      await say(page, 'This project has work on two branches that never reached main.');
      await shot(page, '1-left-over');
      await say(page, 'A third branch was merged, so it is not listed.');
      await say(page, 'Nobody touched them for a day. Nothing new starts here until they are merged or dropped.', 7);

      await say(page, 'They were there before the rule, so one item that settles them all is in the backlog already.', 7);
      for (const i of (await mine(page)).filter((i) => i.settlesBranches)) await ask(page, 'backlog:remove', { id: i.id });
      const all = list.getByRole('button', { name: 'Settle them all' });
      await expect(all).toBeVisible({ timeout: 30_000 });
      await say(page, 'Without it, one button puts it there: one agent for all of them, which they do not hold up.', 7);
      await shot(page, '2-settle-all');
      await all.click();
      await expect(list.getByTestId('branches-being-settled')).toBeVisible({ timeout: 30_000 });
      await expect(all).toHaveCount(0);
      expect((await mine(page)).filter((i) => i.settlesBranches)).toHaveLength(1);
      await say(page, 'One agent will merge or drop each branch. You can still decide about one yourself.', 7);
      await shot(page, '3-being-settled');

      await row('feat/search').getByRole('button', { name: 'Drop feat/search' }).click();
      const reason = row('feat/search').getByRole('textbox');
      await say(page, 'Dropping a branch needs a reason.', 4);
      await reason.pressSequentially('The new search page replaces it', { delay: CLIP ? 60 : 0 });
      await say(page, 'Its commits and changed files are kept for 90 days, also the file nobody committed.', 6);
      await shot(page, '4-drop');
      await row('feat/search').getByRole('button', { name: 'Drop it', exact: true }).click();
      await expect(row('feat/search')).toHaveCount(0, { timeout: 60_000 });
      expect(fs.existsSync(tree)).toBe(false);
      expect(git(repo, 'branch', '--list', 'feat/search')).toBe('');
      await say(page, 'The branch and its folder are gone, and the drop is on record.');

      await row('try/dark-theme').getByRole('button', { name: 'Merge try/dark-theme' }).click();
      await expect.poll(async () => (await mine(page)).some((i) => i.title.includes('try/dark-theme')), { timeout: 60_000 }).toBe(true);
      await say(page, '"Merge it" puts an agent\'s task for this branch at the front of the queue.', 7);
      await shot(page, '5-merge');
      const dark = (await left()).find((b) => b.name === 'try/dark-theme')!;
      await ask(page, 'backlog:dropBranch', { project: item.project, branch: dark.name, tip: dark.tip, reason: 'the test is over' });
      await expect(list).toHaveCount(0, { timeout: 60_000 });
      expect(git(remote, 'branch', '--list', 'try/*')).toBe('');
      await expect.poll(async () => (await mine(page)).filter((i) => i.settlesBranches).length, { timeout: 60_000 }).toBe(0);
      await say(page, 'With nothing left on a branch, new work in the project starts again.', 6);
    } finally {
      await context?.close();
    }
  } finally {
    for (const i of await mine(localPage).catch(() => [])) await ask(localPage, 'backlog:remove', { id: i.id }).catch(() => {});
    await ask(localPage, 'backlog:resume').catch(() => {});
    await resetAppState(localPage);
    await closeDockedProcesses(localPage);
  }
});
