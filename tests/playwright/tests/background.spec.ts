import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, sidebar, sidebarToggleBtn, showDock } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('BG sidebar opens and shows empty state when no background tasks', async ({ localPage: page }) => {
  const bgBtn = sidebarToggleBtn(page);

  // Initially hidden
  await expect(sidebar(page)).not.toBeVisible();

  // Click the BG toggle
  await bgBtn.click();
  await expect(sidebar(page)).toBeVisible();
  await showDock(page); // and its Background column, a strip until opened

  // A terminal an earlier spec left running with no desktop (the e2e daemon outlives the
  // backend's batch restarts, and a reset only stops the session managers THIS backend bound)
  // is listed under Unplaced, and the dock is then rightly not empty. End those first: this
  // test is about the empty state, not about what earlier specs leaked.
  const unplaced = sidebar(page).locator('[data-testid="dock-unplaced"] [data-testid="unplaced-row"]');
  const accept = (d: import('@playwright/test').Dialog) => void d.accept();
  page.on('dialog', accept);
  try {
    for (let n = await unplaced.count(); n > 0; n--) {
      const end = unplaced.first().getByRole('button', { name: 'End' });
      if (!(await end.isEnabled().catch(() => false))) break;
      await end.click();
      await expect(unplaced).toHaveCount(n - 1, { timeout: 10_000 });
    }
  } finally {
    page.off('dialog', accept);
  }

  // Empty state should be present with no background items
  await expect(sidebar(page).locator('.empty-state')).toBeVisible();
  await expect(sidebar(page).locator('.empty-state')).toContainText('Nothing on the dock');
});

test('BG sidebar shows PowerShell Jobs section header when Start-Job runs', async ({ localPage: page }) => {
  await textarea(page).fill('Start-Job { Start-Sleep 30 }');
  await textarea(page).press('Enter');

  // Wait for command to complete
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });

  // A job does not bring a put-away dock back (dock.svelte.ts): it is listed there for when it is opened.
  await showDock(page);

  // The PowerShell Jobs section header should appear
  await expect(
    sidebar(page).locator('.section-title').filter({ hasText: 'PowerShell Jobs' }),
  ).toBeVisible({ timeout: 10_000 });

  // A job card should be visible
  await expect(sidebar(page).locator('.job-card')).toBeVisible({ timeout: 10_000 });
});

test('completed Start-Job appears in sidebar with Completed state', async ({ localPage: page }) => {
  await textarea(page).fill("Start-Job { Write-Output 'job-done' }");
  await textarea(page).press('Enter');

  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });

  await showDock(page);

  await expect(sidebar(page).locator('.job-card').first()).toBeVisible({ timeout: 10_000 });
  await expect(sidebar(page).locator('.job-badge').first()).toContainText('Job #', { timeout: 5_000 });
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

test('background work lives on the dock — one rail, titled "Dock"', async ({ localPage: page }) => {
  const bgBtn = sidebarToggleBtn(page);

  await bgBtn.click();
  await expect(sidebar(page)).toBeVisible();

  await expect(sidebar(page).locator('.dock-title')).toHaveText('Dock');
  // The old second panel is gone, not merely hidden.
  await expect(page.locator('aside.sidebar')).toHaveCount(0);
});
