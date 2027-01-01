// A filter loses rows; the X-ray strip says at which stage, and the stage lists the dropped ones struck through.
// The take stops if a count on the strip or a struck-through order is not the one the voice speaks of.
import {installCursor, openApp, runCommand, clickOn, spotlight, sel, say, openOn} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const ORDERS = ['Id,Country,Total', '1001,DE,240', '1002,Germany,310', '1003,FR,120', '1004,DE,80', '1005,Germany,95', '1006,DE,410',
  '1007,US,150', '1008,Germany,520', '1009,DE,175', '1010,FR,60', '1011,DE,90', '1012,US,330'];
const REST = "| Where-Object { [int]$_.Total -ge 100 } | Sort-Object Id";

export default async (d) => {
  const {page} = d;
  const last = () => page.locator(sel.block).last();
  const stage = (i) => last().getByTestId('xray-stage').nth(i);
  const detail = () => last().getByTestId('xray-detail');
  const counts = async (want) => {
    await last().getByTestId('pipeline-xray').waitFor({state: 'visible', timeout: 15_000});
    const got = await Promise.all([0, 1, 2, 3].map(async (i) => +(await stage(i).innerText()).match(/(\d+)\s*$/)[1]));
    if (`${got}` !== `${want}`) throw new Error(`the strip counts ${got}, not ${want}`);
  };
  /** The orders drawn struck through in the open stage. */
  const struck = () => detail().locator('.row.marked').evaluateAll((rows) => rows
    .filter((r) => [r, ...r.querySelectorAll('*')].some((e) => getComputedStyle(e).textDecorationLine.includes('line-through')))
    .map((r) => +r.innerText.match(/\b1\d{3}\b/)[0]).sort());
  const expectStruck = async (want) => { const got = await struck(); if (`${got}` !== `${want}`) throw new Error(`struck through: ${got}, not ${want}`); };
  await stackSh(`cd ~/beagle-demo && printf '%s\\n' ${ORDERS.map((l) => `'${l}'`).join(' ')} > orders.csv`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await page.locator(sel.textarea).first().click();

  d.mark('go');
  const moveOut = await openOn(page);
  const n1 = say(d, 'n1', {wait: false});
  const out = d.sleep(2700).then(() => moveOut());   // back out while the line is typed: it is longer than the close view
  await runCommand(page, `Import-Csv orders.csv | Where-Object Country -eq 'DE' ${REST}`, {delay: 30, jitter: 12, focus: false});
  await out;
  await counts([12, 5, 3, 3]);
  d.mark('three-rows');
  await n1;
  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(2600);
  await spotlight(page, last().getByTestId('pipeline-xray'), {ms: 3000});
  d.mark('strip');
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await d.sleep(600);
  await spotlight(page, stage(0), {ms: 1800});
  await n3;
  const n4 = say(d, 'n4', {wait: false});
  await clickOn(page, stage(0));
  await detail().waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(500);
  await last().evaluate((e) => e.scrollIntoView({block: 'start'}));   // the strip and all its rows, also after the view moved
  await d.sleep(200);
  await expectStruck([1002, 1003, 1005, 1007, 1008, 1010, 1012]);
  d.mark('dropped');
  await n4;
  const n5 = say(d, 'n5', {wait: false});
  await spotlight(page, detail().locator('.row').filter({hasText: '1002'}).first(), {ms: 2200});
  await spotlight(page, detail().locator('.row').filter({hasText: '1008'}).first(), {ms: 2200});
  d.mark('cause');
  await n5;
  const n6 = say(d, 'n6', {wait: false});
  await runCommand(page, `Import-Csv orders.csv | Where-Object Country -in 'DE','Germany' ${REST}`, {delay: 30, jitter: 12});
  await counts([12, 8, 5, 5]);
  d.mark('five-rows');
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  await d.sleep(2600);
  await clickOn(page, stage(1));
  await detail().waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(500);
  await last().evaluate((e) => e.scrollIntoView({block: 'start'}));   // the strip and all its rows, also after the view moved
  await d.sleep(200);
  await expectStruck([1004, 1005, 1011]);
  d.mark('second-stage');
  await n7;
  await say(d, 'n8');
  await spotlight(page, last().locator('.object-grid').first(), {ms: 2400});
  await say(d, 'n9');
  d.mark('end');
};
