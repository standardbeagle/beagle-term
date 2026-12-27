// e2e: linux
/**
 * Enhanced commands (docs/features/enhanced-commands.md): a typed `git status` opens the status view, an option the
 * view cannot honour and Ctrl+Enter run git itself, and the settings swap the two — here and on an SSH host, whose
 * own daemon decides.
 */
import { test, expect, type Page } from '@playwright/test';
import { checkSshFixture, gotoApp, gotoAppWithConnection, openSettings, runCommand, sshFixtureSkipReason, textarea } from '../fixtures';
import { cleanupGitRepository, seedGitRepository } from '../fixtures/git-capability';

const SSH_URI = 'workspace://testuser@beagle-test-ssh';
const active = '.desktop-content:not(.hidden)';
const blocks = (page: Page) => page.locator(`${active} .execution-block`);
const hint = (page: Page) => page.locator(`${active} [data-testid="enhanced-hint"]`);
const VIEW = 'Git status view';

/** Types `line` and presses `key`; the block it makes in the same console, finished. */
async function run(page: Page, line: string, key: 'Enter' | 'Control+Enter', expectHint = true) {
  const before = await blocks(page).count();
  await textarea(page).fill(line);
  if (expectHint) await expect(hint(page)).toBeVisible();
  await textarea(page).press(key);
  await expect(blocks(page)).toHaveCount(before + 1, { timeout: 15_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const block = blocks(page).last();
  await expect(block).toContainText(line);
  // git runs in a terminal, and a terminal that starts takes what is typed after the line that started it.
  await expect(block.locator('.badge.success')).toHaveCount(1, { timeout: 30_000 });
  return block;
}

const view = (block: ReturnType<typeof blocks>) => block.getByTestId('execution-enhanced');

/** The interactive status panel the view opens, in front of the pane's shell. */
const panel = (page: Page) => page.locator(active).getByRole('region', { name: 'Git status', exact: true });

async function typedGitStatus(page: Page, shot: string) {
  await textarea(page).fill('git status');
  await expect(hint(page)).toContainText(VIEW);
  await expect(hint(page)).toContainText('standard');
  await page.screenshot({ path: test.info().outputPath(`${shot}-hint.png`) });

  const enhanced = await run(page, 'git status', 'Enter');
  await expect(view(enhanced)).toHaveText(VIEW);
  await expect(panel(page).getByRole('button', { name: 'Stage untracked.txt' })).toBeVisible({ timeout: 15_000 });
  await page.screenshot({ path: test.info().outputPath(`${shot}-view.png`) });

  const standard = await run(page, 'git status', 'Control+Enter');
  await expect(view(standard)).toHaveCount(0);
  await expect(standard).toContainText('On branch main');
  await expect(standard, 'the panel hides what git printed').toBeVisible();
  await expect(panel(page)).toBeHidden();
  await page.screenshot({ path: test.info().outputPath(`${shot}-standard.png`) });

  await run(page, 'git status', 'Enter');
  await expect(panel(page), 'the view opened again stayed behind').toBeVisible();
}

test.describe('enhanced commands', () => {
  test.beforeEach(async ({ page }) => {
    test.setTimeout(180_000);
    await gotoApp(page);
    await seedGitRepository(page, 'local');
  });
  test.afterEach(async ({ page }) => { await cleanupGitRepository(page, 'local').catch(() => {}); });

  test('git status opens the view, and Ctrl+Enter runs git', async ({ page }) => {
    await typedGitStatus(page, 'local');
  });

  test('git status --porcelain is git\'s own, with no hint', async ({ page }) => {
    await textarea(page).fill('git status');
    await expect(hint(page)).toBeVisible();
    await textarea(page).fill('git status --porcelain');
    await expect(hint(page)).toHaveCount(0);
    const block = await run(page, 'git status --porcelain', 'Enter', false);
    await expect(view(block)).toHaveCount(0);
    await expect(block).toContainText('?? untracked.txt');
  });

  test('git rebase opens the preview on the commit named, and leaves the branch alone', async ({ page }) => {
    await runCommand(page, 'git commit --quiet -am second; git rev-parse HEAD~1');
    const enhanced = await run(page, 'git rebase -i HEAD~1', 'Enter');
    await expect(view(enhanced)).toHaveText('Rebase preview');
    const preview = page.locator(active).getByRole('region', { name: 'Rebase preview', exact: true });
    await expect(preview).toContainText('second', { timeout: 15_000 });
    await page.screenshot({ path: test.info().outputPath('rebase-view.png') });
    const moves = await run(page, 'git --no-pager reflog --format=%gs', 'Enter', false);
    await expect(moves).toContainText('second');
    await expect(moves, 'opening the preview rewrote the branch').not.toContainText('rebase');

    const standard = await run(page, 'git rebase --autosquash HEAD~1', 'Enter', false);
    await expect(view(standard)).toHaveCount(0);
  });

  test('Run standard on the block runs the command itself; the block survives a reload with its mark', async ({ page }) => {
    const enhanced = await run(page, 'git status', 'Enter');
    await expect(view(enhanced)).toHaveText(VIEW);
    const before = await blocks(page).count();
    // The panel is in front: the block that opened it is on the shell's tab.
    await page.locator(active).getByRole('tab', { name: /^PowerShell/ }).click();
    await enhanced.hover();
    await enhanced.getByTestId('execution-run-standard').click();
    await expect(blocks(page)).toHaveCount(before + 1, { timeout: 15_000 });
    await expect(view(blocks(page).last())).toHaveCount(0);
    await expect(blocks(page).last()).toContainText('On branch main', { timeout: 30_000 });

    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
    await expect(blocks(page).filter({ has: page.getByTestId('execution-enhanced') }).last()).toContainText('git status', { timeout: 30_000 });
  });

  test('Settings: Enter can run the standard command, Ctrl+Enter then opens the view', async ({ page }) => {
    const openRules = async () => {
      await openSettings(page);
      await page.getByRole('navigation', { name: 'Settings categories' }).getByRole('button', { name: /Shell/ }).click();
      await page.getByTestId('enhanced-commands').first().scrollIntoViewIfNeeded();
    };
    const close = () => page.getByRole('button', { name: 'Close settings' }).click();
    await openRules();
    await page.screenshot({ path: test.info().outputPath('settings.png') });
    await page.getByRole('radio', { name: /^The standard command/ }).click();
    await close();
    try {
      const enter = await run(page, 'git status', 'Enter');
      await expect(view(enter)).toHaveCount(0);
      const other = await run(page, 'git status', 'Control+Enter');
      await expect(view(other)).toHaveText(VIEW);
    } finally {
      await openRules();
      await page.getByTestId('enhanced-reset').click();
      await page.getByRole('button', { name: 'Reset', exact: true }).click();
      await close();
    }
  });
});

test('on an SSH host its own daemon decides, the same way', async ({ page }) => {
  test.setTimeout(240_000);
  test.skip(!(await checkSshFixture()), sshFixtureSkipReason());
  await gotoAppWithConnection(page, SSH_URI);
  await seedGitRepository(page, 'ssh');
  try {
    await typedGitStatus(page, 'ssh');
  } finally {
    await cleanupGitRepository(page, 'ssh').catch(() => {});
  }
});
