// Two-way grids: a result grid filters, hands ticked rows to the session as $sel, and edits cells —
// every edit shown as the Set-* command it will run, and run only when you say so.
import {start, lastBlock, clickOn, runCommand, frame, typeLine} from '../../lib/ps.mjs';

const SETUP = "$region = 'us-east'; $replicas = 3; $tier = 'standard'; $retries = 2; $timeoutSec = 30";

export default async (d) => {
  const {page} = d;
  await start(d, {setup: [SETUP]});
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  // Session variables come back as PSVariable objects: an editable grid.
  await runCommand(page, 'Get-Variable region, replicas, tier, retries, timeoutSec');
  const block = lastBlock(page);
  const grid = block.locator('.object-grid');
  await frame(grid);
  await d.mark('grid');
  await d.sleep(1600);

  await vo;
  vo = d.say('n2', {wait: false});
  // Edit a cell: double-click, type, Enter -> the exact command, confirmed before it runs.
  const row = grid.locator('.row:not(.header)', {hasText: 'replicas'});
  const cell = row.locator('.cell.editable').first();
  await clickOn(page, cell);
  await page.mouse.dblclick((await cell.boundingBox()).x + 20, (await cell.boundingBox()).y + 10);
  const editor = block.locator('.cell-editor');
  await editor.waitFor({state: 'visible', timeout: 10_000});
  await editor.fill('');
  await page.keyboard.type('5', {delay: 120});
  await d.sleep(500);
  await page.keyboard.press('Enter');
  const confirm = block.locator('[data-testid="edit-confirm"]');
  await confirm.waitFor({state: 'visible', timeout: 10_000});
  await d.mark('confirm');
  await d.sleep(2600);
  await vo;
  vo = d.say('n3', {wait: false});
  await clickOn(page, confirm.locator('button.primary', {hasText: 'Run'}));
  await d.sleep(1600);
  await d.mark('applied');

  // Proof it ran in the session.
  await runCommand(page, '$replicas');
  await d.sleep(1600);

  await vo;
  vo = d.say('n4', {wait: false});
  // Filter, tick rows, and they become $sel; "Pipe to..." starts the next command with it.
  await runCommand(page, 'Get-Variable region, replicas, tier, retries, timeoutSec');
  const b2 = lastBlock(page);
  const g2 = b2.locator('.object-grid');
  await frame(g2);
  await clickOn(page, b2.locator('input.grid-filter'));
  await page.keyboard.type('re', {delay: 110});
  await d.sleep(1200);
  await d.mark('filtered');
  for (const box of await g2.locator('input.row-select').all()) {
    await clickOn(page, box);
    await d.sleep(350);
  }
  await d.sleep(800);
  await d.mark('selected');
  await vo;
  vo = d.say('n5', {wait: false});
  await clickOn(page, b2.getByRole('button', {name: /Pipe to/}));
  await d.sleep(600);
  await typeLine(page, 'ForEach-Object { "$($_.Name) = $($_.Value)" }');
  await d.sleep(400);
  await page.keyboard.press('Enter');
  await d.sleep(2800);
  await d.mark('sel');
  await vo;
  await d.sleep(800);
};
