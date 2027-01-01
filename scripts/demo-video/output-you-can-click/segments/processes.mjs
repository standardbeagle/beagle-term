// Port 8000 is taken by a test server nobody stopped. It is found, ticked and stopped from the process table itself, and
// the same command that failed at the start serves at the end. The take stops if the port is free at the start, the
// grid does not filter, $sel is not the ticked rows, or a server lives on.
import {installCursor, openApp, runCommand, clickOn, openMoving, closeUp, typeSlow, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const SERVE = 'python3 -m http.server 8000';
const servers = async () => (await stackSh('pgrep -fc "[h]ttp.server 80" || true')).trim();

export default async (d) => {
  const {page} = d;
  await stackSh('cd ~/beagle-demo && for p in 8000 8001; do setsid nohup python3 -m http.server $p --bind 127.0.0.1 >/dev/null 2>&1 & done; sleep 1');
  if (await servers() !== '2') throw new Error(`two servers should run, not ${await servers()}`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  // It opens on the failure: the command is typed already, Enter is the first thing that happens.
  await page.locator(sel.textarea).fill(SERVE);
  const out = await openMoving(page, {scale: 1.6});
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await page.locator(sel.textarea).press('Enter');
  const failure = page.locator(sel.block).last();
  await failure.getByText('Address already in use').first().waitFor({state: 'attached', timeout: 15_000});
  d.mark('taken');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await runCommand(page, 'Get-Process | Select-Object Id, CommandLine');
  const block = page.locator(sel.block).last();
  const grid = block.locator('.object-grid');
  const rows = grid.locator('.row:not(.header)');
  await rows.first().waitFor({timeout: 10_000});
  d.mark('listed');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await clickOn(page, block.locator('.grid-filter'));
  await typeSlow(page, 'http.server', {delay: 90});
  await block.getByTestId('grid-count').filter({hasText: /^2 of /}).waitFor({timeout: 5_000});
  for (const port of ['8000', '8001']) await rows.filter({hasText: `python3 -m http.server ${port}`}).waitFor({timeout: 5_000});
  d.mark('filtered');
  const back3 = await closeUp(page, grid, {scale: 1.5, corner: 'right'});
  await n3;
  await back3();

  const n4 = say(d, 'n4', {wait: false});
  for (const i of [0, 1]) await clickOn(page, rows.nth(i).locator('.row-select'));
  const picked = block.getByTestId('grid-selection').filter({hasText: '2 in $sel'});
  await picked.waitFor({timeout: 10_000});
  d.mark('ticked');
  const back4 = await closeUp(page, block, {scale: 1.7});
  await n4;
  await back4();

  const n5 = say(d, 'n5', {wait: false});
  await clickOn(page, block.getByRole('button', {name: 'Pipe to…'}));
  await page.waitForFunction((s) => document.querySelector(s)?.value === '$sel | ', sel.textarea, {timeout: 5_000});
  d.mark('piped');
  await d.sleep(700);
  await runCommand(page, 'Stop-Process', {focus: false});
  if (await servers() !== '0') throw new Error(`${await servers()} server(s) still run after Stop-Process`);
  d.mark('stopped');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await runCommand(page, SERVE);
  await page.getByText(/Serving HTTP on/).last().waitFor({state: 'attached', timeout: 15_000});
  const answer = await stackSh('curl -s -o /dev/null -w "%{http_code}" http://127.0.0.1:8000/');
  if (answer.trim() !== '200') throw new Error(`the new server answers ${answer}`);
  d.mark('serving');
  await closeUp(page, page.locator(sel.block).last(), {scale: 1.7, ms: 1800});
  await n6;
  d.mark('end');
};
