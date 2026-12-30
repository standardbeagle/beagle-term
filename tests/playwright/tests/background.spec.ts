// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, sidebar, sidebarToggleBtn, showDock, workItems, clearBackgroundWork } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('the dock opens and shows nothing when nothing runs in the background', async ({ localPage: page }) => {
  const bgBtn = sidebarToggleBtn(page);

  // Initially hidden
  await expect(sidebar(page)).not.toBeVisible();

  // Click the BG toggle
  await bgBtn.click();
  await expect(sidebar(page)).toBeVisible();

  // A terminal an earlier spec left running with no desktop (the e2e daemon outlives the backend's batch
  // restarts) is an item here, and the dock is then rightly not empty. End those first: this test is about
  // the empty state, not about what earlier specs leaked.
  await clearBackgroundWork(page);
  await expect(workItems(page)).toHaveCount(0);
  await expect(sidebar(page).locator('[data-work-column]')).toHaveCount(0);
  await expect(sidebar(page).getByTestId('dock-tasks')).toHaveCount(0);
});

test('a running job is an item of the dock; pressing it opens its output, Stop ends it', async ({ localPage: page }) => {
  await textarea(page).fill("Start-Job { Write-Output 'job-says-hello'; Start-Sleep 120 }");
  await textarea(page).press('Enter');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });

  // A job does not bring a put-away dock back (dock.svelte.ts): it is there for when it is opened.
  await expect(sidebar(page)).not.toBeVisible();
  await showDock(page);

  const job = workItems(page).and(page.locator('[data-source="job"]'));
  await expect(job).toHaveCount(1, { timeout: 15_000 });
  await expect(job).toHaveAttribute('data-kind', 'job');
  await expect(job).toHaveAttribute('data-view', 'icon');

  await job.click();
  await expect(page.getByTestId('work-output-text')).toContainText('job-says-hello', { timeout: 15_000 });
  await page.getByTestId('work-output-stop').click();
  // Stopped by the user is no failure: it leaves the dock.
  await expect(job).toHaveCount(0, { timeout: 15_000 });
  await page.getByTestId('work-output-close').click();
  await expect(page.getByTestId('work-output')).toHaveCount(0);
});

test('a job that finished well is not drawn; the dock menu lists it and opens its output', async ({ localPage: page }) => {
  await showDock(page);
  await clearBackgroundWork(page);
  await textarea(page).fill("Start-Job -Name tidy-up { Write-Output 'job-done' } | Out-Null");
  await textarea(page).press('Enter');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });

  const finished = page.getByTestId('dock-menu-finished').filter({ hasText: 'tidy-up' });
  await expect(async () => {
    await page.keyboard.press('Escape');
    await sidebar(page).getByTestId('dock-view-menu').click();
    await expect(finished).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await expect(finished).toContainText('(done)');
  await expect(workItems(page)).toHaveCount(0);
  await finished.click();
  await expect(page.getByTestId('work-output-text')).toContainText('job-done', { timeout: 15_000 });
  await page.getByTestId('work-output-remove').click();
  await expect(page.getByTestId('work-output')).toHaveCount(0, { timeout: 10_000 });
});

test('Clear finished takes away all that finished, for good, and leaves what still runs', async ({ localPage: page }) => {
  await showDock(page);
  await clearBackgroundWork(page);
  const run = async (line: string) => {
    await textarea(page).fill(line);
    await textarea(page).press('Enter');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
  };
  await run("Start-Job -Name still-going { Start-Sleep 300 } | Out-Null; Start-Job -Name done-a { 1 } | Out-Null; Start-Job -Name done-b { 2 } | Out-Null");

  const menu = sidebar(page).getByTestId('dock-view-menu');
  const clear = page.getByTestId('dock-menu-clear-finished');
  await expect(async () => {
    await page.keyboard.press('Escape');
    await menu.click();
    await expect(clear).toHaveText('Clear finished (2)', { timeout: 1_000 });
  }).toPass({ timeout: 30_000 });
  await clear.click();

  // The session's own answer, not only the window's list.
  await run("(Get-Job | ForEach-Object Name) -join ',' | ForEach-Object { \"left: $_\" }");
  await expect(page.locator('.desktop-content:not(.hidden)').getByText('left: still-going', { exact: true })).toBeVisible({ timeout: 15_000 });
  await expect(workItems(page)).toHaveCount(1);
  await menu.click();
  await expect(page.getByTestId('dock-menu-work')).toBeVisible();
  await expect(clear).toHaveCount(0);
  await expect(page.getByTestId('dock-menu-finished')).toHaveCount(0);
  await page.keyboard.press('Escape');
  await clearBackgroundWork(page);
});

test('BG sidebar toggle closes sidebar', async ({ localPage: page }) => {
  const bgBtn = sidebarToggleBtn(page);

  // Open sidebar via toggle
  await bgBtn.click();
  await expect(sidebar(page)).toBeVisible();

  // Close sidebar via toggle
  await bgBtn.click();
  await expect(sidebar(page)).not.toBeVisible();
});

test('background work lives on the dock — one rail, named "Dock"', async ({ localPage: page }) => {
  const bgBtn = sidebarToggleBtn(page);

  await bgBtn.click();
  await expect(sidebar(page)).toBeVisible();

  // One rail, named Dock. What runs in the background is among its items, not a column of its own.
  await expect(sidebar(page)).toHaveAttribute('aria-label', 'Dock');
  await expect(sidebar(page).getByTestId('dock-background')).toHaveCount(0);
  // The old second panel is gone, not merely hidden.
  await expect(page.locator('aside.sidebar')).toHaveCount(0);
});
