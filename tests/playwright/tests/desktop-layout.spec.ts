// e2e: linux
/**
 * A desktop saved as a layout file, and opened from another checkout of the same repository (docs/features/desktop-layouts.md):
 * the file is not opened before its config is trusted, its program runs only after Start, and opening it again leads to the
 * desktop that is there. The program is real and writes down each run in the folder it runs in.
 *
 * With BEAGLE_E2E_CLIP=<folder> it also makes the film.
 */
import { execFileSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { activeTab, addDesktop, closeDockedProcesses, desktopSidebar, resetAppState, runCommand, sessionsLens, tabs } from '../fixtures';
import { filmed, say, shot } from '../fixtures/film';

const TITLE = "Trust this project's BeagleTerm config?";
const PROGRAM = `import { appendFileSync } from 'node:fs';
appendFileSync('runs.txt', process.pid + '\\n');
console.log('The shop is ready.');
setInterval(() => {}, 1000);
`;

test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

function checkout(dir: string): { web: string; runs: () => number } {
  const web = join(dir, 'web');
  mkdirSync(web, { recursive: true });
  execFileSync('git', ['init', '-q', dir]);
  writeFileSync(join(web, 'serve.mjs'), PROGRAM);
  const runs = join(web, 'runs.txt');
  return { web, runs: () => (existsSync(runs) ? readFileSync(runs, 'utf8').trim().split('\n').length : 0) };
}

/** A terminal of its own on the desktop in front, started in a folder, as "Terminal here" makes one. */
async function openTerminal(page: Page, cwd: string, command: string, args: string[]): Promise<void> {
  await page.evaluate(async ({ cwd, command, args }) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktopId: string; createPtyProcess(d: string, c: string, a: string[], sm: undefined, o: { cwd: string }): string };
    };
    desktopStore.createPtyProcess(desktopStore.activeDesktopId, command, args, undefined, { cwd });
  }, { cwd, command, args });
}

/** Opens a command of the current desktop's menu. */
async function desktopMenu(page: Page, item: string): Promise<void> {
  await sessionsLens(page).click();
  await activeTab(page).click({ button: 'right' });
  await page.locator('.context-menu').getByRole('menuitem', { name: item, exact: true }).click();
  await expect(page.getByTestId('desktop-layout-dialog')).toBeVisible();
}

test('a saved desktop opens from another checkout once trusted, and its program runs only after Start', async ({ localPage, tempDir, browser, baseURL }) => {
  test.setTimeout(300_000);
  const film = await filmed(browser, baseURL);
  const page = film ?? localPage;
  try {
    if (!film) await resetAppState(page);
    const mine = checkout(tempDir.file('mine/shop'));
    const theirs = checkout(tempDir.file('theirs/shop'));
    const dialog = page.getByTestId('desktop-layout-dialog');
    const entry = dialog.locator('[data-testid="layout-entry"][data-layout="dev"]');

    await test.step('save', async () => {
      // Its own desktop, as the others here: the reset shuts them down, and the first one's console never leaves home.
      await addDesktop(page);
      await runCommand(page, `Set-Location -LiteralPath '${mine.web}'`);
      await openTerminal(page, mine.web, 'node', ['serve.mjs']);
      await expect.poll(mine.runs, { timeout: 60_000 }).toBe(1);
      await say(page, 'A desktop with a console and a program, in a checkout of a repository');
      await desktopMenu(page, 'Save Layout…');
      await dialog.getByTestId('layout-name').fill('dev');
      await say(page, 'Its menu saves the arrangement as a file in that repository', 5);
      await dialog.getByTestId('layout-save').click();
      await expect(dialog).toContainText('Saved as .beagleterm/dev.layout.kdl');
      await expect(dialog).toContainText('your Inbox asks you to trust that again');
      await say(page, 'The file is for your repository: commit it to share it');
      await dialog.getByTestId('layout-done').click();
    });

    const saved = readFileSync(join(mine.web, '../.beagleterm/dev.layout.kdl'), 'utf8');
    expect(saved).toContain('command "node" "serve.mjs"');
    expect(saved).toContain('folder="web"');
    expect(saved).not.toContain(tempDir.path);

    await test.step('not before it is trusted', async () => {
      cpSync(join(mine.web, '../.beagleterm'), join(theirs.web, '../.beagleterm'), { recursive: true });
      await addDesktop(page);
      await runCommand(page, `Set-Location -LiteralPath '${theirs.web}'`);
      await say(page, 'A teammate has the same repository in another folder');
      await desktopMenu(page, 'Open Layout…');
      await expect(entry).toContainText('node serve.mjs');
      await expect(dialog.getByTestId('layout-untrusted')).toContainText('once you trust');
      await expect(entry.getByTestId('layout-open')).toBeDisabled();
      await shot(page, 'untrusted');
      await say(page, 'The file names programs, so nothing opens before this person trusts it');
      await page.keyboard.press('Escape');

      const sidebar = desktopSidebar(page);
      await sidebar.locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
      await sidebar.getByTestId('inbox-needs').locator('.card').filter({ hasText: TITLE }).first().locator('.body').click({ timeout: 60_000 });
      // Two checkouts ask, and the panel goes through them: the question names its folder.
      const column = page.getByTestId('notice-column').filter({ hasText: TITLE });
      const theirQuestion = column.getByRole('article').getByText('theirs/shop');
      await expect(async () => {
        if (await theirQuestion.waitFor({ timeout: 3_000 }).then(() => true, () => false)) return;
        await column.getByTestId('notice-column-next').click({ timeout: 2_000 });
        await expect(theirQuestion).toBeVisible({ timeout: 3_000 });
      }).toPass({ timeout: 60_000 });
      await expect(column).toContainText('node serve.mjs');
      await shot(page, 'question');
      await say(page, 'The question lists every command and every other computer the file names');
      await column.getByRole('button', { name: 'Trust', exact: true }).click();
      await expect(column.getByTestId('post-accepted')).toContainText('can be opened');
      expect(theirs.runs()).toBe(0);
    });

    await test.step('open: it waits for Start', async () => {
      await desktopMenu(page, 'Open Layout…');
      await entry.getByTestId('layout-open').click();
      const waiting = page.locator('.desktop-content:not(.hidden)').getByTestId('waiting-tile');
      await expect(waiting.getByTestId('waiting-command')).toHaveText('node serve.mjs', { timeout: 30_000 });
      await expect(waiting).toContainText(theirs.web);
      await expect(activeTab(page)).not.toContainText('running');
      expect(theirs.runs()).toBe(0);
      await shot(page, 'waiting');
      await say(page, 'The same arrangement, in their folder. The program waits and shows its command', 7);
      await waiting.getByTestId('waiting-start').click();
      await expect.poll(theirs.runs, { timeout: 60_000 }).toBe(1);
      await expect(waiting).toHaveCount(0);
      await say(page, 'It runs after Start');
    });

    await test.step('open again: the same desktop', async () => {
      const before = await tabs(page).count();
      await desktopMenu(page, 'Open Layout…');
      await expect(entry.getByTestId('layout-open')).toContainText('Go to');
      await say(page, 'Opening it again leads to the desktop that is there', 5);
      await entry.getByTestId('layout-open').click();
      await expect(dialog).toHaveCount(0);
      await expect(tabs(page)).toHaveCount(before);
      expect(theirs.runs()).toBe(1);
    });

    // The checkout it was saved in asks too: answered, so that it does not wait in the specs that run after this one.
    await test.step('no question is left open', async () => {
      const sidebar = desktopSidebar(page);
      await sidebar.locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
      const asks = sidebar.getByTestId('inbox-needs').locator('.card').filter({ hasText: TITLE });
      await expect(asks).toHaveCount(1);
      await asks.locator('.body').click();
      const column = page.getByTestId('notice-column').filter({ hasText: 'mine/shop' });
      await column.getByRole('button', { name: 'Ignore', exact: true }).click();
      await expect(asks).toHaveCount(0, { timeout: 15_000 });
    });
  } finally {
    if (film) {
      await resetAppState(page).catch(() => {});
      await film.context().close();
    }
  }
});
