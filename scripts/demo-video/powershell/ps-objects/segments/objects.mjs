// Objects, not text: listings and process tables are live objects you sort and keep piping;
// bash-style `ls` stays objects through Select-Object; Get-GitStatus opens a panel bound to its repo.
import {start, lastBlock, clickOn, runCommand, frame} from '../../lib/ps.mjs';

export default async (d) => {
  const {page} = d;
  await start(d);
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  // 1. A directory listing is FileInfo objects, drawn as a listing you can sort.
  await runCommand(page, 'Get-ChildItem src, *.md, *.json');
  await d.mark('gci');
  await d.sleep(1400);
  const listing = lastBlock(page).locator('[data-testid="file-listing"]');
  await clickOn(page, listing.locator('button.fl-sort', {hasText: 'Size'}));
  await d.sleep(900);
  await clickOn(page, listing.locator('button.fl-sort', {hasText: 'Size'}));
  await d.mark('sorted');
  await d.sleep(1600);

  await vo;
  vo = d.say('n2', {wait: false});
  // 2. Processes are objects too: a grid with typed, sortable columns.
  await runCommand(page, 'Get-Process | Select-Object -First 8 Name, Id, CPU, WorkingSet64');
  const grid = lastBlock(page).locator('.object-grid');
  await frame(grid);
  await d.mark('gps');
  await d.sleep(1200);
  await clickOn(page, grid.locator('button.sort-btn[title="Sort by WorkingSet64"]'));
  await d.sleep(700);
  await clickOn(page, grid.locator('button.sort-btn[title="Sort by WorkingSet64"]'));
  await d.sleep(1800);

  await vo;
  vo = d.say('n3', {wait: false});
  // 3. bash-style `ls` piped into a PowerShell cmdlet keeps the objects.
  await runCommand(page, 'ls src | Select-Object -First 2');
  await d.mark('ls');
  await d.sleep(2600);

  await vo;
  vo = d.say('n4', {wait: false});
  // 4. Native git prints text; Get-GitStatus is the object, and it opens a live panel.
  await runCommand(page, 'Get-GitStatus');
  await page.locator('section.widget-panel').first().waitFor({state: 'visible', timeout: 20_000});
  await d.mark('panel');
  await d.sleep(1200);
  await vo;
  await d.sleep(1000);
};
