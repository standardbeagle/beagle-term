import { test, expect } from '../fixtures/shared';
import { runCommand, textarea } from '../fixtures';
import { seedGitRepository, cleanupGitRepository } from '../fixtures/git-capability';

/**
 * `/task`: a branch in its own worktree with the worker started INSIDE it. Real git on the local
 * daemon; the worker is a one-shot that prints where it ran, so the assertion is on the process's
 * own cwd rather than on anything the UI claims.
 */
test.describe.configure({ mode: 'serial' });

test.describe('tasks', () => {
  let repo = '';

  test.beforeAll(async ({ localPage }) => {
    repo = await seedGitRepository(localPage, 'local');
  });

  test.afterAll(async ({ localPage }) => {
    await cleanupGitRepository(localPage, 'local').catch(() => {});
  });

  test('/task cuts a worktree, runs the worker in it, and Finish removes it', async ({ localPage: page }) => {
    const ta = textarea(page);
    await ta.fill('/task Fix login -- pwsh -NoProfile -Command "(Get-Location).Path; Start-Sleep 1"');
    await ta.press('Enter');

    const card = page.locator('[data-testid="task-card"]').first();
    await expect(card).toContainText('Fix login', { timeout: 30_000 });

    // The worker's own working directory is the task worktree, not the checkout it was typed in.
    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText('.task-', { timeout: 30_000 });

    await card.getByRole('button', { name: 'Finish' }).click();
    await expect(page.locator('[data-testid="task-card"]')).toHaveCount(0, { timeout: 30_000 });

    await runCommand(page, `git -C '${repo}' worktree list`);
    const out = await page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last().innerText();
    expect(out).not.toContain('.task-');
  });
});
