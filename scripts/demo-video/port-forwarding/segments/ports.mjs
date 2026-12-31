// A dev server on build-server, a localhost that finds nothing here, and the page after Forward and Open. The take stops if the
// page was reachable before, does not come from the server, or is not forwarded again by itself.
import {clickOn, installCursor, moveIn, openApp, runCommand, say, sel, spotlight, waitForPty, waitReady, waitScreen} from '../../lib/beagle.mjs';
import {connectHost, onHost, targetIs, useDemoKey} from '../../lib/remote.mjs';
import {bridgeLoopback, stackSh} from '../../lib/stack.mjs';

const HOST = 'build-server';
const PAGE = 'http://localhost:5173/';
const fetchHere = () => stackSh(`curl -s --max-time 3 ${PAGE} || echo nothing`);

export default async (d) => {
  const {page} = d;
  await useDemoKey();
  await bridgeLoopback(page);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await page.evaluate(async () => (await import('/src/lib/stores/browser-preferences.svelte.ts')).browserOpenPagesIn.set('panel'));
  await connectHost(page, HOST);
  await runCommand(page, 'cd ~/shop', {delay: 0, jitter: 0});
  await runCommand(page, 'Clear-Host', {delay: 0, jitter: 0, wait: false});
  await page.locator(sel.block).first().waitFor({state: 'detached'});
  await waitReady(page);

  await page.locator(sel.textarea).click();
  const bar = await page.locator(sel.textarea).boundingBox();
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const moveOut = await moveIn(page, {x: bar.x, y: bar.y + bar.height}, {scale: 1.8, ms: 2400});
  await runCommand(page, 'npm run dev', {wait: 'started', focus: false});
  await moveOut();   // the output comes at the top, away from the command bar
  await waitForPty(page);
  await waitScreen(page, /localhost:5173/);
  d.mark('dev');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  if ((await fetchHere()).trim() !== 'nothing') throw new Error('localhost:5173 answers here before anything is forwarded');
  await runCommand(page, `@1 curl ${PAGE}`);
  await page.locator(sel.block).last().filter({hasText: /connect to localhost|refused/i}).waitFor({timeout: 15_000});
  d.mark('nothing');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  const item = page.getByTestId('status-port-prompt');
  await item.filter({hasText: 'port 5173 wants forwarding'}).waitFor({timeout: 20_000});
  await spotlight(page, item, {ms: 3000});
  d.mark('noticed');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await clickOn(page, item);
  const prompt = page.getByTestId('forward-prompt').first();
  await prompt.waitFor({timeout: 10_000});
  await spotlight(page, prompt, {ms: 2400});
  await d.sleep(2400);
  await clickOn(page, prompt.getByTestId('forward-accept'));
  const drawer = page.getByTestId('ports-panel');
  const row = page.locator('[data-testid="port-row"][data-remote-port="5173"].active');
  await row.waitFor({timeout: 15_000});
  d.mark('forwarded');
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await spotlight(page, row, {ms: 1600});
  await clickOn(page, row.getByRole('button', {name: 'Open'}));
  const panel = page.getByTestId('browser-panel').first();
  await panel.waitFor({timeout: 20_000});
  if (!(await fetchHere()).includes('Winter sale')) throw new Error('the page here is not the one on the server');
  await panel.frameLocator('iframe').getByText('Winter sale').waitFor({timeout: 30_000});
  d.mark('opened');
  await clickOn(page, drawer.getByRole('button', {name: 'Close ports drawer'}));   // it covers half of the page
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, page.getByTestId('status-more'));
  await clickOn(page, page.getByTestId('status-menu-ports'));
  await row.waitFor({timeout: 10_000});
  await page.locator(sel.activePty).last().click();
  await page.keyboard.press('Control+c');
  await waitReady(page);
  await row.waitFor({state: 'detached', timeout: 20_000});
  d.mark('gone');
  await runCommand(page, 'npm run dev', {wait: 'started'});
  await row.waitFor({timeout: 20_000});
  d.mark('again');
  await n6;

  const n7 = say(d, 'n7', {wait: false});
  await spotlight(page, row, {ms: 2600});
  await n7;
  await clickOn(page, drawer.getByRole('button', {name: 'Close ports drawer'}));
  await say(d, 'n8');
  if (!(await onHost(HOST, 'pgrep -f "node server.js"'))) throw new Error('the dev server does not run on the server');
  d.mark('end');
};
