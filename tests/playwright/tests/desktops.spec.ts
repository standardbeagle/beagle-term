// e2e: linux
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, tabs, activeTab, newTabButton, executionOutput, clickNewDesktop, runCommand, waitForSession } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('one tab exists on load', async ({ localPage: page }) => {
  await expect(tabs(page)).toHaveCount(1);
  await expect(activeTab(page)).toHaveCount(1);
});

test('new desktop creation adds a second tab', async ({ localPage: page }) => {
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2);
});

test('clicking a tab switches the active desktop', async ({ localPage: page }) => {
  // Create a second desktop
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2);

  // The newly created tab should be active
  const secondTab = tabs(page).nth(1);
  await expect(secondTab).toHaveClass(/active/);

  // Click the first tab to switch back
  const firstTab = tabs(page).nth(0);
  await firstTab.click();
  await expect(firstTab).toHaveClass(/active/);
  await expect(secondTab).not.toHaveClass(/active/);
});

test('state isolation: output in tab 2 not visible in tab 1', async ({ localPage: page }) => {
  const uniqueText = 'beagle-desktop-isolation-test';

  // Run a command on the first (initial) desktop
  await textarea(page).fill(`Write-Output "${uniqueText}"`);
  await textarea(page).press('Enter');
  await expect(executionOutput(page)).toContainText(uniqueText, { timeout: 15_000 });
  await expect(textarea(page)).toBeEnabled({ timeout: 10_000 });

  // Create a second desktop and switch to it
  await clickNewDesktop(page);
  await expect(tabs(page).nth(1)).toHaveClass(/active/);

  // The output from tab 1 should not be visible in the new desktop's view
  await expect(executionOutput(page)).toHaveCount(0);

  // Switch back to tab 1 — output should be there
  await tabs(page).nth(0).click();
  await expect(executionOutput(page)).toContainText(uniqueText);
});

test('rename tab via double-click and Enter commits the new name', async ({ localPage: page }) => {
  const newName = 'my-desktop';

  // Double-click the active tab to start rename
  await activeTab(page).dblclick();

  // Rename input should appear
  const renameInput = page.locator('.tab-rename-input');
  await expect(renameInput).toBeVisible();

  // Clear and type new name, then commit with Enter
  await renameInput.fill(newName);
  await renameInput.press('Enter');

  // Input should be gone; tab name should reflect new name
  await expect(renameInput).not.toBeVisible();
  await expect(activeTab(page).locator('.tab-name')).toHaveText(newName);
});

test('rename tab via double-click and Escape cancels without changing name', async ({ localPage: page }) => {
  // Get the initial name
  const initialName = await activeTab(page).locator('.tab-name').textContent();

  await activeTab(page).dblclick();
  const renameInput = page.locator('.tab-rename-input');
  await expect(renameInput).toBeVisible();

  await renameInput.fill('discard-this-name');
  await renameInput.press('Escape');

  await expect(renameInput).not.toBeVisible();
  await expect(activeTab(page).locator('.tab-name')).toHaveText(initialName ?? '');
});

test('close tab button decreases tab count', async ({ localPage: page }) => {
  // Need at least two tabs for the close button to appear
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2);

  // Verify debug shows count=2
  const debug = page.locator('#store-debug');
  await expect(debug).toHaveAttribute('data-count', '2');

  // Click close on second tab
  const secondTab = tabs(page).nth(1);
  await secondTab.hover();
  await secondTab.locator('.tab-close').click({ force: true });

  // Check if store state actually changed
  await expect(debug).toHaveAttribute('data-count', '1', { timeout: 5000 });
  await expect(tabs(page)).toHaveCount(1);
});

test('a desktop another window shuts down or reopens is so here too, and the next command runs', async ({ localPage: page, browser }) => {
  test.setTimeout(90_000);
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2);
  const id = await page.locator('#store-debug').evaluate(async () =>
    ((await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string } }).desktopStore.activeDesktopId);

  await runCommand(page, 'Write-Output "before-close"');
  await expect(executionOutput(page).last()).toContainText('before-close');

  // The same backend serves both pages, as it does the app's window and a browser.
  const context = await browser.newContext();
  try {
    const other = await context.newPage();
    await waitForSession(other, '/?auto-session');
    await expect(tabs(other)).toHaveCount(2);
    const there = (act: 'closeDesktop' | 'reattachDesktop' | 'shutdownDesktop') => other.evaluate(async ({ act, id }) => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: Record<string, (id: string) => unknown> };
      await desktopStore[act](id);
    }, { act, id });

    await there('closeDesktop');
    await expect(tabs(page)).toHaveCount(1);
    await there('reattachDesktop');
    await expect(tabs(page)).toHaveCount(2);
    await tabs(page).nth(1).click();
    await expect(executionOutput(page).filter({ hasText: 'before-close' }), 'what ran before is back, once').toHaveCount(1);
    await runCommand(page, 'Write-Output "after-reopen"');
    await expect(executionOutput(page).last()).toContainText('after-reopen');
    await there('shutdownDesktop');
    await expect(tabs(page), 'the tab of a desktop that is gone stayed').toHaveCount(1);
    await runCommand(page, 'Write-Output "still-here"');
    await expect(executionOutput(page).last()).toContainText('still-here');
  } finally {
    await context.close();
  }
});
