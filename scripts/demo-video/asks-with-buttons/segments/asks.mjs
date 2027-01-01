// A question lost in a wall of text, asked again as cards: one click for the first, one page for the next two, a
// plan to approve. The assistant is lib/fake-agent.sh (role `release`); its calls to BeagleTerm are real `bctl` calls.
// The take stops if a card does not open by itself, or if the terminal does not show the answer that was clicked.
import {installCursor, glide, openApp, runCommand, waitForPty, clickOn, focusPty, typeSlow, moveIn, spotlight, spotlightRows, waitAnyPty, sel, voice} from '../../lib/beagle.mjs';
import {cue} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  const v = voice(d, import.meta.url);
  const column = page.getByTestId('notice-column');
  const press = async (name) => clickOn(page, column.getByRole('button', {name}).first());
  const option = (id) => column.locator(`.pick[data-option="${id}"]`).first();
  // The camera on the top of the column, where a card's question and choices are; the send button at its foot is out of view.
  const onCard = async (scale) => {
    const c = await column.boundingBox();
    return moveIn(page, {x: c.x + c.width, y: c.y}, {scale, ms: 1100});
  };
  // The pointer waits on the empty last line of the terminal, not on a button of the next card that opens under it.
  const pointerAway = async () => { const b = await page.locator(sel.activePty).last().boundingBox(); await glide(page, b.x + b.width * 0.5, b.y + b.height * 0.97); };
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'claude --role release "Get 0.3.0 ready to release"', {wait: 'started', delay: 0, jitter: 0});
  await waitForPty(page);
  await waitAnyPty(page, /this is\s+settled/, 40_000);
  await d.sleep(800);

  const box = await page.locator(sel.activePty).last().boundingBox();
  await d.mark('go');
  const n1 = v.say('n1');
  const out = await moveIn(page, {x: box.x + 200, y: box.y + box.height * 0.45}, {scale: 1.5, ms: 5000, ease: 'linear'});
  await n1;
  const n2 = v.say('n2');
  await d.sleep(2200);
  await spotlightRows(page, /which region should/, /behind a flag/, {ms: 5200});      // the three questions, where they are
  await d.sleep(500);
  await d.mark('buried');
  await n2;
  await out();

  const n3 = v.say('n3');
  await focusPty(page);
  await v.until('n3', 'I type one sentence', 300);
  await typeSlow(page, 'Ask me that so I can click it.', {delay: 55});
  await d.sleep(400);
  await page.keyboard.press('Enter');
  await n3;
  await option('eu').waitFor({state: 'visible', timeout: 30_000});           // it opens by itself: nothing is clicked
  await d.mark('card');
  const n4 = v.say('n4');
  await d.sleep(1500);
  const cardOut = await onCard(1.5);
  await d.sleep(1300);
  await spotlight(page, option('eu'), {ms: 2600});
  await d.mark('reasons');
  await n4;

  const n5 = v.say('n5');
  await v.until('n5', 'I click US East');
  await clickOn(page, option('us'));
  await d.sleep(700);
  await d.mark('chosen');                                                     // against the recommendation, and not sent yet
  await v.until('n5', 'press Answer', 1600);
  await cardOut();
  await clickOn(page, column.getByTestId('post-send'));
  await waitAnyPty(page, /You chose: US East/);
  await pointerAway();
  await d.mark('answered');
  await n5;

  await column.getByRole('button', {name: /Accept all recommendations/}).waitFor({state: 'visible', timeout: 30_000});
  await d.mark('page');
  const n6 = v.say('n6');
  const pageOut = await onCard(1.4);
  await v.until('n6', 'so starting small');
  await pageOut();
  const sheet = column.getByText('Keep the new retries behind a flag?').first();
  await sheet.evaluate((e) => { let p = e.parentElement; while (p && p.scrollHeight <= p.clientHeight + 4) p = p.parentElement; p?.scrollBy({top: 45, behavior: 'smooth'}); });
  await d.sleep(700);                                                         // both questions in view before one click answers both
  await d.mark('both');
  await v.until('n6', 'I click "Accept');
  await press(/Accept all recommendations/);
  await column.getByText('2 of 2 answered').waitFor({state: 'visible', timeout: 10_000});
  await d.sleep(700);
  await d.mark('accepted');
  await v.until('n6', '"Send answers"');
  await press(/Send answers/);
  await waitAnyPty(page, /10%, 50%, everyone/);
  await pointerAway();
  await d.mark('sent');
  await n6;

  await column.getByTestId('surface-plan').waitFor({state: 'visible', timeout: 30_000});
  if (!(await column.innerText()).includes('US East')) throw new Error('the plan does not carry the region that was clicked');
  const n7 = v.say('n7');
  const planOut = await onCard(1.5);
  await d.sleep(1200);
  await d.mark('plan');
  await n7;
  const n7b = v.say('n7b');
  await v.until('n7b', 'I click Approve', 1700);
  await planOut();
  await press(/^Approve$/);
  await waitAnyPty(page, /Plan: /);
  await d.mark('approved');
  await n7b;
  const n8 = v.say('n8');
  await cue('checks');
  await waitAnyPty(page, /0\.3\.0 is ready for US East/, 60_000);
  const last = await page.locator(sel.activePty).last().boundingBox();
  const endOut = await moveIn(page, {x: last.x, y: last.y + last.height}, {scale: 1.4, ms: 1600});
  await d.sleep(1400);
  await d.mark('released');
  await d.sleep(1400);
  await endOut(1200);                                                         // the end: the terminal and the approved plan, both
  await n8;
  await d.mark('end');
};
