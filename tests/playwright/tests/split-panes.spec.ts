/**
 * Split panes: Ctrl+Alt+S shows a second terminal of the same desktop beside the foreground one.
 * Clicking a pane makes it the foreground (the target of the command input); the marker run in
 * each lands in its own pane.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function addSecondProcess(page: import('@playwright/test').Page) {
  // The app state outlives a test, so count what is there rather than assume one terminal.
  // The taskbar is hidden while there is a single terminal, so 0 tabs means 1 terminal.
  const before = Math.max(1, await page.locator('.children[data-active] [data-testid="process-row"]').count());
  // Shift+Alt+N opens the new-process popup; `local` in its autocomplete adds a local terminal.
  await page.keyboard.press('Shift+Alt+N');
  const auto = page.locator('.autocomplete-input');
  await expect(auto).toBeVisible({ timeout: 5_000 });
  await auto.fill('local');
  await auto.press('Enter');
  await expect(page.locator('.children[data-active] [data-testid="process-row"]')).toHaveCount(before + 1, { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

test('a split shows both terminals, and a click moves the input between them', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addSecondProcess(page);
  await runCommand(page, 'echo RIGHT_MARK');

  await page.keyboard.press('Control+Alt+s');
  const panes = page.getByTestId('split-panes');
  await expect(panes).toBeVisible({ timeout: 5_000 });
  await expect(page.getByTestId('pane-main')).toContainText('LEFT_MARK');
  await expect(page.getByTestId('pane-split')).toContainText('RIGHT_MARK');
  await expect(page.getByTestId('pane-main')).not.toContainText('RIGHT_MARK');

  // The foreground (where the second process was typed) is the right pane; click the left one.
  await page.getByTestId('pane-main').click({ position: { x: 10, y: 10 } });
  await expect(page.getByTestId('pane-main')).toHaveClass(/focused/);
  await runCommand(page, 'echo LEFT_AGAIN');
  await expect(page.getByTestId('pane-main')).toContainText('LEFT_AGAIN');
  await expect(page.getByTestId('pane-split')).not.toContainText('LEFT_AGAIN');

  await page.keyboard.press('Control+Alt+s');
  await expect(panes).toHaveCount(0, { timeout: 5_000 });
});

test('the divider resizes the panes, and the split and its width survive a reload', async ({ localPage: page }) => {
  await runCommand(page, 'echo LEFT_MARK');
  await addSecondProcess(page);
  await runCommand(page, 'echo RIGHT_MARK');
  await page.keyboard.press('Control+Alt+s');
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 5_000 });

  const handle = page.getByTestId('split-handle');
  const widthOf = async (id: string) => (await page.getByTestId(id).boundingBox())!.width;
  const before = await widthOf('pane-main');
  await handle.focus();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowRight');
  await expect.poll(() => widthOf('pane-main')).toBeGreaterThan(before + 20);

  await page.reload();
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 30_000 });
  // The reload opens a fresh terminal beside the restored one; the first stays in its pane.
  await expect(page.getByTestId('pane-main')).toContainText('LEFT_MARK');
  expect(await widthOf('pane-main')).toBeGreaterThan(before + 20);
});
