import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, completionDropdown } from '../fixtures';

/**
 * Help and assist: Explain on a finished block, the help card on its command, parameter hints while typing, the
 * PowerShell entries in Go to, and the master switch that hides all of it.
 */
test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function run(page: import('@playwright/test').Page, line: string) {
  await textarea(page).fill(line);
  await textarea(page).press('Enter');
  await expect(textarea(page)).toBeEnabled({ timeout: 15_000 });
  return page.locator('.execution-block').last();
}

test('Explain names each stage and the parameter each argument bound to', async ({ localPage: page }) => {
  const block = await run(page, 'Get-ChildItem -Path . | Select-Object -First 1');
  await block.getByTestId('execution-explain').click();

  const stages = block.getByTestId('explain-stage');
  await expect(stages).toHaveCount(2, { timeout: 15_000 });
  await expect(stages.nth(0)).toContainText('Get-ChildItem');
  await expect(stages.nth(0)).toContainText('-Path');
  await expect(stages.nth(1)).toContainText('-First');
});

test('the help card on a command offers its examples', async ({ localPage: page }) => {
  const block = await run(page, 'Get-Date');
  await block.locator('.command').hover();
  const card = block.getByTestId('help-card');
  await expect(card).toBeVisible({ timeout: 10_000 });
  await expect(card).toContainText('Get-Date');
});

test('parameter hints appear while typing and add the parameter on click', async ({ localPage: page }) => {
  await textarea(page).fill('Get-ChildItem ');
  // The folder's files are offered first, and an open list hides the hints: Escape closes it.
  await expect(completionDropdown(page)).toBeVisible({ timeout: 10_000 });
  await textarea(page).press('Escape');
  const hints = page.getByTestId('parameter-hints');
  await expect(hints).toBeVisible({ timeout: 10_000 });
  await hints.getByRole('button', { name: /-Path/ }).first().click();
  await expect(textarea(page)).toHaveValue(/Get-ChildItem -Path $/);
});

test('turning help and assists off hides the result actions', async ({ localPage: page }) => {
  await page.evaluate(async () => {
    const { assistEnabled } = (await import('/src/lib/stores/assist-preferences.svelte.ts' as string)) as { assistEnabled: { set(on: boolean): void } };
    assistEnabled.set(false);
  });
  try {
    const block = await run(page, 'Get-Date');
    await expect(block.getByTestId('execution-explain')).toHaveCount(0);
    await expect(block.getByTestId('execution-form')).toBeVisible();
  } finally {
    await page.evaluate(async () => {
      const { assistEnabled } = (await import('/src/lib/stores/assist-preferences.svelte.ts' as string)) as { assistEnabled: { set(on: boolean): void } };
      assistEnabled.set(true);
    });
  }
});
