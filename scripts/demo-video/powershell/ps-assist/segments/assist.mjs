// Help & assist: parameter hints while typing, the help card on a command, Explain on a line,
// PowerShell entries in Go to (Ctrl+Alt+G), and the six-step tour.
import {start, lastBlock, clickOn, runCommand, frame, typeLine, clearLine, chord, hoverOn, sel} from '../../lib/ps.mjs';

export default async (d) => {
  const {page} = d;
  await start(d);
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  // Hints: the parameters of the command being typed; a click adds one.
  await typeLine(page, 'Get-ChildItem ');
  // The completion list (files, history) opens after a debounce and hides the hints: let it
  // arrive, then dismiss it.
  await d.sleep(1300);
  await page.keyboard.press('Escape');
  const hints = page.locator('[data-testid="parameter-hints"]');
  await hints.waitFor({state: 'visible', timeout: 15_000});
  await d.mark('hints');
  await d.sleep(1600);
  await clickOn(page, hints.getByRole('button', {name: /-Filter/}).first());
  await page.keyboard.type('*.md', {delay: 80});
  await d.sleep(900);
  await page.locator(sel.textarea).press('End');
  await page.keyboard.type(' | Select-Object Name, Length', {delay: 55});
  await d.sleep(500);
  await page.keyboard.press('Enter');
  await page.locator(sel.textarea).and(page.locator('[placeholder*="Enter command"]')).waitFor({timeout: 30_000});
  const block = lastBlock(page);
  await frame(block);
  await d.sleep(1200);

  await vo;
  vo = d.say('n2', {wait: false});
  // The help card: hover a command for its module (and synopsis + examples when help is installed;
  // the demo image has none, so the card says how to get it).
  await hoverOn(page, block.locator('.command'));
  await block.locator('[data-testid="help-card"]').waitFor({state: 'visible', timeout: 10_000});
  await d.mark('helpcard');
  await d.sleep(2800);

  await vo;
  vo = d.say('n3', {wait: false});
  // Explain: the line broken into its commands, each argument bound to its parameter.
  await clickOn(page, block.locator('[data-testid="execution-explain"]'));
  await block.locator('[data-testid="explain-stage"]').first().waitFor({state: 'visible', timeout: 15_000});
  await frame(block.locator('[data-testid="explain-panel"]'));
  await d.mark('explain');
  await d.sleep(3400);

  await vo;
  vo = d.say('n4', {wait: false});
  // Go to knows PowerShell: a command opens as a form; "tour" starts the tour.
  await chord(page, 'Control+Alt+G', 'Ctrl + Alt + G');
  const search = page.locator('[aria-label="Search terminals"]');
  await search.waitFor({state: 'visible', timeout: 10_000});
  await page.keyboard.type('Get-Process', {delay: 70});
  await d.mark('goto');
  await d.sleep(2200);
  await search.fill('');
  await page.keyboard.type('tour', {delay: 90});
  await d.sleep(1000);
  await page.keyboard.press('Enter');
  const tour = page.locator('[data-testid="assist-tour"]');
  await tour.waitFor({state: 'visible', timeout: 10_000});
  await d.mark('tour');
  await vo;
  vo = d.say('n5', {wait: false});
  for (let i = 0; i < 5; i++) {
    await d.sleep(2300);
    await clickOn(page, tour.getByRole('button', {name: 'Next'}));
  }
  await d.sleep(2300);
  await d.mark('tourend');
  await clickOn(page, tour.getByRole('button', {name: /Done|Close/}).first());
  await vo;
  await d.sleep(800);
};
