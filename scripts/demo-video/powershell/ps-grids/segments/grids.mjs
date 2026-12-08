// Two-way grids: a result grid sorts, filters (text or Column:text) and groups in place; ticked
// rows become $sel in the session, and "Pipe to..." starts the next command with them.
// (Cell editing is not shown: on this build no type reaches the grid with an editable column on
// Linux, and PSVariable/PSCustomObject results render without columns. See the PR notes.)
import {start, lastBlock, clickOn, runCommand, frame, typeLine} from '../../lib/ps.mjs';

export default async (d) => {
  const {page} = d;
  await start(d);
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  await runCommand(page, 'Get-Process');
  const block = lastBlock(page);
  const grid = block.locator('.object-grid');
  await frame(block);
  await d.mark('grid');
  await d.sleep(1200);

  // Filter in place: plain text, or Column:text.
  const filter = block.locator('input.grid-filter');
  await clickOn(page, filter);
  await page.keyboard.type('ProcessName:dotnet', {delay: 75});
  await d.sleep(1400);
  await d.mark('filtered');

  await vo;
  vo = d.say('n2', {wait: false});
  // Tick the rows: they become $sel in the session.
  for (const box of await grid.locator('.row:not(.header) input.row-select').all()) {
    await clickOn(page, box);
    await d.sleep(400);
  }
  await d.sleep(600);
  await d.mark('selected');
  await vo;

  vo = d.say('n3', {wait: false});
  await clickOn(page, block.getByRole('button', {name: /Pipe to/}));
  await d.sleep(600);
  await typeLine(page, 'Select-Object Id, ProcessName, WorkingSet64');
  await d.sleep(400);
  await page.keyboard.press('Enter');
  await page.locator('.desktop-content:not(.hidden) .command-input textarea[placeholder*="Enter command"]').waitFor({timeout: 30_000});
  await frame(lastBlock(page));
  await d.mark('sel');
  await d.sleep(1200);
  await vo;

  vo = d.say('n4', {wait: false});
  await runCommand(page, '$sel.Count');
  await d.sleep(1400);
  await runCommand(page, '$sel | Stop-Process -WhatIf');
  await frame(lastBlock(page));
  await d.mark('whatif');
  await vo;
  await d.sleep(1200);
};
