// A build runs, its window is killed, and the build is still counting when BeagleTerm opens again;
// then the same with one tab: closed, shown under "Closed here", brought back.
// "The window" is the backend process (the GUI): killWindow() kills it and starts a new one, as a
// force-quit and relaunch does. The take stops if the build or htop is another process afterwards,
// or if the build did not go on while nothing showed it.
import {installCursor, openApp, runCommand, waitForPty, newDesktop, selectDesktop, clickOn, moveIn, spotlight, sel, say} from '../../lib/beagle.mjs';
import {lastStep, stepOnServer, waitStepAbove} from '../../lib/build-steps.mjs';
import {killWindow, stackSh} from '../../lib/stack.mjs';
import {note, slate} from '../../lib/slate.mjs';

const HTOP = 0, BUILD = 1;   // the two tabs, in the order they are opened
const pidOf = async (name) => (await stackSh(`pgrep -x ${name}`)).trim();

export default async (d, {slate: words, labels}) => {
  const {page} = d;
  const show = (index) => selectDesktop(page, index, {ready: false, timeout: 60_000});
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'htop', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await newDesktop(page, {name: 'build'});     // the name the tab has while open and under "Closed here"
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'npm run build', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await waitStepAbove(page, 40, 30_000);
  const pids = {build: await pidOf('build.sh'), htop: await pidOf('htop')};
  const serverStep = await stepOnServer();
  const sameProcesses = async (when) => {
    const now = {build: await pidOf('build.sh'), htop: await pidOf('htop')};
    if (!now.build || now.build !== pids.build || now.htop !== pids.htop) throw new Error(`${when}: not the same processes: ${JSON.stringify({pids, now})}`);
  };

  const screen = await page.locator(sel.activePty).last().boundingBox();
  d.mark('go');
  const moveOut = await moveIn(page, {x: screen.x, y: screen.y + screen.height}, {ms: 3000});   // to the counter, at the bottom left
  await say(d, 'n1');
  await moveOut();
  const n2 = say(d, 'n2', {wait: false});
  await show(HTOP);
  const unmark = await note(page, `${labels.htop} ${pids.htop}`);
  d.mark('htop');
  await d.sleep(2700);
  await unmark();
  await show(BUILD);
  d.mark('before');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await d.sleep(1200);
  const before = await lastStep(page);
  await killWindow();
  await d.sleep(1600);            // the page loses its connection: that is what a dead window looks like
  const first = await serverStep();
  const slateOff = await slate(page, words.title, words.sub.replace('{step}', before), {label: labels.slate_live, read: serverStep});
  d.mark('closed');
  await n3;
  await say(d, 'n4');
  await slateOff();
  if (await serverStep() <= first) throw new Error('the build stood still while no window was open');
  d.mark('opening');
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});
  await waitForPty(page);
  await show(BUILD);               // the app opens on its first tab
  await waitForPty(page);
  await waitStepAbove(page, before + 10);
  await sameProcesses('after the window was killed');
  d.mark('reopened');
  console.log(`  window: step ${before} before the kill, ${await lastStep(page)} after reopening`);
  const n5 = say(d, 'n5', {wait: false});
  const unlabel = await note(page, `${labels.window} ${before}`, {live: sel.anyPty});
  await d.sleep(600);
  d.mark('compared');
  await n5;
  await unlabel();
  const n6 = say(d, 'n6', {wait: false});
  await show(HTOP);
  const unmarkBack = await note(page, `${labels.htop} ${await pidOf('htop')}`);
  d.mark('htop-back');
  await n6;
  await unmarkBack();
  await show(BUILD);

  const row = page.locator(sel.tabs).nth(BUILD);
  const n7 = say(d, 'n7', {wait: false});
  await row.hover();
  await d.sleep(700);
  const atClose = await lastStep(page);
  page.once('dialog', (dlg) => dlg.accept().catch(() => {}));
  await clickOn(page, row.locator('.tab-close'));
  const item = page.locator('nav.sidebar .detached-list .detached-item').filter({hasText: 'build'}).first();
  await item.waitFor({state: 'visible', timeout: 15_000});
  d.mark('detached');
  await spotlight(page, item, {ms: 2600});
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  const arrow = item.locator('.detached-action').first();
  await spotlight(page, arrow, {ms: 1100});
  await d.sleep(900);
  await clickOn(page, arrow);
  const tab = page.locator(sel.tabs).filter({hasText: 'build'}).first();
  await tab.waitFor({timeout: 15_000});
  if (!/\bactive\b/.test((await tab.getAttribute('class')) || '')) await clickOn(page, tab);
  await waitForPty(page);
  await waitStepAbove(page, atClose);
  await sameProcesses('after the tab came back');
  const unlabelTab = await note(page, `${labels.tab} ${atClose}`, {live: sel.anyPty});
  d.mark('reattached');
  console.log(`  window: step ${atClose} when the tab closed, ${await lastStep(page)} back`);
  await n8;
  await d.sleep(500);
  await unlabelTab();
  await say(d, 'n9');
  await say(d, 'n10');
  d.mark('end');
};
