// The leader key from inside vim: Ctrl+W takes out a mistyped word there, because that key is vim's. j goes to the other desktop's build and ; comes back, the
// note is finished and saved, and ? shows every key.
// The take stops if a key does not do what the menu says, the build stands still, or the saved note holds another letter.
import {installCursor, moveIn, openApp, runCommand, newDesktop, desktopState, waitAnyPty, waitScreen, allPtyText, typeSlow, keycap, spotlight, sel, say} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {stackSh} from '../../lib/stack.mjs';

/** One sentence, begun before the look at the build and finished after it. */
const NOTE = ['ask about the ', 'refund ', 'page tomorrow'];
const TYPO = 'refnud ';

export default async (d) => {
  const {page} = d;
  const menu = page.getByTestId('leader-menu');
  const entry = (id) => page.locator(`[data-testid="leader-entry"][data-id="${id}"]`).first();
  const leader = async () => { await keycap(page, "Ctrl + '", {ms: 900}); await page.keyboard.press("Control+'"); };
  /** Ctrl+W in vim, which takes out the last word typed. */
  const takeOut = async (word) => {
    await keycap(page, 'Ctrl + W', {ms: 1300});
    await page.keyboard.press('Control+W');
    await d.sleep(900);
    if (new RegExp(word.trim()).test(await allPtyText(page))) throw new Error(`Ctrl+W did not take ${word}out in vim`);
  };
  const front = async (name) => {
    const s = await desktopState(page);
    if (s.names[s.ids.indexOf(s.active)] !== name) throw new Error(`${name} is not in front: ${s.names}`);
  };
  const press = async (id, key) => {
    const shown = (await entry(id).locator('kbd').first().innerText()).trim();
    if (shown !== key) throw new Error(`the menu shows ${shown} for ${id}, not ${key}`);
    await page.keyboard.press(key);
    await menu.waitFor({state: 'hidden', timeout: 5_000});
  };

  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await newDesktop(page, {name: 'notes'});
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await newDesktop(page, {name: 'build'});
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'npm run build', {wait: 'started', delay: 0});
  await page.keyboard.press('Control+Shift+Tab');
  const at = (await desktopState(page)).names.indexOf('notes') + 1;
  await page.keyboard.press(`Control+${at}`);
  await d.sleep(900);
  await front('notes');
  await page.locator(sel.textarea).click();
  await runCommand(page, 'vim notes.md', {wait: 'started', delay: 0});
  await waitAnyPty(page, /notes\.md/);
  // vim has the keyboard as soon as it starts.
  await page.waitForFunction(() => !!document.activeElement?.closest('.xterm'), null, {timeout: 15_000});
  await d.sleep(500);
  d.mark('go');

  const n1 = say(d, 'n1', {wait: false});
  const text = await page.locator(sel.anyPty).last().boundingBox();
  const wide = await moveIn(page, {x: text.x, y: text.y}, {scale: 1.35, ms: 2600, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await typeSlow(page, `GA${NOTE[0]}${TYPO}`, {delay: 70});
  await waitScreen(page, new RegExp(TYPO.trim()));
  await d.sleep(1100);                                         // long enough to see the mistake
  await takeOut(TYPO);
  d.mark('word');
  await typeSlow(page, NOTE[1], {delay: 110});
  await n1;
  await wide();

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(6600);                                         // the key when the voice names it
  await leader();
  await menu.waitFor({timeout: 5_000});
  d.mark('menu');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await spotlight(page, entry('desktop:next'), {ms: 2000});
  await d.sleep(3200);
  await press('desktop:next', 'j');
  await front('build');
  await waitStepAbove(page, 5, 20_000);
  const seen = await lastStep(page);
  d.mark('build');
  await n3;
  if (await lastStep(page) <= seen) throw new Error(`the build stands still at step ${seen}`);

  const n4 = say(d, 'n4', {wait: false});
  await d.sleep(1500);
  await leader();
  await menu.waitFor({timeout: 5_000});
  await d.sleep(900);                                           // the pressed key is gone from the picture first
  await spotlight(page, entry('desktop:prev'), {ms: 1500});
  await d.sleep(1700);
  await press('desktop:prev', ';');
  await d.sleep(500);
  await front('notes');
  await waitScreen(page, new RegExp(NOTE[0] + NOTE[1].trim()));
  d.mark('back');
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await typeSlow(page, NOTE[2], {delay: 90});
  await page.keyboard.press('Escape');
  await d.sleep(400);
  await typeSlow(page, ':w\n', {delay: 160});
  await waitAnyPty(page, /written/);
  const saved = (await stackSh('tail -1 ~/beagle-demo/notes.md')).trim();
  if (saved !== '- ' + NOTE.join('')) throw new Error(`the note reads "${saved}"`);
  d.mark('written');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await d.sleep(600);
  await leader();
  await menu.waitFor({timeout: 5_000});
  await d.sleep(700);
  await page.keyboard.press('Shift+Slash');
  await page.getByTestId('leader-cheatsheet').waitFor({timeout: 5_000});
  d.mark('sheet');
  await d.sleep(1200);
  await spotlight(page, page.getByTestId('leader-cheatsheet').getByText('Next desktop').first().locator('xpath=..'), {ms: 2600, pad: 1});
  await n6;
  await page.keyboard.press('Escape');

  const n7 = say(d, 'n7', {wait: false});
  const end = await page.locator(sel.anyPty).last().boundingBox();
  await moveIn(page, {x: end.x, y: end.y}, {scale: 1.35, ms: 1500});
  await d.sleep(1500);
  await typeSlow(page, 'A maybe', {delay: 60});                // and once more, as the voice says whose key it is
  await takeOut('maybe ');
  await n7;
  if ((await stackSh('pgrep -xc vim')).trim() !== '1') throw new Error('vim has ended');
  d.mark('end');
};
