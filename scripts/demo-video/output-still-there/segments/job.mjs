// A PowerShell job runs in the background, its window is killed, the job ends with no window open, and its whole
// output is in the dock's menu when BeagleTerm opens again.
// "The window" is the backend process (the GUI): killWindow() kills it and starts a new one, as a force-quit and
// relaunch does. The take stops if the job had ended before the kill, or if a line of its output is missing afterwards.
import {installCursor, openApp, runCommand, clickOn, showDock, statusMenu, spotlight, sel, say, openOn} from '../../lib/beagle.mjs';
import {killWindow} from '../../lib/stack.mjs';
import {slate} from '../../lib/slate.mjs';

const BATCHES = 12, EACH_S = 3;
const JOB = `Start-Job -Name nightly-import -ScriptBlock { 1..${BATCHES} | ForEach-Object { Start-Sleep ${EACH_S}; "imported $($_ * 100) rows" } }`;
const imported = (text) => [...text.matchAll(/imported (\d+) rows/g)].map((m) => +m[1]);

export default async (d, {slate: words}) => {
  const {page} = d;
  const dock = page.locator('aside.dock-sidebar');
  const output = page.getByTestId('work-output-text');
  const openMenu = async () => {
    await clickOn(page, dock.getByTestId('dock-view-menu').first());
    const entry = page.getByTestId('dock-menu-finished').filter({hasText: 'nightly-import'}).first();
    await entry.waitFor({state: 'visible', timeout: 15_000});
    return entry;
  };
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await showDock(page);
  await d.sleep(500);
  await page.locator(sel.textarea).first().click();

  d.mark('go');
  const moveOut = await openOn(page);
  const n1 = say(d, 'n1', {wait: false});
  await runCommand(page, JOB, {delay: 32, jitter: 12, focus: false});
  const started = Date.now();
  d.mark('started');
  await moveOut();
  await n1;
  const n2 = say(d, 'n2', {wait: false});
  const item = dock.getByTestId('dock-work-item').filter({hasText: 'nightly-import'}).first();
  await item.waitFor({state: 'visible', timeout: 15_000});
  d.mark('docked');
  await spotlight(page, item, {ms: 2400});
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await clickOn(page, item);
  await output.filter({hasText: 'imported 200 rows'}).waitFor({timeout: 15_000});
  d.mark('output');
  await n3;
  const n4 = say(d, 'n4', {wait: false});
  await clickOn(page, page.getByTestId('work-output-close'));
  await runCommand(page, 'ls', {delay: 90});
  d.mark('other-work');
  await spotlight(page, item, {ms: 1800});     // still running, seconds before the window goes
  await n4;

  if (!await item.isVisible() || Date.now() - started > (BATCHES - 1) * EACH_S * 1000) throw new Error('the import had ended before the window was killed');
  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(900);
  await killWindow();
  await d.sleep(1200);            // the page loses its connection: that is what a dead window looks like
  const slateOff = await slate(page, words.title, words.sub, {label: words.live, read: () => `${Math.floor((Date.now() - started) / 1000)} s ago`});
  d.mark('closed');
  await n5;
  const ended = started + (BATCHES * EACH_S + 1) * 1000;
  await d.sleep(Math.min(1700, Math.max(0, ended - Date.now() - 4500)));   // the line ends as the import does
  await say(d, 'n6');
  await d.sleep(Math.max(0, ended - Date.now()));   // the import has ended by now
  await slateOff();
  d.mark('opening');
  const n7 = say(d, 'n7', {wait: false});   // "I reopen BeagleTerm": while it opens
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});
  d.mark('reopened');
  await d.sleep(900);
  await statusMenu(page, 'dock', {show: 900});   // nothing runs any more, so the dock has put itself away
  await dock.getByTestId('dock-view-menu').first().waitFor({state: 'visible', timeout: 15_000});
  d.mark('dock-back');
  await d.sleep(500);
  const entry = await openMenu();
  if (!/\(done\)/.test(await entry.innerText())) throw new Error(`the import is not listed as done: ${await entry.innerText()}`);
  d.mark('listed');
  await spotlight(page, entry, {ms: 1800});
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  await clickOn(page, entry);
  await output.filter({hasText: `imported ${BATCHES * 100} rows`}).waitFor({timeout: 15_000});
  const rows = imported(await output.innerText());
  if (rows.length !== BATCHES || rows.some((n, i) => n !== (i + 1) * 100)) throw new Error(`the output is not whole: ${rows}`);
  d.mark('payoff');
  await n8;
  const n9 = say(d, 'n9', {wait: false});
  await clickOn(page, page.getByTestId('work-output-close'));
  await openMenu();
  await spotlight(page, page.getByText(/^Clear finished \(1\)$/).first(), {ms: 2600});
  await n9;
  const n10 = say(d, 'n10', {wait: false});
  await clickOn(page, page.getByTestId('dock-menu-finished').filter({hasText: 'nightly-import'}).first());
  d.mark('last');
  await n10;
  d.mark('end');
};
