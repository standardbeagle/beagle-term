// A plain ssh prompt; then the same server in the command bar, with tables, git and the file tree, where a picture goes up
// and is looked at, and a page is edited and brought home; a build started there goes on while the window is dead. The take
// stops if a file did not get there or back, if the build is another process afterwards, or if it did not run on the server.
import fs from 'node:fs';
import {fileURLToPath} from 'node:url';
import {ACTIVE, clickOn, installCursor, moveIn, openApp, reachMedia, runCommand, say, sel, selectText, spotlight, statusMenu, typeSlow, waitForPty, waitReady, waitScreen} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {dropFiles} from '../../lib/drop.mjs';
import {installCard, onHost, targetIs, useDemoKey} from '../../lib/remote.mjs';
import {killWindow, stackSh, windowBack} from '../../lib/stack.mjs';
import {note, slate} from '../../lib/slate.mjs';

const HOST = 'build-server';
const PICTURE = fileURLToPath(new URL('../new-mug.png', import.meta.url));

export default async (d, {slate: words, labels}) => {
  const {page} = d;
  await useDemoKey();
  await installCursor(page);
  await reachMedia(page, d.env.UPSTREAM_URL);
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
  const row = (name) => page.getByTestId('filetree-row').filter({hasText: name}).first();
  const fromMenu = async (name, item) => {
    await clickOn(page, row(name), {button: 'right'});
    await clickOn(page, page.getByTestId(`filetree-${item}`).first());
  };

  const f1 = say(d, 'f1', {wait: false});
  await clickOn(page, row('public'));
  await row('index.html').waitFor({timeout: 20_000});
  await dropFiles(page, row('public'), [PICTURE], {label: 'new-mug.png', icon: '\u{1F5BC}'});
  await row('new-mug.png').waitFor({timeout: 30_000});
  if (Number(await onHost(HOST, 'stat -c %s ~/shop/public/new-mug.png')) !== fs.statSync(PICTURE).size) throw new Error('the picture on the server is not the one dropped');
  d.mark('uploaded');
  await f1;

  const f2 = say(d, 'f2', {wait: false});
  await fromMenu('new-mug.png', 'view');
  const viewer = page.getByTestId('media-viewer').filter({visible: true}).first();
  await viewer.locator('.meta', {hasText: '1200 × 900'}).waitFor({timeout: 20_000});
  d.mark('viewed');
  await f2;

  const f3 = say(d, 'f3', {wait: false});
  await clickOn(page, viewer.getByRole('button', {name: 'Close'}));
  await fromMenu('index.html', 'edit');
  const editor = page.locator('.cm-content').filter({visible: true}).first();
  const banner = editor.locator('.cm-line', {hasText: 'Winter sale'});
  await banner.waitFor({timeout: 20_000});
  await d.sleep(1300);   // the line gets to "I change 20%"
  await selectText(page, banner, '20%');
  await typeSlow(page, '30%', {delay: 160});
  await clickOn(page, page.locator('.save-btn').filter({visible: true}).first());
  for (let i = 0; !(await onHost(HOST, 'cat ~/shop/public/index.html')).includes('Winter sale: 30% off mugs'); i++) {
    if (i > 20) throw new Error('the page on the server was not changed');
    await d.sleep(300);
  }
  d.mark('edited');
  await f3;
  await clickOn(page, page.locator('.close-btn').filter({visible: true}).first());

  const f4 = say(d, 'f4', {wait: false});
  await fromMenu('index.html', 'download-file');
  const copy = page.getByTestId('transfers-tray-item').filter({hasText: 'index.html'}).first();
  await copy.waitFor({timeout: 20_000});
  await spotlight(page, copy, {ms: 2200});
  // The tray names a download when it begins, so the file may still be on its way.
  for (let i = 0; !(await stackSh('grep -rl "30% off mugs" ~/Downloads 2>/dev/null || true')).includes(`/${HOST}/index.html`); i++) {
    if (i > 40) throw new Error('the changed page is not in Downloads, in a folder named for the server');
    await d.sleep(250);
  }
  d.mark('downloaded');
  await f4;

  const f5 = say(d, 'f5', {wait: false});
  await runCommand(page, 'git status');
  // The git panel is a tab in front of the console's own.
  const git = page.locator(`${ACTIVE}[data-testid="pane-panel-view"]`).filter({hasText: 'sale-banner'});
  await git.getByText('new-mug.png').first().waitFor({timeout: 20_000});
  d.mark('git');
  await f5;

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
