// A script holds the console; Background moves its block aside and the shell stays busy; `/x` leaves the prompt free
// and its terminal goes to the dock. The take stops if the queued line ran early, if a line printed after the click on
// Background is missing from its block, or if the docked build stood still.
import {installCursor, openApp, runCommand, waitForPty, clickOn, showDock, spotlight, sel, say, openOn, unfoldBlock} from '../../lib/beagle.mjs';
import {waitStepAbove, lastStep, stepOnServer} from '../../lib/build-steps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const PAGES = 10;   // 20 s: it ends just after the voice has said that ls waits

export default async (d) => {
  const {page} = d;
  const dock = page.locator('aside.dock-sidebar');
  const blockOf = (text) => page.locator(sel.block).filter({hasText: text}).last();
  await stackSh(`cd ~/beagle-demo && printf '%s\\n' '1..${PAGES} | ForEach-Object { Start-Sleep 2; "uploaded page $_ of ${PAGES}" }' '"docs deployed"' > deploy-docs.ps1`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await showDock(page);
  await page.locator(sel.textarea).first().click();

  d.mark('go');
  const moveOut = await openOn(page);
  const n1 = say(d, 'n1', {wait: false});
  await d.sleep(1200);
  await runCommand(page, './deploy-docs.ps1', {wait: 'started', focus: false});
  d.mark('started');
  await moveOut();
  await n1;
  const deploy = blockOf('./deploy-docs.ps1');   // with the ./, or it is also the block of ls, which lists the file
  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(500);
  await clickOn(page, page.locator('.desktop-content:not(.hidden) .command-input .background-btn'));
  await deploy.getByText(/backgrounded/).first().waitFor({timeout: 10_000});
  const uploadedAtClick = [...(await deploy.innerText()).matchAll(/uploaded page (\d+)/g)].length;
  d.mark('backgrounded');
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await runCommand(page, 'ls', {wait: false, delay: 90});
  await d.sleep(600);
  if (await blockOf('docs deployed').count()) throw new Error('the script had ended before the next line was typed');
  d.mark('queued');
  await spotlight(page, page.locator('.desktop-content:not(.hidden) .command-input').first(), {ms: 2600});
  await n3;
  await page.locator(sel.block).filter({hasText: 'package.json'}).last().waitFor({timeout: 60_000});   // the queued line has run
  d.mark('released');
  await say(d, 'n4');
  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(1700);
  await runCommand(page, '/x npm run build', {wait: 'started'});
  await waitForPty(page);
  d.mark('terminal');
  await spotlight(page, page.locator('.desktop-content:not(.hidden) .command-input').first(), {ms: 2000});
  await n5;
  const n6 = say(d, 'n6', {wait: false});
  const build = blockOf('compiling src/');   // while it runs, the header shows the program's title, not the line
  await waitStepAbove(page, 5);
  await build.hover({position: {x: 300, y: 10}});
  await clickOn(page, build.getByTestId('pane-dock'));
  const card = dock.getByTestId('dock-card').first();
  await card.waitFor({state: 'visible', timeout: 15_000});
  d.mark('docked');
  await spotlight(page, card, {ms: 2400});
  const serverStep = await stepOnServer();
  const stepDocked = await serverStep();
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  await runCommand(page, 'cat package.json');
  if (!/build\.sh/.test(await blockOf('cat package.json').innerText())) throw new Error('package.json does not name build.sh');
  d.mark('free-prompt');
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  await unfoldBlock(page, deploy, deploy.getByText(`uploaded page ${PAGES} of ${PAGES}`).last());
  await deploy.scrollIntoViewIfNeeded();
  const uploaded = [...(await deploy.innerText()).matchAll(/uploaded page (\d+)/g)].length;
  if (uploaded !== PAGES || uploaded <= uploadedAtClick) throw new Error(`the block has ${uploaded} of ${PAGES} lines (${uploadedAtClick} at the click)`);
  d.mark('whole-output');
  await n8;
  const n9 = say(d, 'n9', {wait: false});
  await clickOn(page, card);
  await waitForPty(page);
  await waitStepAbove(page, stepDocked);
  d.mark('back');
  console.log(`  background: build step ${stepDocked} docked, ${await lastStep(page)} back; ${uploadedAtClick} pages at the click`);
  await n9;
  await say(d, 'n10');
  d.mark('end');
};
