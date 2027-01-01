// Tests fail in the dock while another desktop is open, and their card is still there on return.
// The take stops if the card was gone, or if its terminal does not name the failing tests.
import {installCursor, openApp, runCommand, waitForPty, newDesktop, selectDesktop, clickOn, showDock, spotlight, sel, allPtyText, waitAnyPty, say, openOn} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';
import {note} from '../../lib/slate.mjs';

const TESTS = `#!/bin/sh
i=1
while [ $i -le 46 ]; do echo "  ok $i - cart: total with $i items"; i=$((i+1)); sleep 0.24; done
echo "  not ok 47 - cart: discount is applied once"
echo "  not ok 48 - cart: rounds to two decimals"
echo
echo "2 failed, 46 passed"
exit 1
`;

export default async (d, {labels}) => {
  const {page} = d;
  const dock = page.locator('aside.dock-sidebar');
  await stackSh(`cd ~/beagle-demo && echo ${Buffer.from(TESTS).toString('base64')} | base64 -d > test.sh && chmod +x test.sh && sed -i 's|"build": "./build.sh"|"build": "./build.sh", "test": "./test.sh"|' package.json && npm config set update-notifier false`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await showDock(page);
  await page.locator(sel.textarea).first().click();

  d.mark('go');
  const moveOut = await openOn(page);
  const n1 = say(d, 'n1', {wait: false});
  await d.sleep(4200);
  await runCommand(page, '/x npm test', {wait: 'started', focus: false});
  await moveOut();
  await waitForPty(page);
  d.mark('testing');
  await n1;
  const n2 = say(d, 'n2', {wait: false});
  const block = page.locator(sel.block).filter({hasText: 'cart: total'}).last();   // while it runs, the header shows the program's title, not the line
  await block.hover({position: {x: 300, y: 10}});
  await clickOn(page, block.getByTestId('pane-dock'));
  const card = dock.getByTestId('dock-card').first();
  await card.waitFor({state: 'visible', timeout: 15_000});
  d.mark('docked');
  await spotlight(page, card, {ms: 2200});
  await n2;
  const n3 = say(d, 'n3', {wait: false});
  await newDesktop(page, {name: 'docs', settle: 500});
  await runCommand(page, 'ls ~/beagle-demo', {delay: 45});
  d.mark('other-desktop');
  await n3;
  // docking unfolded the first desktop in the sidebar: npm test has its own line under it
  const row = page.locator('nav.sidebar #rail-panel-sessions .children').first().getByRole('treeitem').filter({hasText: 'npm test'}).first();
  await row.filter({hasText: /exit 1/}).waitFor({timeout: 40_000});
  d.mark('failed');
  const n4 = say(d, 'n4', {wait: false});
  const unmark = await note(page, labels.mark);
  await spotlight(page, row, {ms: 3000});
  await n4;
  await unmark();
  const n5 = say(d, 'n5', {wait: false});
  await d.sleep(1800);
  if (!/exit 1/.test(await row.innerText())) throw new Error('the exit code under the first desktop is gone');
  d.mark('still-marked');
  await n5;
  const n6 = say(d, 'n6', {wait: false});
  await selectDesktop(page, 0, {ready: false});
  if (!/exit 1/.test(await card.innerText({timeout: 5_000}))) throw new Error('the failed card is not in the dock on return');
  d.mark('still-there');
  const uncard = await note(page, labels.card);
  await spotlight(page, card, {ms: 2400});
  await n6;
  await uncard();
  const n7 = say(d, 'n7', {wait: false});
  await clickOn(page, card);
  const opened = Date.now();
  await waitAnyPty(page, /2 failed, 46 passed/, 10_000);
  console.log(`  failed: the opened terminal had its output after ${Date.now() - opened} ms`);
  const text = await allPtyText(page);
  if (!/2 failed, 46 passed/.test(text) || !/not ok 48/.test(text)) throw new Error('the opened terminal does not show how the tests ended');
  d.mark('opened');
  await n7;
  await say(d, 'n8');
  await say(d, 'n9');
  d.mark('end');
};
