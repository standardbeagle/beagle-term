// e2e: windows: failed on the Linux tier (run 2026-12-13), cause not yet known; investigate before moving
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, showTasks, textarea } from '../fixtures';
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
    test.setTimeout(120_000);
    // A spec before this one may have reset the backend (stalled-requests' SSH test does), which
    // ends this page's session without the page knowing: the seed command then never ran.
    await resetAppState(localPage);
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
    // A task does not bring a put-away dock back (dock.svelte.ts): open it as a user would.
    await showTasks(page);

    // The worker's own working directory is the task worktree, not the checkout it was typed in.
    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText('.task-', { timeout: 30_000 });

    await card.getByRole('button', { name: 'Finish' }).click();
    await expect(page.locator('[data-testid="task-card"]')).toHaveCount(0, { timeout: 30_000 });

    await runCommand(page, `git -C '${repo}' worktree list`);
    const out = await page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last().innerText();
    expect(out).not.toContain('.task-');
  });

  test('Finish pressed while the worker starts ends it and leaves no folder', async ({ localPage: page }) => {
    const ta = textarea(page);
    // It never ends by itself, and on Windows nobody can delete the folder it runs in.
    await ta.fill('/task Still starting -- pwsh -NoProfile -Command "Start-Sleep 600"');
    await ta.press('Enter');
    const cards = page.locator('[data-testid="task-card"]');
    await expect(cards).toHaveCount(1, { timeout: 30_000 });
    await showTasks(page);
    const worktree = (await cards.locator('.task-title').getAttribute('title'))!;
    expect(worktree).toContain('.task-still-starting-');

    await cards.getByRole('button', { name: 'Finish' }).click();
    await expect(cards).toHaveCount(0, { timeout: 60_000 });

    await runCommand(page, `"folder left: $(Test-Path -LiteralPath '${worktree}')"`);
    await expect(page.locator('.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block').last())
      .toContainText('folder left: False');
  });

  test('tasks on the dock sort by dragging the card or its handle, and the order survives a reload', async ({ localPage: page }) => {
    test.setTimeout(150_000);
    const cards = page.locator('[data-testid="task-card"]');
    const titles = () => cards.locator('.task-title').allInnerTexts();
    // A drop animates: the dropped card eases home (.settling, a transform transition) and the card
    // it passed slides into its slot (animate:flip, 200ms). A bounding box read during that is where
    // the card is DRAWN mid-flight, and a press there lands on whatever is drawn there by the time it
    // arrives — the next drag picked up the wrong card and left the order as it was. Measure only
    // once the list is still, as a user's eye does.
    const list = page.getByRole('list', { name: 'Tasks', exact: true });
    const still = () => expect.poll(() => list.evaluate((el) =>
      el.getAnimations({ subtree: true }).filter((a) => a.effect?.getComputedTiming().endTime !== Infinity).length
      + el.querySelectorAll('.sortable-item.settling, .sortable-item.dragging').length)).toBe(0);

    for (const title of ['Sort one', 'Sort two']) {
      const ta = textarea(page);
      await ta.fill(`/task ${title} -- pwsh -NoProfile -Command "Start-Sleep 1"`);
      await ta.press('Enter');
      await expect(cards.filter({ hasText: title })).toHaveCount(1, { timeout: 30_000 });
      await showTasks(page);
    }
    await expect.poll(titles).toEqual(['Sort one', 'Sort two']);

    // The second card by its body (its title, not a button) above the first: the whole card is grabbed.
    await still();
    let from = (await cards.nth(1).locator('.task-title').boundingBox())!;
    let to = (await cards.nth(0).locator('.task-title').boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y - 4, { steps: 10 });
    await expect(page.locator('.sortable-item.dragging [data-testid="task-card"]')).toHaveCount(1);
    await page.mouse.up();
    await expect.poll(titles).toEqual(['Sort two', 'Sort one']);
    await expect(page.locator('.sortable-item.dragging')).toHaveCount(0);

    // The handle on the left drags too.
    const handles = page.getByTestId('task-drag-handle');
    await expect(handles).toHaveCount(2);
    await still();
    from = (await handles.nth(1).boundingBox())!;
    to = (await handles.nth(0).boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(to.x + to.width / 2, to.y - 4, { steps: 10 });
    await page.mouse.up();
    await expect.poll(titles).toEqual(['Sort one', 'Sort two']);

    // Alt+Up on a card's button moves that card.
    await still();
    await cards.nth(1).getByRole('button', { name: 'Diff' }).focus();
    await page.keyboard.press('Alt+ArrowUp');
    await expect.poll(titles).toEqual(['Sort two', 'Sort one']);

    // The order is this window's preference (dock.taskOrder); the tasks are the daemon's.
    await page.reload();
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 45_000 });
    await expect(cards).toHaveCount(2, { timeout: 30_000 });
    await expect.poll(titles).toEqual(['Sort two', 'Sort one']);

    for (let i = 0; i < 2; i++) {
      await cards.first().getByRole('button', { name: 'Finish' }).click();
      await expect(cards).toHaveCount(1 - i, { timeout: 30_000 });
    }
  });
});
