// e2e: linux
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { basename, join } from 'node:path';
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
  await expect(after.locator('[data-side]')).toHaveText([
    /Explain the filter.*depends on the conflict/s,
    /Sort the list.*Conflict in list\.txt/s,
    /Add a filter.*no conflict/s,
  ]);
  await expect(view).toContainText('A commit has a conflict. Choose the commit to answer it, then this can be applied.');
  const shot = test.info().outputPath('rebase-preview.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-preview', { path: shot, contentType: 'image/png' });

  // Edited: the conflicting commit goes to the bottom, then out.
  await after.getByRole('button', { name: /Sort the list/ }).click();
  await page.keyboard.press('Alt+j');
  await expect(after.locator('[data-side]')).toHaveText([/Explain the filter/, /Add a filter/, /Sort the list.*Conflict in list\.txt/s]);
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

  // A new message, saved from the keyboard.
  await after.getByRole('button', { name: /Add a filter/ }).click();
  await page.keyboard.press('r');
  const message = view.getByRole('textbox', { name: /Message of/ });
  await expect(message).toBeFocused();
  await expect(message).toHaveValue('Add a filter');
  await message.fill('Filter the list\n\nIt was too long to read.');
  const writingShot = test.info().outputPath('rebase-message.png');
  await view.screenshot({ path: writingShot });
  await test.info().attach('rebase-message', { path: writingShot, contentType: 'image/png' });
  await page.keyboard.press('Control+Enter');
  await expect(after.locator('[data-side]')).toHaveText([/Explain the filter/, /Filter the list.*new message/s]);

  // Dragged below the other one with the mouse, and back with Undo.
  const top = (await after.getByRole('button', { name: /Explain the filter/ }).boundingBox())!;
  const bottom = (await after.getByRole('button', { name: /Filter the list/ }).boundingBox())!;
  await page.mouse.move(top.x + 40, top.y + top.height / 2);
  await page.mouse.down();
  await page.mouse.move(bottom.x + 40, bottom.y + bottom.height - 4, { steps: 5 });
  await page.mouse.up();
  await expect(after.locator('[data-side]')).toHaveText([/Filter the list/, /Explain the filter/]);
  await page.keyboard.press('Control+z');
  await expect(after.locator('[data-side]')).toHaveText([/Explain the filter/, /Filter the list/]);

  // Both selected with Shift; B shows the branch without the changes for as long as it is held.
  await after.getByRole('button', { name: /Explain the filter/ }).click();
  await page.keyboard.press('Shift+J');
  await expect(view).toContainText('2 commits selected');
  const selectedShot = test.info().outputPath('rebase-selected.png');
  await view.screenshot({ path: selectedShot });
  await test.info().attach('rebase-selected', { path: selectedShot, contentType: 'image/png' });
  await page.keyboard.down('b');
  const without = view.getByRole('region', { name: 'Your branch without changes' });
  await expect(without.locator('[data-side]')).toHaveText([/Explain the filter/, /Sort the list/, /Add a filter/]);
  await page.keyboard.up('b');
  await expect(after.locator('[data-side]')).toHaveText([/Explain the filter/, /Filter the list/]);

  // Found by a word of the message, and ready for the keys.
  await page.keyboard.press('/');
  await expect(view.getByRole('textbox', { name: /Find a commit/ })).toBeFocused();
  await page.keyboard.type('too long');
  await expect(view.getByRole('search')).toContainText('1 of 1');
  await page.keyboard.press('Escape');
  await expect(after.getByRole('button', { name: /Filter the list/ })).toBeFocused();

  // The host keeps the draft: it is there after the window was loaded again.
  await page.reload();
  await expect(view.getByRole('heading', { name: '3 commits become 2 on top of main' })).toBeVisible({ timeout: 60_000 });
  await expect(after.getByRole('button', { name: /Filter the list/ })).toBeVisible();

  expect(state()).toBe(before);
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe('not committed\n');
});

test('Apply moves the branch to the result, leaves uncommitted work alone, and goes back', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trim();
  const commit = (file: string, text: string, message: string) => {
    writeFileSync(join(repo, file), text);
    git('add', file);
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'commit.gpgsign', 'false');
  commit('list.txt', 'one\n', 'Start');
  git('checkout', '-qb', 'feature');
  commit('filter.txt', 'filter\n', 'Add a filter');
  commit('help.txt', 'help\n', 'fixup! Add a filter');
  writeFileSync(join(repo, 'filter.txt'), 'not committed\n');
  writeFileSync(join(repo, 'staged.txt'), 'staged\n');
  git('add', 'staged.txt');
  const old = git('rev-parse', 'feature');
  const files = () => [git('--no-optional-locks', 'status', '--porcelain'), git('ls-files', '--stage')].join('\n');
  const before = files();

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');
  const view = page.getByRole('region', { name: 'Rebase preview' });
  const after = view.getByRole('region', { name: 'After the rebase' });
  await expect(view.getByRole('button', { name: /^Apply/ })).toBeDisabled();
  await expect(view).toContainText('Nothing to apply');

  // Its title asks for the fold, so the view offers it: A goes there and Enter takes it.
  await after.getByRole('button', { name: /fixup! Add a filter/ }).click();
  const suggested = view.getByRole('region', { name: 'Suggested clean-up' });
  // Beside the commits where there is room, above them where there is not.
  const places = async () => [(await suggested.boundingBox())!, (await after.boundingBox())!];
  let [offer, list] = await places();
  expect(offer.x + offer.width).toBeLessThan(list.x);
  const size = page.viewportSize()!;
  await page.setViewportSize({ width: 640, height: size.height });
  await expect.poll(async () => { [offer, list] = await places(); return offer.y + offer.height <= list.y; }).toBe(true);
  await page.setViewportSize(size);
  const suggestedShot = test.info().outputPath('rebase-suggested.png');
  await view.screenshot({ path: suggestedShot });
  await test.info().attach('rebase-suggested', { path: suggestedShot, contentType: 'image/png' });
  await page.keyboard.press('a');
  await expect(suggested.getByRole('button', { name: /Put in the draft/ })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(suggested).toHaveCount(0);
  const apply = view.getByRole('button', { name: 'Apply: 2 commits become 1' });
  await expect(apply).toBeEnabled();
  expect(git('rev-parse', 'feature')).toBe(old);
  await apply.click();

  await expect(view).toContainText('Applied to feature: 2 commits became 1. Your uncommitted changes are as you left them.');
  await expect(after.locator('[data-side]')).toHaveText([/Add a filter/]);
  expect(git('log', '--format=%s', 'main..feature')).toBe('Add a filter');
  expect(files()).toBe(before);
  const shot = test.info().outputPath('rebase-applied.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-applied', { path: shot, contentType: 'image/png' });

  await view.getByRole('button', { name: 'Go back to the earlier commits' }).click();
  await expect(view).toContainText('feature is back on its earlier commits.');
  await expect(after.locator('[data-side]')).toHaveText([/fixup! Add a filter/, /Add a filter/]);
  expect(git('rev-parse', 'feature')).toBe(old);
  expect(files()).toBe(before);

  // The same from the status panel, which has the restore points after the preview is closed.
  const points = () => git('for-each-ref', '--format=%(objectname)', 'refs/beagle/restore').split('\n');
  await page.getByRole('tab', { name: `git status · ${basename(repo)}` }).click({ position: { x: 20, y: 10 } });
  await status.getByRole('button', { name: 'Restore points' }).press('Enter');
  const rows = status.locator('.refs-panel .ref-row');
  await expect(rows).toHaveCount(2);
  await expect(status).toContainText('feature is on these commits now.');
  // The preview read itself again as its tab was left: its answer is not this panel's.
  await expect(status.locator('.branch-name')).toHaveText('feature');
  await rows.first().getByRole('button', { name: 'Go back' }).press('Enter');
  await expect(status).toContainText('2 commits will leave feature. A new restore point keeps them.');
  const restoreShot = test.info().outputPath('restore-points.png');
  await status.screenshot({ path: restoreShot });
  await test.info().attach('restore-points', { path: restoreShot, contentType: 'image/png' });
  await rows.first().getByRole('button', { name: 'Confirm go back' }).press('Enter');
  await expect(rows).toHaveCount(3);
  expect(git('log', '--format=%s', 'main..feature')).toBe('Add a filter');
  await rows.first().getByRole('button', { name: 'Delete' }).press('Enter');
  await expect(status).toContainText('2 commits are on no branch or tag here.');
  await rows.first().getByRole('button', { name: 'Confirm delete' }).press('Enter');
  await expect(rows).toHaveCount(2);
  expect(points()).toHaveLength(2);
  expect(files()).toBe(before);
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe('not committed\n');
});

test('Apply lets git change files, stops at a file of yours, and goes back', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trim();
  const commit = (file: string, message: string) => {
    writeFileSync(join(repo, file), `${message}\n`);
    git('add', file);
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  commit('list.txt', 'Start');
  git('checkout', '-qb', 'feature');
  commit('filter.txt', 'Add a filter');
  git('checkout', '-q', 'main');
  commit('help.txt', 'Add help');
  git('checkout', '-q', 'feature');
  const old = git('rev-parse', 'feature');
  writeFileSync(join(repo, 'help.txt'), 'mine\n');
  writeFileSync(join(repo, 'filter.txt'), 'not committed\n');

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');
  const view = page.getByRole('region', { name: 'Rebase preview' });
  const apply = view.getByRole('button', { name: 'Apply: 1 commit' });
  await expect(view).toContainText('git changes 1 file on disk');
  await apply.click();
  await expect(view.getByRole('alert')).toContainText('help.txt');
  const shot = test.info().outputPath('rebase-in-the-way.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-in-the-way', { path: shot, contentType: 'image/png' });
  expect(git('rev-parse', 'feature')).toBe(old);
  expect(readFileSync(join(repo, 'help.txt'), 'utf8')).toBe('mine\n');
  expect(git('for-each-ref', 'refs/beagle')).toBe('');

  rmSync(join(repo, 'help.txt'));
  await apply.click();
  await expect(view).toContainText('Applied to feature: 1 commit.');
  expect(readFileSync(join(repo, 'help.txt'), 'utf8')).toBe('Add help\n');
  expect(git('status', '--porcelain')).toBe('M filter.txt');

  await view.getByRole('button', { name: 'Go back to the earlier commits' }).click();
  await expect(view).toContainText('feature is back on its earlier commits.');
  expect(existsSync(join(repo, 'help.txt'))).toBe(false);
  expect(git('rev-parse', 'feature')).toBe(old);
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe('not committed\n');
});

test('A conflict is answered in the preview, and Apply uses the answer', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' });
  const commit = (text: string, message: string) => {
    writeFileSync(join(repo, 'list.txt'), text);
    git('add', 'list.txt');
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  commit('one\ntwo\nthree\n', 'Start');
  git('checkout', '-qb', 'feature');
  commit('one\ntwo, sorted\nthree\n', 'Sort the list');
  git('checkout', '-q', 'main');
  commit('one\ntwo, paged\nthree\n', 'Page the list');
  git('checkout', '-q', 'feature');

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');

  const view = page.getByRole('region', { name: 'Rebase preview' });
  const after = view.getByRole('region', { name: 'After the rebase' });
  await after.getByRole('button', { name: /Sort the list.*Conflict in list\.txt/s }).click();
  const question = view.getByRole('region', { name: 'Conflict in list.txt' });
  await expect(question.getByRole('button', { name: 'Save answer' })).toBeDisabled();
  const shot = test.info().outputPath('rebase-question.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-question', { path: shot, contentType: 'image/png' });

  await question.getByRole('button', { name: 'Use this' }).last().click();
  const box = question.getByRole('textbox');
  await expect(box).toHaveValue('one\ntwo, sorted\nthree\n');
  await box.fill('one\ntwo, sorted and paged\nthree\n');
  await question.getByRole('checkbox', { name: /Remember my answer/ }).check();
  await question.getByRole('button', { name: 'Save answer' }).click();
  await expect(view.locator('[data-cell=conflicts]')).toContainText('None');
  await expect(after.getByRole('button', { name: /Sort the list.*with your answer/s })).toBeVisible();
  expect(readFileSync(join(repo, 'list.txt'), 'utf8')).toBe('one\ntwo, sorted\nthree\n');

  await view.getByRole('button', { name: /^Apply/ }).click();
  await expect.poll(() => git('log', '--format=%s', 'feature')).toBe('Sort the list\nPage the list\nStart\n');
  expect(readFileSync(join(repo, 'list.txt'), 'utf8')).toBe('one\ntwo, sorted and paged\nthree\n');
  expect(git('status', '--porcelain')).toBe('');

  // The same conflict again: the answer is there, and can still be changed.
  await view.getByRole('button', { name: /^Go back/ }).first().click();
  await expect.poll(() => git('log', '--format=%s', 'feature')).toBe('Sort the list\nStart\n');
  // It is still selected, as before Apply.
  await expect(after.getByRole('button', { name: /Sort the list.*answered as before/s })).toBeVisible();
  await expect(view.locator('[data-cell=remembered]')).toContainText('1');
  await view.getByRole('button', { name: 'Change', exact: true }).click();
  await expect(question.getByRole('checkbox', { name: /Remember my answer/ })).toBeChecked();
});

test('A changed file goes into the older commit chosen for it, and is uncommitted again after Go back', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trimEnd();
  const commit = (file: string, message: string) => {
    writeFileSync(join(repo, file), `${message}\n`);
    git('add', file);
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'commit.gpgsign', 'false');
  commit('list.txt', 'Start');
  git('checkout', '-qb', 'feature');
  commit('filter.txt', 'Add a filter');
  commit('help.txt', 'Explain the filter');
  writeFileSync(join(repo, 'filter.txt'), 'fixed\n');
  writeFileSync(join(repo, 'help.txt'), 'not for a commit yet\n');
  const old = git('rev-parse', 'feature');
  const files = () => git('--no-optional-locks', 'status', '--porcelain');
  const before = files();

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');
  const view = page.getByRole('region', { name: 'Rebase preview' });
  const open = view.getByRole('region', { name: 'Not committed' });

  await view.getByRole('region', { name: 'After the rebase' }).getByRole('button', { name: /Add a filter/ }).click();
  await page.keyboard.press('u');
  await expect(open.getByRole('button', { name: 'Put filter.txt into Add a filter' })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(open).toContainText('goes into “Add a filter”');
  const apply = view.getByRole('button', { name: /^Apply/ });
  await expect(apply).toBeEnabled();
  const shot = test.info().outputPath('rebase-changed-file.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-changed-file', { path: shot, contentType: 'image/png' });
  expect([git('rev-parse', 'feature'), files()]).toEqual([old, before]);

  await apply.click();
  await expect(view).toContainText('Applied to feature');
  expect(git('log', '--format=%s', 'main..feature')).toBe('Explain the filter\nAdd a filter');
  expect(git('show', 'feature~1:filter.txt')).toBe('fixed');
  expect(files()).toBe(' M help.txt');
  expect(readFileSync(join(repo, 'help.txt'), 'utf8')).toBe('not for a commit yet\n');

  await view.getByRole('button', { name: 'Go back to the earlier commits' }).click();
  await expect(view).toContainText('feature is back on its earlier commits.');
  expect([git('rev-parse', 'feature'), files()]).toEqual([old, before]);
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe('fixed\n');
});

test('One change of a file goes into an older commit, the other stays uncommitted, and Go back undoes it', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trimEnd();
  const text = (first: string, last: string) => `${first}\ntwo\nthree\nfour\n${last}\n`;
  const commit = (file: string, body: string, message: string) => {
    writeFileSync(join(repo, file), body);
    git('add', file);
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'commit.gpgsign', 'false');
  git('config', 'core.autocrlf', 'false');
  commit('list.txt', 'list\n', 'Start');
  git('checkout', '-qb', 'feature');
  commit('filter.txt', text('one', 'five'), 'Add a filter');
  commit('help.txt', 'help\n', 'Explain the filter');
  const mine = text('one, fixed', 'five, not ready');
  writeFileSync(join(repo, 'filter.txt'), mine);
  const old = git('rev-parse', 'feature');

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');
  const view = page.getByRole('region', { name: 'Rebase preview' });
  const open = view.getByRole('region', { name: 'Not committed' });

  await view.getByRole('region', { name: 'After the rebase' }).getByRole('button', { name: /Add a filter/ }).click();
  await open.getByRole('button', { name: 'Choose changes of filter.txt' }).press('Enter');
  await open.getByRole('checkbox', { name: 'filter.txt, line 1' }).check();
  const shot = async (name: string) => {
    const path = test.info().outputPath(`${name}.png`);
    await view.screenshot({ path });
    await test.info().attach(name, { path, contentType: 'image/png' });
  };
  await shot('rebase-chosen-changes');
  await page.keyboard.press('Control+Enter');
  await expect(open).toContainText('1 change goes into “Add a filter”, the rest stays uncommitted');
  const apply = view.getByRole('button', { name: /^Apply/ });
  await expect(apply).toBeEnabled();
  await shot('rebase-chosen-changes-put');

  await apply.click();
  await expect(view).toContainText('Applied to feature');
  expect(git('show', 'feature~1:filter.txt')).toBe(text('one, fixed', 'five').trimEnd());
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe(mine);
  expect(git('diff', '-U0', '--', 'filter.txt')).toContain('-five\n+five, not ready');
  expect(git('diff', '-U0', '--', 'filter.txt')).not.toContain('one, fixed');

  await view.getByRole('button', { name: 'Go back to the earlier commits' }).click();
  await expect(view).toContainText('feature is back on its earlier commits.');
  expect(git('rev-parse', 'feature')).toBe(old);
  expect(readFileSync(join(repo, 'filter.txt'), 'utf8')).toBe(mine);
  expect(git('--no-optional-locks', 'status', '--porcelain')).toBe(' M filter.txt');
});

test('A commit is split, a part of it goes into another commit, and Go back puts it together again', async ({ localPage: page, tempDir }) => {
  const repo = tempDir.path;
  const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trimEnd();
  const commit = (message: string, files: Record<string, string>) => {
    for (const [file, text] of Object.entries(files)) writeFileSync(join(repo, file), text);
    git('add', '.');
    git('commit', '-qm', message);
  };
  git('init', '-q', '-b', 'main');
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.invalid');
  git('config', 'commit.gpgsign', 'false');
  git('config', 'core.autocrlf', 'false');
  commit('Start', { 'list.txt': 'one\ntwo\nthree\nfour\nfive\n' });
  git('checkout', '-qb', 'feature');
  commit('Add help', { 'help.txt': 'help\n' });
  commit('Sort the list', { 'list.txt': 'ONE\ntwo\nthree\nfour\nFIVE\n', 'help.txt': 'help\nmore help\n', 'notes.txt': 'new\n' });
  writeFileSync(join(repo, 'notes.txt'), 'not committed\n');
  const old = git('rev-parse', 'feature');
  const files = () => [git('--no-optional-locks', 'status', '--porcelain'), readFileSync(join(repo, 'notes.txt'), 'utf8')];
  const before = files();

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');
  const view = page.getByRole('region', { name: 'Rebase preview' });
  const after = view.getByRole('region', { name: 'After the rebase' });
  const split = view.getByRole('region', { name: 'Split “Sort the list”' });
  const picture = async (name: string) => {
    const shot = test.info().outputPath(`${name}.png`);
    await view.screenshot({ path: shot });
    await test.info().attach(name, { path: shot, contentType: 'image/png' });
  };

  // The last line of the list becomes a commit of its own.
  await after.getByRole('button', { name: /Sort the list/ }).click();
  await page.keyboard.press('x');
  await split.getByRole('checkbox', { name: 'list.txt, line 5' }).check();
  await expect(split).toContainText('1 of 4 changes chosen');
  await split.getByRole('textbox').fill('Shout at the end');
  await picture('rebase-split');
  await split.getByRole('textbox').press('Control+Enter');
  await expect(after.locator('[data-side]')).toHaveText([/Sort the list.*part 2 of 2/s, /Shout at the end.*part 1 of 2/s, /Add help/]);
  await expect(view.getByRole('heading', { name: /2 commits become 3/ })).toBeVisible();

  // The help goes to where it belongs.
  await after.getByRole('button', { name: /Sort the list/ }).click();
  await page.keyboard.press('m');
  await split.getByRole('checkbox', { name: 'help.txt', exact: true }).check();
  await page.keyboard.press('m');
  await expect(view).toContainText('Move 1 change from “Sort the list” into which commit?');
  await picture('rebase-move');
  await after.getByRole('button', { name: /Add help/ }).click();
  await expect(after.locator('[data-side]')).toHaveText([/Sort the list/, /Shout at the end/, /Add help.*1 folded in/s]);
  await expect(view.locator('[data-cell=files]')).toContainText('The same as now');
  const apply = view.getByRole('button', { name: /^Apply/ });
  await expect(apply).toBeEnabled();
  await picture('rebase-split-moved');
  expect([git('rev-parse', 'feature'), files()]).toEqual([old, before]);

  await apply.click();
  await expect(view).toContainText('Applied to feature');
  expect(git('log', '--format=%s', 'main..feature')).toBe('Sort the list\nShout at the end\nAdd help');
  expect(git('show', 'feature~2:help.txt')).toBe('help\nmore help');
  expect(git('show', 'feature~1:list.txt')).toBe('one\ntwo\nthree\nfour\nFIVE');
  expect(git('diff', old, 'feature')).toBe('');
  expect(files()).toEqual(before);

  await view.getByRole('button', { name: 'Go back to the earlier commits' }).click();
  await expect(view).toContainText('feature is back on its earlier commits.');
  expect([git('rev-parse', 'feature'), files()]).toEqual([old, before]);
});

test('Each commit of the result is tested before Apply, and an edit keeps the results that still hold', async ({ localPage: page, tempDir }) => {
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
  commit('.gitignore', 'packages\n', 'Start');
  git('checkout', '-qb', 'feature');
  commit('filter.txt', 'filter\n', 'Add a filter');
  commit('list.txt', 'half done\n', 'Sort the list');
  commit('list.txt', 'sorted\n', 'Finish the sorting');
  const state = () => [git('for-each-ref'), git('--no-optional-locks', 'status', '--porcelain', '--ignored')].join('\n');
  const before = state();

  await runCommand(page, `cd '${repo}'`);
  await runCommand(page, 'Get-GitStatus');
  const status = page.getByTestId('widget-panel-view').filter({ hasText: 'Branches' });
  await status.getByRole('button', { name: /Branches/ }).first().click();
  await status.getByRole('button', { name: 'Preview rebase' }).press('Enter');
  const view = page.getByRole('region', { name: 'Rebase preview' });
  const after = view.getByRole('region', { name: 'After the rebase' });
  await view.getByText('Test each commit').click();
  await view.getByLabel('Run once first').fill('touch packages');
  await view.getByLabel('Command', { exact: true }).fill('test -e packages && ! grep half list.txt');
  await view.getByRole('button', { name: 'Test 3 commits' }).click();

  await expect(after.locator('[data-side]')).toHaveText([/Finish the sorting.*passed/s, /Sort the list.*failed/s, /Add a filter.*passed/s]);
  await expect(view).toContainText('1 of 3 commits fails.');
  await after.getByRole('button', { name: /Sort the list/ }).click();
  await expect(view.locator('.detail pre').last()).toContainText('half done');
  const shot = test.info().outputPath('rebase-tested.png');
  await view.screenshot({ path: shot });
  await test.info().attach('rebase-tested', { path: shot, contentType: 'image/png' });

  // Folded together, the commit has the files that passed: nothing has to run again.
  await after.getByRole('button', { name: /Finish the sorting/ }).click();
  await page.keyboard.press('f');
  await expect(after.locator('[data-side]')).toHaveText([/Sort the list.*passed/s, /Add a filter.*passed/s]);
  await expect(view).toContainText('All 2 commits pass.');
  expect(state()).toBe(before);
});
