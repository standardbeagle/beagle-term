/**
 * The window verbs of `beaglectl`, driven for real: the CLI finds the running backend's control
 * socket, sends `window:command`, and the page reacts. Needs the built CLI at
 * tools/beaglectl/beaglectl.exe (go build -o beaglectl.exe .) and a backend that published its
 * control socket (the backend-e2e alias does).
 */
import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand } from '../fixtures';

test.describe.configure({ mode: 'serial' });

const CLI = path.resolve(__dirname, '../../../tools/beaglectl/beaglectl' + (process.platform === 'win32' ? '.exe' : ''));
const ctl = (...args: string[]) => execFileSync(CLI, args, { encoding: 'utf8', timeout: 20_000 }).trim();

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function addSecondProcess(page: import('@playwright/test').Page) {
  const before = Math.max(1, await page.locator('.process-tab').count());
  await page.keyboard.press('Shift+Alt+N');
  const auto = page.locator('.autocomplete-input');
  await expect(auto).toBeVisible({ timeout: 5_000 });
  await auto.fill('local');
  await auto.press('Enter');
  await expect(page.locator('.process-tab')).toHaveCount(before + 1, { timeout: 30_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
}

async function processIds(page: import('@playwright/test').Page): Promise<string[]> {
  return page.evaluate(async () => {
    // The full `.svelte.ts` path: the bare module id resolves to a second instance of the store.
    const m = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop?: { processes: { id: string }[] } };
    };
    return (m.desktopStore.activeDesktop?.processes ?? []).map((p) => p.id);
  });
}

test('beaglectl report opens the problem-report form in the window', async ({ localPage: page }) => {
  expect(ctl('report')).toBe('ok');
  const dialog = page.getByRole('dialog', { name: 'Report a problem' });
  await expect(dialog).toBeVisible({ timeout: 10_000 });
  await dialog.getByRole('button', { name: 'Close' }).click();
  await expect(dialog).toHaveCount(0);
});

test('beaglectl term rename relabels a tab, and split/--off drive the split view', async ({ localPage: page }) => {
  await runCommand(page, 'echo FIRST_MARK');
  await addSecondProcess(page);
  await runCommand(page, 'echo SECOND_MARK');
  const [first] = await processIds(page);
  expect(first).toBeTruthy();

  expect(ctl('term', 'rename', first, 'renamed-by-cli')).toBe('ok');
  await expect(page.locator('.process-tab', { hasText: 'renamed-by-cli' })).toHaveCount(1, { timeout: 10_000 });

  expect(ctl('term', 'split', first)).toBe('ok');
  await expect(page.getByTestId('split-panes')).toBeVisible({ timeout: 10_000 });
  expect(ctl('term', 'split', '--off')).toBe('ok');
  await expect(page.getByTestId('split-panes')).toHaveCount(0, { timeout: 10_000 });
});
