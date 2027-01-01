// A script's output becomes a table beside the prompt, and the ticked rows go on down the pipeline. The take stops if
// anything but the ticked files is deleted.
import {ACTIVE, installCursor, openApp, runCommand, clickOn, moveIn, openMoving, closeUp, spotlight, typeSlow, openTile, waitForPty, waitScreen, focusPty, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const DIR = '/home/demo/beagle-demo';
const left = async () => (await stackSh(`ls ${DIR}/logs`)).trim().split(/\s+/);

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ${DIR} && rm -rf ${DIR}/logs && mkdir logs && i=0
for n in api billing cron deploy email import login media nightly orders proxy queue reports search sync upload; do
  i=$((i+1)); head -c $(( (i*i*7919) % 900000 + 40000 )) /dev/zero > logs/$n.log; touch -d "$(( (i*37) % 150 + 31 )) days ago" logs/$n.log
done
head -c 48000000 /dev/zero > logs/debug.log; touch -d '140 days ago' logs/debug.log
head -c 31000000 /dev/zero > logs/import-old.log; touch -d '201 days ago' logs/import-old.log
cat > old-logs.ps1 <<'P'
Get-ChildItem logs | ForEach-Object {
  [pscustomobject]@{ Name = $_.Name; MB = [math]::Round($_.Length / 1MB, 1); Days = ((Get-Date) - $_.LastWriteTime).Days; Path = $_.FullName }
}
P`);
  const before = await left();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);
  await openTile(page, 'pwsh', [], DIR);
  await waitForPty(page);
  await waitScreen(page, /PS .*>/);
  await focusPty(page);

  const at = await page.locator(`${ACTIVE}.xterm-screen`).last().boundingBox();
  await page.mouse.move(at.x + at.width * 0.8, at.y + at.height * 0.9);   // off the prompt
  await page.keyboard.type('du -sh logs');   // the size before, to compare with at the end
  await page.keyboard.press('Enter');
  await waitScreen(page, /\d+M\s+logs/);
  await page.keyboard.type('./old-logs.ps1');   // typed already: Enter is the first thing that happens
  const out = await openMoving(page, {at, scale: 1.5});
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await page.keyboard.press('Enter');
  await waitScreen(page, /import-old\.log/);
  d.mark('text');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await page.keyboard.type('./old-logs.ps1 | tbl -PassThru | Remove-Item', {delay: 50});
  await d.sleep(1300);   // the whole command, close, before the table makes the terminal narrower
  await page.keyboard.press('Enter');
  await out();
  const table = page.locator(`${ACTIVE}[data-testid="surface-tbl"]`).last();
  await table.getByTestId('use-ticked').waitFor({timeout: 30_000});
  d.mark('table');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  const first = () => table.locator('tbody tr').first();
  for (let i = 0; i < 2 && !/debug\.log/.test(await first().innerText()); i++) {
    await clickOn(page, table.getByRole('button', {name: 'MB'}));
    await d.sleep(700);
  }
  if (!/debug\.log/.test(await first().innerText())) throw new Error('sorting by MB does not put the biggest file first');
  d.mark('sorted');
  const back3 = await closeUp(page, table, {scale: 1.4});
  await n3;
  await back3();

  const n4 = say(d, 'n4', {wait: false});
  for (const f of ['debug.log', 'import-old.log']) await clickOn(page, table.getByRole('checkbox', {name: `Tick ${f}`, exact: true}));
  await table.getByTestId('table-pick').filter({hasText: '2 of 18 ticked'}).waitFor({timeout: 5_000});
  if ((await left()).length !== before.length) throw new Error('a file was deleted before the rows were used');
  d.mark('ticked');
  const back4 = await closeUp(page, table, {scale: 1.4});
  await n4;
  await back4();

  const n5 = say(d, 'n5', {wait: false});
  await clickOn(page, table.getByTestId('use-ticked'));
  await page.waitForFunction((s) => document.querySelector(s)?.dataset.state === 'returned', '[data-testid="table-pick"]', {timeout: 15_000});
  await d.sleep(800);
  const gone = before.filter((f) => f).filter(((now) => (f) => !now.includes(f))(await left()));
  if (gone.join() !== 'debug.log,import-old.log') throw new Error(`deleted: ${gone}`);
  d.mark('used');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, page.locator(`${ACTIVE}[data-testid="panel-host-close"]`).last());
  await focusPty(page);
  await page.mouse.move(at.x + at.width * 0.8, at.y + at.height * 0.9);
  await page.keyboard.press('Control+l');
  await typeSlow(page, './old-logs.ps1');
  await page.keyboard.press('Enter');
  await waitScreen(page, /sync\.log[\s\S]*upload\.log[\s\S]*PS .*>/);
  await typeSlow(page, 'du -sh logs');
  await page.keyboard.press('Enter');
  await waitScreen(page, /\b6\.0M\s+logs/);
  d.mark('smaller');
  const t = await page.locator(`${ACTIVE}.xterm-screen`).last().boundingBox();
  await moveIn(page, {x: t.x, y: t.y + t.height}, {scale: 1.4, ms: 1500});
  await n6;
  d.mark('end');
};
