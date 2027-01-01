// The number that was worth a tab switch stands on the status bar: pushed by a test script, then
// printed by a command BeagleTerm runs on a timer. The take stops if an item is missing, is not
// replaced in place, does not bring its terminal back, or if the timed number never changes.
import {installCursor, openApp, newDesktop, selectDesktop, clickOn, moveIn, spotlight, say, sel} from '../../lib/beagle.mjs';
import {closeSettings, during, fill, line, lived, see, settings, shell, waitShown} from '../../lib/beats.mjs';
import {stackSh} from '../../lib/stack.mjs';

const OTHER = 0, TESTS = 1;
const LOAD = "cut -d' ' -f1 /proc/loadavg";
const TEST_SH = `#!/bin/sh
# a stand-in for a test suite in watch mode: it passes, and fails after src/cart.ts changes
sleep 1
for t in cart checkout login search; do echo "PASS  $t.test.ts"; sleep 0.2; done
echo; echo "142 passed, waiting for changes"
bctl status set tests "142 passed" --tone ok --title "Last run: 142 passed"
until [ -e src/cart.ts ]; do sleep 0.3; done
echo; echo "src/cart.ts changed, running again"; sleep 1
for t in "cart adds an item" "cart keeps its total" "checkout asks for an address"; do echo "FAIL  $t"; done
echo; echo "139 passed, 3 failed"
bctl status set tests "3 failed" --tone bad --title "Last run: 139 passed, 3 failed"
`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`rm -f ~/beagle-demo/src/cart.ts; cat > ~/beagle-demo/test.sh <<'EOS'\n${TEST_SH}EOS\nchmod +x ~/beagle-demo/test.sh`);
  await shell(page);
  await line(page, 'git log --oneline', {delay: 0});
  await newDesktop(page, {name: 'tests'});
  await shell(page);
  const item = (text) => page.locator('button.status-item').filter({hasText: text});
  const gone = async (text) => { if (await item(text).count()) throw new Error(`"${text}" is still on the bar`); };

  await lived(page);
  const view = page.viewportSize();
  d.mark('go');
  const empty = {boundingBox: async () => ({x: view.width / 2, y: view.height - 24, width: view.width / 2 - 100, height: 18})};
  await spotlight(page, empty, {ms: 4200, pad: 2});
  const out = await moveIn(page, {x: view.width, y: view.height}, {ms: 4800, ease: 'linear'});
  await say(d, 'n1');
  await out();

  const n2 = during(d, 'n2');
  await line(page, 'clear', {delay: 0});
  await line(page, './test.sh --watch');
  await item('142 passed').waitFor({timeout: 15_000});
  d.mark('passed');
  await spotlight(page, item('142 passed'), {ms: 2600});
  await n2();

  const n3 = during(d, 'n3');
  await selectDesktop(page, OTHER, {ready: false});
  if (!await item('142 passed').isVisible()) throw new Error('the item is not on the bar in the other tab');
  d.mark('other-tab');
  await spotlight(page, item('142 passed'), {ms: 2000});
  await n3();

  const n4 = during(d, 'n4');
  await stackSh(`echo "export const cart = [];" > ~/beagle-demo/src/cart.ts`);   // the change the tests wait for
  await item('3 failed').waitFor({timeout: 20_000});
  await gone('142 passed');
  d.mark('failed');
  await spotlight(page, item('3 failed'), {ms: 2200});
  await n4();

  const n5 = during(d, 'n5');
  await clickOn(page, item('3 failed'));
  await page.waitForTimeout(700);
  if (!/\bactive\b/.test((await page.locator(sel.tabs).nth(TESTS).getAttribute('class')) || '')) throw new Error('the click did not bring the tests tab back');
  await waitShown(page, /FAIL {2}cart adds an item/);
  d.mark('back');
  await n5();

  const n6 = during(d, 'n6');
  await settings(page, 'Add-ons');
  const form = page.locator('[data-sk-editor]');
  const command = form.getByPlaceholder('df -h / | tail -1');
  await n6.skip(async () => {
    await clickOn(page, page.getByRole('button', {name: '+ Add add-on'}));
    await page.getByRole('radio', {name: 'Status-bar command'}).click({force: true});
    await fill(page, form.getByLabel('Label', {exact: false}).first(), 'Load');
    await fill(page, command, LOAD, {delay: 0});
  });
  await form.getByLabel('Every (seconds)', {exact: false}).first().fill('5');
  await spotlight(page, command, {ms: 1800});
  d.mark('form');
  await n6.line;
  await see(page, form.locator('.sk-btn-primary'));
  await clickOn(page, form.locator('.sk-btn-primary'));
  await item('Load').waitFor({timeout: 20_000});
  await closeSettings(page);
  await n6();

  const n7 = during(d, 'n7');
  const first = await item('Load').innerText();
  d.mark('load');
  await spotlight(page, item('Load'), {ms: 2400});
  await page.waitForFunction(({first}) => [...document.querySelectorAll('button.status-item')].some((e) => /Load/.test(e.textContent) && e.textContent.trim() !== first), {first: first.trim()}, {timeout: 40_000});
  d.mark('load-changed');
  console.log(`  bar: load went from ${first.trim()} to ${(await item('Load').innerText()).trim()}`);
  await n7();
  await say(d, 'n8');
  const back = await moveIn(page, {x: view.width, y: view.height}, {ms: 1600});
  await say(d, 'n9');
  d.mark('end');
  await back();
};
