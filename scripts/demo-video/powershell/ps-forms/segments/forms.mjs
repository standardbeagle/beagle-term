// Any command as a form: the help popup's Form button turns the command on the line into a field per parameter,
// shows the exact line as you fill it in, and runs it like anything typed. A block's Form button
// reopens the line it ran, prefilled, to change and run again.
import {start, lastBlock, clickOn, chord, typeLine, frame, sel} from '../../lib/ps.mjs';

const field = (form, name) => form.locator(`[data-testid="form-field"][data-parameter="${name}"]`);

async function fillText(page, form, name, text) {
  const input = field(form, name).locator('.cf-input').first();
  await input.scrollIntoViewIfNeeded();
  await clickOn(page, input);
  await input.fill('');
  for (const ch of text) { await page.keyboard.type(ch); await page.waitForTimeout(70); }
}

async function tick(page, form, name) {
  const box = field(form, name).locator('.cf-check input').first();
  await box.scrollIntoViewIfNeeded();
  await clickOn(page, box);
}

export default async (d) => {
  const {page} = d;
  await start(d);
  await d.mark('ready');
  await d.sleep(500);

  let vo = d.say('n1', {wait: false});
  await typeLine(page, 'Get-ChildItem');
  await d.sleep(600);
  // Ctrl+Shift+F is meant to do this, but on this build the global dock binding (dock:focus) takes
  // the chord first ("Nothing docked"); the help popup's Form button is the same openForm().
  // The completion list hides the help popup: dismiss it, then F1 asks for the popup.
  await d.sleep(1000);
  await page.keyboard.press('Escape');
  await d.sleep(300);
  const help = page.locator('[data-testid="command-help"]');
  if (!(await help.isVisible())) await chord(page, 'F1', 'F1');
  await help.waitFor({state: 'visible', timeout: 15_000});
  await d.sleep(900);
  await clickOn(page, help.locator('[data-testid="help-form"]'));
  const form = page.locator('[data-testid="command-form"]');
  await form.waitFor({state: 'visible', timeout: 20_000});
  await field(form, 'Path').waitFor({state: 'visible', timeout: 20_000});
  await d.mark('form');
  await d.sleep(2200);

  await vo;
  vo = d.say('n2', {wait: false});
  await fillText(page, form, 'Path', 'src');
  await d.sleep(500);
  await fillText(page, form, 'Filter', '*.ts');
  await d.sleep(500);
  await tick(page, form, 'Recurse');
  await d.sleep(600);
  await vo;
  vo = d.say('n3', {wait: false});
  await form.locator('[data-testid="form-line"]').scrollIntoViewIfNeeded();
  await d.mark('line');
  await d.sleep(2200);

  await vo;
  vo = d.say('n4', {wait: false});
  await clickOn(page, form.locator('[data-testid="form-run"]'));
  await form.waitFor({state: 'hidden', timeout: 10_000});
  await page.locator(sel.textarea).and(page.locator('[placeholder*="Enter command"]')).waitFor({timeout: 30_000});
  await frame(lastBlock(page));
  await d.mark('ran');
  await d.sleep(2200);

  await vo;
  vo = d.say('n5', {wait: false});
  // Reopen what ran, change one field, run again.
  await clickOn(page, lastBlock(page).locator('[data-testid="execution-form"]'));
  await form.waitFor({state: 'visible', timeout: 20_000});
  await field(form, 'Filter').waitFor({state: 'visible', timeout: 20_000});
  await d.sleep(1200);
  await d.mark('reopen');
  await fillText(page, form, 'Filter', 'server*');
  await d.sleep(1400);
  await chord(page, 'Control+Enter', 'Ctrl + Enter');
  await form.waitFor({state: 'hidden', timeout: 10_000});
  await page.locator(sel.textarea).and(page.locator('[placeholder*="Enter command"]')).waitFor({timeout: 30_000});
  await frame(lastBlock(page));
  await d.mark('ran2');
  await vo;
  await d.sleep(1600);
};
