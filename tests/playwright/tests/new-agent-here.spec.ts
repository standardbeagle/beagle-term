// e2e: windows: needs bctl beside the dev daemon (the bundled actions run it), which only a Windows Debug build makes
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { gotoApp, readXtermContent, readXtermGeometry, runCommand, statusMenu, textarea } from '../fixtures';

/**
 * "New agent here" (docs/features/ui-actions.md § Bundled actions), the whole chain: a folder's menu in the file tree
 * (or the palette) offers the bundled action its host registered → `action:run` → the daemon runs `bctl agent-here
 * new` → its form (a surface post, `new-agent-here`) opens in front at once because the window just started that run
 * → Start makes the worktree and the daemon places the agent's terminal focused (`desktop:placeRequested {focus}`)
 * and reports a toast (`action:resulted`).
 *
 * Needs a daemon with `uiactions` and a bctl with `agent-here`. Screenshots of the menu, the form and the opened
 * terminal go to ~/.cache/agent-work/beagle-term/new-agent-here/.
 */

const active = '.desktop-content:not(.hidden) ';
const shots = path.join(os.homedir(), '.cache', 'agent-work', 'beagle-term', 'new-agent-here');
fs.mkdirSync(shots, { recursive: true });
const shot = (page: Page, name: string) => page.screenshot({ path: path.join(shots, `${name}.png`) });

const fileTree = (page: Page) => page.locator(`${active}.filetree`);
const rowByName = (page: Page, name: string) =>
  page.locator(`${active}.filetree .node`, { has: page.locator('.name', { hasText: new RegExp(`^${escapeRe(name)}$`) }) });
const queue = (page: Page) => page.getByTestId('notice-column');
const newAgentItem = (page: Page) => page.locator('[data-testid="ui-action-item"]', { hasText: /^\s*New agent here/ });

function escapeRe(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

async function openFileTree(page: Page): Promise<string> {
  if (!(await fileTree(page).isVisible())) await statusMenu(page, 'filetree');
  await expect(fileTree(page).locator('.header')).toBeVisible({ timeout: 15_000 });
  const root = (await fileTree(page).locator('.header .root-label').getAttribute('title'))?.trim();
  expect(root, 'the file tree names its root').toBeTruthy();
  return root!;
}

/**
 * `<root>/<name>/repo`: a clone of a bare `<root>/<name>/remote/repo.git` with one pushed commit. Returns `<root>/<name>`.
 * The remote is named for the repository, as a real one is: the window names a project after its remote.
 */
async function makeRepo(page: Page, root: string, name: string): Promise<string> {
  // Made by the test process itself, which runs on the app's machine: the fixture is not what is under test, and
  // typed into the console it raced the prompt's 30s on a busy box.
  const b = path.join(root, name);
  const remote = path.join(b, 'remote', 'repo.git');
  const repo = path.join(b, 'repo');
  const git = (...args: string[]) => execFileSync('git', args, { stdio: 'ignore', timeout: 60_000 });
  fs.mkdirSync(path.dirname(remote), { recursive: true });
  git('init', '--bare', '-q', remote);
  git('clone', '-q', remote, repo);
  git('-C', repo, '-c', 'user.email=e2e@example.invalid', '-c', 'user.name=e2e', 'commit', '--allow-empty', '-qm', 'init');
  git('-C', repo, 'push', '-q', 'origin', 'HEAD');
  return path.join(root, name);
}

async function removeDir(page: Page, root: string, name: string): Promise<void> {
  await runCommand(page, `Remove-Item -Recurse -Force -ErrorAction SilentlyContinue (Join-Path '${root}' '${name}')`);
}

/** Right-clicks a folder row and waits for its host's actions to join the menu. */
async function folderMenu(page: Page, name: string): Promise<void> {
  const row = rowByName(page, name).first();
  await expect(row).toBeVisible({ timeout: 15_000 });
  await row.locator('.row').click({ button: 'right' });
  await expect(page.locator('.context-menu[aria-label="Folder actions"]')).toBeVisible();
  await expect(newAgentItem(page)).toBeVisible({ timeout: 10_000 });
}

/** The form opened in front by itself: the window started the run that asked it. */
async function expectForm(page: Page) {
  await expect(queue(page)).toBeVisible({ timeout: 30_000 });
  // The form surface renders as a region named by its title; its fields are labelled inputs.
  const form = queue(page).getByRole('region', { name: 'New agent here' });
  await expect(form.getByRole('textbox', { name: 'Branch' })).toBeVisible({ timeout: 10_000 });
  return form;
}

test.beforeEach(async ({ page }) => {
  await gotoApp(page);
});

test('a repository folder\'s "New agent here" asks in one form, makes the worktree and opens the agent focused in it', async ({ page }) => {
  test.setTimeout(180_000);
  const root = await openFileTree(page);
  const name = `nah-${Date.now()}`;
  await makeRepo(page, root, name);
  try {
    await expect(rowByName(page, name).first()).toBeVisible({ timeout: 15_000 });
    await rowByName(page, name).first().locator('.row').click();
    await folderMenu(page, 'repo');
    await shot(page, '1-folder-menu');
    await newAgentItem(page).click();

    const form = await expectForm(page);
    const branch = await form.getByRole('textbox', { name: 'Branch' }).inputValue();
    expect(branch).toMatch(/^agent\//);
    // Choose only once the card has settled (its markdown rendered): an earlier choice can be reset by its first render.
    await expect(form.locator('code').first()).toBeVisible({ timeout: 10_000 });
    const agent = form.getByRole('combobox', { name: 'Agent' });
    await agent.selectOption('shell');
    await expect(agent).toHaveValue('shell');
    await shot(page, '2-form');
    await queue(page).getByRole('button', { name: /^Start$/ }).click();

    // A toast says what was made, and where.
    await expect(page.locator('.toast', { hasText: 'New agent here' }).filter({ hasText: branch })).toBeVisible({ timeout: 60_000 });
    await shot(page, '3-opened-terminal'); // while the toast is up
    // The agent's terminal took the keyboard...
    await expect.poll(() => page.evaluate(() => document.activeElement?.classList.contains('xterm-helper-textarea') ?? false),
      { timeout: 30_000, message: 'the opened terminal is focused' }).toBe(true);
    // ...and stands in <repo-parent>/<repo>-wt/<branch's last part>.
    const slug = branch.split('/').pop()!;
    // The form's column closes a moment later and the tile grows into its place. What a shell prints before that stays
    // broken at a dozen columns. The two folder names then fit on one line, if the shell was told its new size.
    await expect(queue(page)).toBeHidden({ timeout: 15_000 });
    await expect.poll(async () => (await readXtermGeometry(page))?.cols ?? 0,
      { timeout: 15_000, message: 'the tile grew when the form closed' }).toBeGreaterThan(40);
    await page.keyboard.type("($PWD.Path -split '[\\\\/]')[-2..-1] -join '/'");
    await page.keyboard.press('Enter');
    await expect.poll(() => readXtermContent(page), { timeout: 20_000 }).toMatch(new RegExp(`repo-wt[\\\\/]${escapeRe(slug)}`));
    await shot(page, '4-terminal-in-worktree');
    // End the shell, so the worktree folder is not held open when it is removed.
    await page.keyboard.type('exit');
    await page.keyboard.press('Enter');
  } finally {
    // The opened terminal is in front now (as it should be): bring the shell's tab back to type the cleanup.
    await page.locator('.children[data-active] [data-testid="process-row"][data-process-type="powershell"]').first()
      .click({ timeout: 5_000 }).catch(() => {});
    await textarea(page).focus().catch(() => {});
    await removeDir(page, root, name);
  }
});

test('the palette offers "New agent here" for the focused terminal\'s folder and opens the same form', async ({ page }) => {
  test.setTimeout(120_000);
  const root = await openFileTree(page);
  const name = `nah-p-${Date.now()}`;
  const base = await makeRepo(page, root, name);
  try {
    await runCommand(page, `Set-Location '${path.join(base, 'repo')}'`);
    await textarea(page).focus();
    await page.keyboard.press('Control+Alt+G');
    const goto = page.getByRole('dialog', { name: 'Go to terminal' });
    await expect(goto).toBeVisible({ timeout: 5_000 });
    await goto.getByRole('textbox', { name: 'Search terminals' }).fill('New agent here');
    const hit = goto.locator('.row.hit', { hasText: 'New agent here' });
    await expect(hit).toBeVisible({ timeout: 10_000 });
    await shot(page, 'palette');
    await hit.click();

    const form = await expectForm(page);
    await expect(form.getByRole('textbox', { name: 'Branch' })).toHaveValue(/^agent\//);
    await queue(page).getByRole('button', { name: /^Cancel$/ }).click();
  } finally {
    await runCommand(page, `Set-Location '${root}'`);
    await removeDir(page, root, name);
  }
});

test('a folder in no repository asks once whether to start the agent there without a worktree', async ({ page }) => {
  test.setTimeout(120_000);
  const root = await openFileTree(page);
  const name = `nah-plain-${Date.now()}`;
  await runCommand(page, `New-Item -ItemType Directory -Path (Join-Path '${root}' '${name}') | Out-Null`);
  try {
    await folderMenu(page, name);
    await newAgentItem(page).click();
    await expect(queue(page)).toBeVisible({ timeout: 30_000 });
    await expect(queue(page)).toContainText(/without a worktree/i);
    await shot(page, 'no-repo-question');
    await queue(page).locator('[data-testid="post-card"]').getByRole('button', { name: 'Dismiss' }).click();
  } finally {
    await removeDir(page, root, name);
  }
});
