// Three of four leftover dev servers are ticked in a Get-Process grid and piped into Stop-Process.
// The take stops if any of the three still runs afterwards, or if the fourth does not.
import {installCursor, openApp, runCommand, clickOn, spotlight, sel, say, openOn, unfoldBlock} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const running = async () => (await stackSh('pgrep -x dev-server || true')).trim().split('\n').filter(Boolean).map(Number).sort((a, b) => a - b);

export default async (d) => {
  const {page} = d;
  const last = () => page.locator(sel.block).last();
  await stackSh('mkdir -p ~/shop && cp /bin/sleep ~/shop/dev-server && for i in 1 2 3 4; do (setsid ~/shop/dev-server 9999 >/dev/null 2>&1 &); sleep 0.3; done');
  const before = await running();
  if (before.length !== 4) throw new Error(`${before.length} dev servers run, not 4`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/shop', {delay: 0, jitter: 0});
  await page.locator(sel.textarea).first().click();

  d.mark('go');
  const moveOut = await openOn(page, undefined, {scale: 2.2});
  const n1 = say(d, 'n1', {wait: false});
  await d.sleep(2900);
  await runCommand(page, 'Get-Process', {focus: false});
  await moveOut();
  const list = page.locator(sel.block).nth(await page.locator(sel.block).count() - 1);   // stays this one when more follow
  await list.locator('.object-grid').waitFor({timeout: 15_000});
  d.mark('grid');
  await n1;
  await say(d, 'n2');
  const n3 = say(d, 'n3', {wait: false});
  await clickOn(page, list.locator('input.grid-filter'));
  await page.keyboard.type('ProcessName:dev-server', {delay: 75});
  await list.getByText(/^4 of \d+$/).waitFor({timeout: 10_000});
  d.mark('filtered');
  await n3;
  const n4 = say(d, 'n4', {wait: false});
  const boxes = list.locator('.object-grid .row:not(.header) input.row-select');
  for (const i of [0, 1, 2]) { await clickOn(page, boxes.nth(i)); await d.sleep(350); }
  const picked = list.getByText('3 in $sel').first();
  await picked.waitFor({timeout: 10_000});
  d.mark('ticked');
  await spotlight(page, picked, {ms: 2200});
  await n4;
  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(600);
  await clickOn(page, list.getByRole('button', {name: /Pipe to/}));
  await page.waitForFunction((s) => [...document.querySelectorAll(s)].some((t) => t.value.startsWith('$sel | ')), sel.textarea, {timeout: 10_000});
  d.mark('prefilled');
  await n5;
  const n6 = say(d, 'n6', {wait: false});
  await d.sleep(2200);
  await page.keyboard.type('Stop-Process', {delay: 85});
  await d.sleep(600);
  d.mark('typed');
  await page.keyboard.press('Enter');
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  const unfold = () => unfoldBlock(page, list, list.locator('.object-grid'));
  await list.locator('.collapse-toggle[aria-expanded="false"]').first().waitFor({timeout: 5_000});   // folds as the new command starts
  await unfold();
  await d.sleep(2600);
  await runCommand(page, 'Get-Process dev-server');
  const after = await running();
  if (`${after}` !== `${before.slice(3)}`) throw new Error(`still running: ${after}, not only ${before[3]}`);
  d.mark('one-left');
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  await unfold();
  await d.sleep(300);
  const id = `${before[3]}`;
  const kept = list.locator('.object-grid .row:not(.header)').filter({hasText: id}).first();
  if (await kept.locator('input.row-select').isChecked()) throw new Error('the row that is left was ticked');
  await spotlight(page, kept, {ms: 3200});
  await spotlight(page, last().locator('.object-grid .row:not(.header)').first(), {ms: 2600});
  await n8;
  const n9 = say(d, 'n9', {wait: false});
  await d.sleep(4200);
  await runCommand(page, '$sel.Count');
  if (!/^\s*3\s*$/m.test(await last().innerText())) throw new Error('$sel no longer has the three rows');
  d.mark('kept');
  await n9;
  await say(d, 'n10');
  d.mark('end');
};
