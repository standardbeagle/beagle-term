// The web page an assistant is building, in a panel beside it: it clicks its own page, reads the page's console, fixes a
// real error, and the viewer's click works too. The assistant is lib/fake-agent.sh (role `app`); the page, its error and
// every `bctl browser` call are real. The take stops when the page does not fail first, or does not add up afterwards.
import {installCursor, openApp, runCommand, waitForPty, clickOn, dragBy, glide, focusPty, typeSlow, moveIn, spotlight, waitAnyPty, sel, say, voice} from '../../lib/beagle.mjs';
import {bridgeLoopback, cue} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  const panel = page.locator('[data-testid="browser-panel"]:visible').first();
  const app = panel.frameLocator('iframe');
  await installCursor(page);
  await bridgeLoopback(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await page.getByTestId('rail-collapse').evaluate((e) => e.click());                           // the room goes to the terminal and the page
  await d.sleep(600);
  await glide(page, 900, 330);
  await d.mark('go');
  const bar = await page.locator(sel.textarea).boundingBox();
  const typedOut = await moveIn(page, {x: bar.x, y: bar.y + bar.height}, {scale: 1.6, ms: 2500});   // to the words as they are typed
  const n1 = say(d, 'n1', {wait: false});
  await page.locator(sel.textarea).focus();
  const typed = runCommand(page, 'claude --role app "Build me a page that splits a restaurant bill"', {wait: 'started', delay: 28, focus: false});
  await page.waitForFunction((s) => /restaurant bill/.test(document.querySelector(s)?.value ?? ''), sel.textarea, {timeout: 20_000});
  await d.mark('typed');
  await typed;
  await waitForPty(page);
  await n1;
  const n1b = say(d, 'n1b', {wait: false});
  await typedOut(900);
  await d.mark('asked');
  await panel.waitFor({state: 'visible', timeout: 60_000});
  const split = app.getByRole('button', {name: 'Split it'});
  await split.waitFor({timeout: 30_000});
  const divider = page.locator('[data-testid="split-handle"]:visible').first();                 // half each: the page and its address can be read
  const [panes, line] = [await divider.evaluate((e) => e.parentElement.getBoundingClientRect().toJSON()), await divider.boundingBox()];
  await dragBy(page, divider, panes.x + panes.width / 2 - (line.x + line.width / 2));
  const held = await panel.boundingBox();
  await glide(page, held.x + held.width * 0.9, held.y + held.height * 0.85);                    // the author's hand is off the page
  await d.mark('beside');
  await n1b;
  await say(d, 'n2');
  await cue('click');
  await waitAnyPty(page, /Clicked Split it/, 40_000);
  const n2b = say(d, 'n2b', {wait: false});
  await spotlight(page, split, {ms: 2600});                                                     // the assistant's click: the pointer is the viewer's
  await d.sleep(500);
  await d.mark('clicked');
  await n2b;
  const n3 = say(d, 'n3', {wait: false});
  const still = await panel.boundingBox();
  await spotlight(page, {boundingBox: async () => ({x: still.x + 20, y: still.y + still.height * 0.47, width: still.width * 0.6, height: 70})}, {ms: 1500});   // where the result should be: nothing
  await glide(page, still.x + still.width * 0.9, still.y + still.height * 0.85);
  await d.mark('nothing');
  await n3;
  await cue('console');
  const n3b = say(d, 'n3b', {wait: false});
  await waitAnyPty(page, /ReferenceError: count is not defined/, 30_000);
  const pty = await page.locator(sel.activePty).last().boundingBox();
  const faultOut = await moveIn(page, {x: pty.x, y: pty.y}, {scale: 1.5, ms: 1100});            // to the error line
  await d.sleep(1200);
  await d.mark('fault');
  await n3b;
  await faultOut();                                                                             // before the page reloads: that scrolls it over an enlarged picture
  await cue('fix');
  const v = voice(d, import.meta.url);
  const n4 = v.say('n4');
  await v.until('n4', 'clicks again', 500);
  await cue('again');
  await waitAnyPty(page, /\$21\.00 each/, 60_000);
  if (!(await app.locator('#each').innerText()).includes('$21.00')) throw new Error('the panel does not show the result the assistant reports');
  await d.mark('fixed');
  await spotlight(page, app.locator('#each'), {ms: 2400});
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await focusPty(page);
  const ask = await page.locator(sel.activePty).last().boundingBox();
  await glide(page, ask.x + ask.width * 0.6, ask.y + ask.height * 0.8);
  await d.sleep(900);                                                                           // until the voice says it
  await typeSlow(page, 'Add a tip.', {delay: 80});
  await page.keyboard.press('Enter');
  await app.getByRole('button', {name: '20%'}).waitFor({state: 'visible', timeout: 40_000});
  await d.mark('tip');
  await n5;
  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, app.getByRole('button', {name: '20%'}), {position: {x: 64, y: 40}});   // its corner: the number can be read
  await app.getByText('$25.20 each').waitFor({timeout: 10_000});
  const p = await panel.boundingBox();
  await d.sleep(500);
  await d.mark('mine');                                                                         // the pointer still on the 20% it pressed
  await glide(page, p.x + p.width * 0.85, p.y + p.height * 0.9);
  await n6;
  const n7 = say(d, 'n7', {wait: false});
  await spotlight(page, app.locator('#each'), {ms: 3000});
  await n7;
  await d.mark('end');
};
