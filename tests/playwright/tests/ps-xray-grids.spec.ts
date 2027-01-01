// e2e: linux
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

test('Ctrl+Shift+F opens the typed command as a form', async ({ localPage: page }) => {
  await textarea(page).fill('Get-ChildItem');
  await textarea(page).press('Control+Shift+F');
  const form = page.getByTestId('command-form');
  await expect(form.locator('[data-testid="form-field"][data-parameter="Path"]')).toBeVisible({ timeout: 20_000 });
  // The form has the keyboard: typing fills its first field, and Escape gives the keyboard back to the line.
  await expect(form.locator('.cf-field [id]').first()).toBeFocused();
  // The whole command can be read before it runs, however long it is.
  await page.keyboard.type('a-folder-name-'.repeat(12));
  const line = form.getByTestId('form-line');
  await expect(line).toContainText('a-folder-name-'.repeat(12));
  expect(await line.evaluate((e) => e.scrollWidth - e.clientWidth)).toBeLessThanOrEqual(0);
  await page.keyboard.press('Escape');
  await expect(form).toBeHidden();
  await expect(textarea(page)).toBeFocused();
  await textarea(page).fill('');
});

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
  // Processes: of PowerShell's own objects only they get this grid. Files get the file listing.
  const block = await run(page, 'Get-Process | Sort-Object ProcessName -Unique | Select-Object -First 5');
  // A result opens in the Styled view; its header offers the grid.
  await block.getByRole('button', { name: 'Grid', exact: true }).click();
  const rows = block.locator('.object-grid [data-tree-row]');
  await expect(rows).toHaveCount(5);
  // The longest of five different names is part of no other, so it leaves one row.
  const names = await rows.evaluateAll((all) => all.map((row) => row.querySelectorAll('.cell')[3].textContent!.trim()));
  const name = names.reduce((a, b) => (b.length > a.length ? b : a));
  await block.locator('.grid-filter').fill(`ProcessName:${name}`);
  await expect(block.getByTestId('grid-count')).toHaveText('1 of 5');
  await block.getByRole('checkbox', { name: 'Select row for $sel' }).check();
  // "1 selected" is the page's own count; this is the session's answer that it has the row.
  await expect(block.getByTestId('grid-selection')).toHaveText('1 in $sel', { timeout: 10_000 });

  // In a narrow window too, where the grid's controls don't fit on one line.
  const size = page.viewportSize()!;
  await page.setViewportSize({ width: 700, height: 900 });
  try {
    await block.getByRole('button', { name: 'Pipe to…' }).click({ timeout: 10_000 });
  } finally {
    await page.setViewportSize(size);
  }
  await expect(textarea(page)).toHaveValue(/^\$sel \| $/);

  const check = await run(page, '$sel.Name');
  await expect(check.locator('.content')).toContainText(name, { timeout: 15_000 });
});

test("a script's own objects get the grid, and $sel hands their ticked rows to the next command", async ({ localPage: page }) => {
  const block = await run(page,
    "[pscustomobject]@{ Service = 'payments'; Seconds = 41 }, [pscustomobject]@{ Service = 'search'; Seconds = 96 }");
  await block.getByRole('button', { name: 'Grid', exact: true }).click();
  const rows = block.locator('.object-grid [data-tree-row]');
  await expect(rows).toHaveCount(2);
  await block.locator('.grid-filter').fill('Service:search');
  await expect(rows).toHaveCount(1);
  await block.getByRole('checkbox', { name: 'Select row for $sel' }).check();
  await expect(block.getByTestId('grid-selection')).toHaveText('1 in $sel', { timeout: 10_000 });

  // A cmdlet that takes objects by property: as bash the line ran no command at all, and succeeded.
  const check = await run(page, '$sel | Join-String -Property Service');
  await expect(check.locator('.content')).toContainText('search', { timeout: 15_000 });
});
