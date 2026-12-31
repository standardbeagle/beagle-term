// A build runs in a terminal of its own while the prompt below it stays free for the next command; the
// build goes to the dock, a coding assistant gets a desktop of its own, and after a reload all of it is there.
// The take stops if the bar is taken, the listing is text, the build stands still or is another process at the end.
import {ACTIVE, installCursor, openApp, reload, runCommand, waitForPty, newDesktop, selectDesktop, clickOn, glide, moveIn, spotlight, sel, say} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {stackSh} from '../../lib/stack.mjs';
import {note} from '../../lib/slate.mjs';

const pidOf = async (name) => (await stackSh(`pgrep -x ${name}`)).trim();

export default async (d, {labels}) => {
  const {page} = d;
  const show = (index) => selectDesktop(page, index, {ready: false, timeout: 60_000});
  const dock = page.locator('aside.dock-sidebar');
  const card = dock.getByTestId('dock-card').first();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});

  const prompt = await page.locator(sel.textarea).boundingBox();
  await page.locator(sel.textarea).click();
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const moveOut = await moveIn(page, {x: prompt.x, y: prompt.y + prompt.height}, {scale: 2.2, ms: 2700, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await d.sleep(2900);           // it types when the voice says so
  await runCommand(page, 'npm run build', {wait: 'started', delay: 45, jitter: 15, focus: false});
  await waitForPty(page);
  await moveOut();
  await waitStepAbove(page, 5, 20_000);
  const build = await pidOf('build.sh');
  await n1;

  // The build has a terminal of its own, so the bar below it takes the next command.
  const bar = page.locator(`${sel.textarea}[placeholder^="Enter command"]`);
  await bar.waitFor({timeout: 10_000});
  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(900);
  await spotlight(page, bar, {ms: 2400});
  d.mark('free');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  const atList = await lastStep(page);
  await d.sleep(2600);           // typed when the voice comes to it
  await runCommand(page, 'ls -la | Select-Object -Last 5');
  const table = page.locator(sel.block).last();
  const heading = table.locator('.fl-sort', {hasText: 'size'});
  await heading.waitFor({state: 'visible', timeout: 10_000});   // a table, not text
  await waitStepAbove(page, atList, 10_000);                    // and the build went on beside it
  d.mark('listed');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await d.sleep(1200);
  await clickOn(page, heading);
  await table.locator('.fl-sort.sorted', {hasText: 'size'}).waitFor({timeout: 5_000});   // sorted
  const top = await table.getByRole('treeitem').first().innerText();
  if (!top.includes('logo.png')) throw new Error(`the biggest file is not on top: ${top}`);
  const h = await heading.boundingBox();
  const tableOut = await moveIn(page, {x: h.x + h.width / 2, y: h.y + h.height / 2}, {scale: 1.35, ms: 1200});   // on the pointer, so it stays put
  d.mark('sorted');
  await n4;
  await tableOut();

  const n5 = say(d, 'n5', {wait: false});
  // The block's header shows its buttons while the pointer is over it.
  const block = page.locator(sel.block).filter({hasText: 'compiling src/'}).first();
  const box = await block.boundingBox();
  await glide(page, box.x + box.width * 0.6, box.y + 12);
  const dockIt = block.getByTestId('pane-dock');
  await dockIt.waitFor({state: 'visible', timeout: 10_000});
  await spotlight(page, dockIt, {ms: 1500});
  const atDock = await lastStep(page);
  await clickOn(page, dockIt);
  await card.waitFor({state: 'visible', timeout: 15_000});
  d.mark('docked');
  await spotlight(page, card, {ms: 2600});
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await newDesktop(page, {name: 'assistant', settle: 200});
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'claude --role api "Add retry with backoff to the payments client"', {wait: 'started', delay: 14, jitter: 5});
  await waitForPty(page);
  await page.locator(sel.activePty).last().filter({hasText: 'Reading src/payments'}).waitFor({timeout: 20_000});   // it says what it does
  d.mark('assistant');
  await n6;

  const n7 = say(d, 'n7', {wait: false});
  await show(0);
  await card.waitFor({state: 'visible', timeout: 15_000});
  await d.sleep(500);
  await clickOn(page, card);
  await waitForPty(page);
  await waitStepAbove(page, atDock + 10);
  d.mark('output');
  await n7;

  const n8 = say(d, 'n8', {wait: false});
  await d.sleep(900);
  const atReload = await lastStep(page);
  d.mark('reloading');
  await reload(page, {ready: false});
  await waitForPty(page);
  await waitStepAbove(page, atReload);
  if (await pidOf('build.sh') !== build) throw new Error('the build after the reload is another process');
  const unlabel = await note(page, `${labels.reload} ${atReload}`, {live: sel.anyPty});
  d.mark('reloaded');
  await n8;
  await unlabel();

  const n9 = say(d, 'n9', {wait: false});
  const waiting = page.locator(sel.tabs).nth(1);
  await waiting.filter({hasText: 'needs you'}).waitFor({timeout: 60_000});
  await spotlight(page, waiting, {ms: 1500});
  await d.sleep(1200);
  await show(1);
  await waitForPty(page);
  await page.locator(sel.activePty).last().filter({hasText: 'Do you want to proceed?'}).waitFor({timeout: 10_000});
  d.mark('question');
  await n9;
  const n10 = say(d, 'n10', {wait: false});
  await d.sleep(500);
  await page.locator(sel.activePty).last().click();
  await page.keyboard.press('1');
  await page.locator(sel.activePty).last().filter({hasText: 'Running vitest'}).waitFor({timeout: 10_000});   // the answer reached it
  d.mark('answered');
  await n10;
  await show(0);
  await waitForPty(page);
  await say(d, 'n11');
  d.mark('end');
};
