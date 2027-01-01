// A plain ssh prompt; then the same server in the command bar, with tables, the file tree and git; a build started there goes on
// while the window is dead. The take stops if the build is another process afterwards or did not run on the server.
import {ACTIVE, clickOn, installCursor, moveIn, openApp, runCommand, say, sel, spotlight, statusMenu, typeSlow, waitForPty, waitReady, waitScreen} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {installCard, onHost, targetIs, useDemoKey} from '../../lib/remote.mjs';
import {killWindow, windowBack} from '../../lib/stack.mjs';
import {note, slate} from '../../lib/slate.mjs';

const HOST = 'build-server';

export default async (d, {slate: words, labels}) => {
  const {page} = d;
  await useDemoKey();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, `/ssh demo@${HOST}`, {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await waitScreen(page, /demo@build-server:~\$/);
  await page.locator(sel.activePty).last().click();
  await typeSlow(page, 'clear', {delay: 0});   // the greeting would push the names ls prints out of the close picture
  await page.keyboard.press('Enter');
  await d.sleep(800);
  const screen = await page.locator(sel.activePty).last().boundingBox();

  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const moveOut = await moveIn(page, {x: screen.x, y: screen.y + 40}, {scale: 1.9, ms: 3400});
  await typeSlow(page, 'cd shop && ls');
  await page.keyboard.press('Enter');
  await waitScreen(page, /package\.json/);
  d.mark('bare');
  await n1;
  await moveOut();
  await typeSlow(page, 'exit', {delay: 30});
  await page.keyboard.press('Enter');
  await waitReady(page);

  const n2 = say(d, 'n2', {wait: false});
  await runCommand(page, `/workspace demo@${HOST}`, {wait: false});
  const card = installCard(page);
  await card.waitFor({timeout: 60_000});
  d.mark('asked');
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await spotlight(page, card, {ms: 3000});
  await d.sleep(9200);
  await clickOn(page, page.getByTestId('first-install-send').filter({visible: true}).first());
  await n3;   // the click falls on "I install it", and the cut comes after the line
  d.mark('installing');
  await targetIs(page, HOST);
  await waitReady(page, 60_000);
  await runCommand(page, 'cd ~/shop', {delay: 0, jitter: 0});
  d.mark('connected');

  const n4 = say(d, 'n4', {wait: false});
  await spotlight(page, page.locator(`${ACTIVE}[data-testid="console-target"]`), {ms: 2000});
  await runCommand(page, 'ls');
  const table = page.locator(sel.block).last();
  const heading = table.locator('.fl-sort', {hasText: 'size'});
  await clickOn(page, heading);
  await table.locator('.fl-sort.sorted', {hasText: 'size'}).waitFor({timeout: 5000});
  d.mark('table');
  await n4;
  d.mark('sorted');      // the film skips from here to just before the tree is there
  await statusMenu(page, 'filetree');
  await page.getByTestId('filetree-row').filter({hasText: 'server.js'}).first().waitFor({timeout: 20_000});
  d.mark('tree');
  const n5 = say(d, 'n5', {wait: false});
  await runCommand(page, 'git status');
  // The git panel is a tab in front of the console's own.
  await page.locator(`${ACTIVE}[data-testid="pane-panel-view"]`).filter({hasText: 'sale-banner'}).waitFor({timeout: 20_000});
  d.mark('git');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, page.locator(`${ACTIVE}[data-testid="pane-tab"][data-tab-kind="cli"]`).first());
  await runCommand(page, 'alias logs');
  d.mark('own');
  await n6;

  const n7 = say(d, 'n7', {wait: false});
  await runCommand(page, 'npm run build', {wait: 'started'});
  await waitForPty(page);
  await waitStepAbove(page, 5);
  const build = await onHost(HOST, 'pgrep -x build.sh');
  if (!build) throw new Error('the build does not run on the server');
  d.mark('building');
  await n7;

  const n8 = say(d, 'n8', {wait: false});
  const before = await lastStep(page);
  await killWindow();
  await d.sleep(1400);
  const read = () => onHost(HOST, 'ls ~/shop/dist | wc -l');   // the files it has written so far, counted on the server
  const slateOff = await slate(page, words.title, words.sub.replace('{step}', before), {label: labels.slate_live, read});
  d.mark('closed');
  await n8;
  await windowBack();
  await slateOff();

  d.mark('opening');
  await openApp(page, d.env.UPSTREAM_URL, {ready: false});
  await waitForPty(page, 90_000);
  await waitStepAbove(page, before + 10);
  if (await onHost(HOST, 'pgrep -x build.sh') !== build) throw new Error('the build is another process');
  d.mark('reopened');
  const unlabel = await note(page, `${labels.window} ${before}`, {live: sel.anyPty});
  await say(d, 'n9');
  await unlabel();
  d.mark('end');
};
