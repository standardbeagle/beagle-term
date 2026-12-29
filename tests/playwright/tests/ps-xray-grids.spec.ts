// e2e: windows: failed on the Linux tier (run 2026-12-13), cause not yet known; investigate before moving
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea } from '../fixtures';

/**
 * Pipeline X-ray and two-way grids: a pipeline shows its stages with counts, a grid filters, ticked rows become
 * $sel in the session, and "Pipe to…" starts the next command with it.
 */
test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function run(page: import('@playwright/test').Page, line: string) {
  await textarea(page).fill(line);
  await textarea(page).press('Enter');
  await expect(textarea(page)).toBeEnabled({ timeout: 20_000 });
  return page.locator('.execution-block').last();
}

test('a pipeline shows each stage with what it passed on', async ({ localPage: page }) => {
  const block = await run(page, '1..10 | ForEach-Object { [pscustomobject]@{ N = $_ } } | Where-Object N -gt 7');
  const strip = block.getByTestId('pipeline-xray');
  await expect(strip).toBeVisible({ timeout: 15_000 });
  const stages = strip.getByTestId('xray-stage');
  // `1..10` puts objects into the pipeline too, so it is a stage of its own (PipelineXrayPlan.IsTappable).
  await expect(stages).toHaveText([/^\s*1\.\.10\s*10\s*$/, /^\s*ForEach-Object .*\}\s*10\s*$/, /^\s*Where-Object N -gt 7\s*3\s*$/]);
  await stages.nth(2).click();
  await expect(block.getByTestId('xray-detail')).toBeVisible();
});

test('ticked rows become $sel and Pipe to… prefills the next command', async ({ localPage: page }) => {
  const block = await run(page, '1..5 | ForEach-Object { [pscustomobject]@{ N = $_; Name = "row$_" } }');
  // A result opens in the Styled view; its header offers the grid.
  await block.getByRole('button', { name: 'Grid', exact: true }).click();
  await block.locator('.grid-filter').fill('row2');
  await expect(block.getByTestId('grid-count')).toContainText('1');
  await block.locator('tbody .row-select').first().check();
  await expect(block.getByTestId('grid-selection')).toContainText('1', { timeout: 10_000 });

  await block.getByRole('button', { name: 'Pipe to…' }).click();
  await expect(textarea(page)).toHaveValue(/^\$sel \| $/);

  const check = await run(page, '$sel.Name');
  await expect(check.locator('.content')).toContainText('row2', { timeout: 15_000 });
});
