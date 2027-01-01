// A command whose options nobody remembers, opened as a form by its shortcut, filled in and run. The take stops if the
// line it builds is another one, or the zip does not hold the folder.
import {ACTIVE, installCursor, openApp, runCommand, clickOn, openMoving, closeUp, typeSlow, keycap, moveIn, spotlight, sel, say} from '../../lib/beagle.mjs';
import {clearScreen} from '../../powershell/lib/ps.mjs';
import {stackSh} from '../../lib/stack.mjs';

const LINE = /Compress-Archive .*photos.*photos\.zip.*NoCompression/;

export default async (d) => {
  const {page} = d;
  await stackSh(`cd ~/beagle-demo && rm -f *.zip && python3 -c "
import os
from PIL import Image
for folder, name, n in (('photos', 'beach', 8), ('hike', 'trail', 5)):
    os.makedirs(folder, exist_ok=True)
    for i in range(1, n + 1):
        Image.effect_noise((900, 600), 60).convert('RGB').save(f'{folder}/{name}-{i}.jpg', quality=88)
"`);
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await clearScreen(page);

  await runCommand(page, 'ls photos', {delay: 0, jitter: 0});   // what is to be zipped is on the screen when it opens
  const prompt = await page.locator(sel.textarea).boundingBox();
  await page.locator(sel.textarea).click();
  const out = await openMoving(page, {at: {x: prompt.x, y: prompt.y + prompt.height}, scale: 1.35});
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await d.sleep(1200);
  await typeSlow(page, 'Compress-Archive', {delay: 60});
  await d.sleep(900);
  await out();
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await keycap(page, 'Ctrl + Shift + F');
  await page.keyboard.press('Control+Shift+F');
  const form = page.getByTestId('command-form');
  const field = (name) => form.locator(`[data-testid="form-field"][data-parameter="${name}"]`);
  await field('Path').waitFor({timeout: 20_000});
  d.mark('form');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await d.sleep(3000);
  for (const [name, text] of [['Path', 'photos'], ['DestinationPath', 'photos.zip']]) {
    await clickOn(page, field(name).locator('.cf-input'));
    await typeSlow(page, text, {delay: 80});
  }
  d.mark('filled');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  const level = field('CompressionLevel').locator('select');
  await level.scrollIntoViewIfNeeded();
  await level.focus();
  const back4 = await closeUp(page, level, {scale: 1.5, ms: 900});
  await d.sleep(4000);
  for (let i = 0; i < 6 && await level.inputValue() !== 'NoCompression'; i++) { await d.sleep(1100); await page.keyboard.press('ArrowDown'); }
  if (await level.inputValue() !== 'NoCompression') throw new Error('the list has no NoCompression');
  d.mark('level');
  await n4;
  await back4();

  const n5 = say(d, 'n5', {wait: false});
  const line = form.getByTestId('form-line');
  await line.filter({hasText: LINE}).waitFor({timeout: 10_000});
  await line.scrollIntoViewIfNeeded();
  // The line and the button under it, both whole.
  const box = await form.boundingBox(), run = await form.getByTestId('form-run').boundingBox();
  const lineAndRun = {x: box.x, y: run.y + run.height};
  const back5 = await moveIn(page, lineAndRun, {scale: 1.35, ms: 900});
  await d.sleep(5800);
  await back5();
  await clickOn(page, form.getByTestId('form-run'));
  await form.waitFor({state: 'hidden', timeout: 10_000});
  await page.locator(sel.block).last().locator('.badge.success').waitFor({timeout: 30_000});
  const held = await stackSh(`cd ~/beagle-demo && python3 -m zipfile -l photos.zip`);
  if (!/beach-1\.jpg[\s\S]*beach-3\.jpg/.test(held)) throw new Error(`the zip holds:\n${held}`);
  d.mark('ran');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  const again = page.locator(sel.block).last().getByTestId('execution-form');
  await spotlight(page, again, {ms: 1700});
  await d.sleep(1700);
  await clickOn(page, again);
  await field('Path').waitFor({timeout: 20_000});
  await page.waitForFunction(() => document.querySelector('#cf-DestinationPath')?.value === 'photos.zip', null, {timeout: 10_000});
  d.mark('reopened');
  for (const [name, text] of [['Path', 'hike'], ['DestinationPath', 'hike.zip']]) {
    await clickOn(page, field(name).locator('.cf-input'));
    await page.keyboard.press('Control+a');
    await typeSlow(page, text, {delay: 80});
  }
  await line.filter({hasText: "-Path 'hike' -DestinationPath 'hike.zip' -CompressionLevel 'NoCompression'"}).waitFor({timeout: 10_000});
  const back6 = await moveIn(page, lineAndRun, {scale: 1.35, ms: 700});
  await d.sleep(1800);
  await back6(500);
  await clickOn(page, form.getByTestId('form-run'));
  await form.waitFor({state: 'hidden', timeout: 10_000});
  await page.locator(sel.block).last().locator('.badge.success').waitFor({timeout: 30_000});
  d.mark('again');
  await n6;

  const n7 = say(d, 'n7', {wait: false});
  await runCommand(page, 'ls *.zip');
  const zips = page.locator(sel.block).last();
  for (const f of ['photos.zip', 'hike.zip']) await zips.getByText(f).first().waitFor({timeout: 10_000});
  d.mark('zips');
  await closeUp(page, zips, {scale: 1.5, ms: 1800});
  await n7;
  d.mark('end');
};
