// e2e: linux
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';

test.beforeEach(async ({ localPage }) => { await resetAppState(localPage); });
// A panel is part of the desktop: leave none for the next spec.
test.afterEach(async ({ localPage }) => { await resetAppState(localPage); });

test('Preview rebase shows the result beside the branch as it is, can be edited, and changes nothing', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' });
  const commit = (file: string, text: string, message: string) => {
    writeFileSync(join(repo, file), text);
    git('add', file);
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  commit('list.txt', 'one\n', 'Start');
  git('checkout', '-qb', 'feature');
  commit('filter.txt', 'filter\n', 'Add a filter');
  commit('list.txt', 'one, sorted\n', 'Sort the list');
  commit('help.txt', 'help\n', 'Explain the filter');
  git('checkout', '-q', 'main');
  commit('list.txt', 'one, paged\n', 'Page the list');
  git('checkout', '-q', 'feature');
  writeFileSync(join(repo, 'filter.txt'), 'not committed\n');
  const state = () => [git('for-each-ref'), git('--no-optional-locks', 'status', '--porcelain'), git('count-objects', '-v')].join('\n');
  const before = state();

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  // From the keyboard: the row's buttons fade in on hover, and must still take focus without a mouse.
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');

  const view = page.getByRole('region', { name: 'Rebase preview' });
  await expect(view.getByRole('heading', { name: '3 commits on top of main' })).toBeVisible();
  await expect(view.locator('[data-cell=conflicts]')).toContainText('At least 1');
  await expect(view.locator('[data-cell=uncommitted]')).toContainText('1 file');
  const after = view.getByRole('region', { name: 'After the rebase' });
  await expect(after.getByRole('button')).toHaveText([
    /Explain the filter.*depends on the conflict/s,
    /Sort the list.*Conflict in list\.txt/s,
    /Add a filter.*no conflict/s,
  ]);
  await expect(view).toContainText('cannot apply the result yet');
  const shot = test.info().outputPath('rebase-preview.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-preview', { path: shot, contentType: 'image/png' });

  // Edited: the conflicting commit goes to the bottom, then out.
  await after.getByRole('button', { name: /Sort the list/ }).click();
  await page.keyboard.press('Alt+j');
  await expect(after.getByRole('button')).toHaveText([/Explain the filter/, /Add a filter/, /Sort the list.*Conflict in list\.txt/s]);
  await page.keyboard.press('d');
  await expect(view.getByRole('heading', { name: '3 commits become 2 on top of main' })).toBeVisible();
  await expect(view.locator('[data-cell=conflicts]')).toContainText('None');
  await expect(after.getByRole('button', { name: /Add a filter/ })).toBeFocused();
  const editedShot = test.info().outputPath('rebase-edited.png');
  await view.screenshot({ path: editedShot });
  await test.info().attach('rebase-edited', { path: editedShot, contentType: 'image/png' });
  await page.keyboard.press('Control+z');
  await expect(view.locator('[data-cell=conflicts]')).toContainText('1');
  await page.keyboard.press('Control+Shift+z');
  await expect(view.locator('[data-cell=conflicts]')).toContainText('None');

  // The host keeps the draft: it is there after the window was loaded again.
  await page.reload();
  await expect(view.getByRole('heading', { name: '3 commits become 2 on top of main' })).toBeVisible({ timeout: 60_000 });

  expect(state()).toBe(before);
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe('not committed\n');
});
