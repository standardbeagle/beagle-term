// An assistant's chat, its question and the web page it works on, side by side in one window: it changes the page, asks one
// thing on a card, one press answers it, and the page shows the result. The assistant is lib/fake-chat.mjs in a real `/acp`
// chat panel; the page, its panel and the card are real. The take stops if the card does not open by itself, if chat, card and
// page cannot all be read while it asks, or if the button is not there after.
import {installCursor, openApp, runCommand, clickOn, glide, typeSlow, moveIn, spotlight, voice} from '../../lib/beagle.mjs';
import {bridgeLoopback} from '../../lib/stack.mjs';

export default async (d) => {
  const {page} = d;
  const v = voice(d, import.meta.url);
  const chat = page.locator('.desktop-content:not(.hidden) .acp-layer .ai-chat').last();
  const column = page.getByTestId('notice-column');
  const panel = page.locator('[data-testid="browser-panel"]:visible').first();
  const cafe = panel.frameLocator('iframe');
  await installCursor(page);
  await bridgeLoopback(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await page.getByTestId('rail-collapse').evaluate((e) => e.click());            // the room goes to the chat, the page and the card
  await runCommand(page, '/acp demo-agent', {wait: false, delay: 0, jitter: 0});
  const input = chat.locator('.input-area textarea').first();
  await input.waitFor({state: 'visible', timeout: 30_000});
  await glide(page, 900, 330);
  await d.sleep(800);

  await d.mark('go');
  const n1 = v.say('n1');
  const box = await input.boundingBox();
  const typedOut = await moveIn(page, {x: box.x, y: box.y + box.height}, {scale: 1.6, ms: 5000, ease: 'linear'});   // to the words as they are typed
  await input.focus();
  await v.until('n1', 'Add a button', 300);
  await typeSlow(page, 'Add a button to book a table', {delay: 60});
  await d.mark('typed');
  await n1;
  await typedOut(900);
  await page.keyboard.press('Enter');
  const n2 = v.say('n2');
  await cafe.getByText('Opening hours').waitFor({timeout: 60_000});
  await d.sleep(800);
  await d.mark('page');
  await n2;
  const option = (id) => column.locator(`.pick[data-option="${id}"]`).first();
  await option('hours').waitFor({state: 'visible', timeout: 60_000});            // it opens by itself: nothing is clicked
  const n3 = v.say('n3');
  await d.sleep(900);
  const sizes = {chat: (await chat.boundingBox())?.width ?? 0, page: (await panel.boundingBox())?.width ?? 0, card: (await column.boundingBox())?.width ?? 0};
  if (Math.min(...Object.values(sizes)) < 260) throw new Error(`the chat, the page and the card cannot all be read: ${JSON.stringify(sizes)}`);
  await d.mark('card');
  await d.sleep(700);                                                            // chat, page and card once, whole
  const q = await column.boundingBox();
  const cardOut = await moveIn(page, {x: q.x + q.width, y: q.y}, {scale: 1.4, ms: 1100});      // then the question, larger, with the page still beside it
  await v.until('n3', 'At the top', 600);
  await spotlight(page, option('top'), {ms: 2400, pad: 20});
  await d.sleep(500);
  await d.mark('choices');
  await n3;
  await cardOut();
  const n4 = v.say('n4');
  await v.until('n4', 'Sunday closes earlier', 700);
  await spotlight(page, cafe.locator('tr', {hasText: 'Sunday'}), {ms: 4000});
  await d.sleep(500);
  await d.mark('look');
  await n4;
  const n5 = v.say('n5');
  await v.until('n5', 'I pick');
  const pick = await option('hours').boundingBox();
  await clickOn(page, option('hours'), {position: {x: pick.width - 7, y: pick.height - 6}});   // not the recommended one; at its corner, so that it can be read
  await d.sleep(600);
  await d.mark('chosen');
  await v.until('n5', 'press Answer');
  await clickOn(page, column.getByTestId('post-send'));
  const sent = column.getByText(/\(delivered\)/).first();
  await sent.waitFor({state: 'visible', timeout: 10_000});
  const line = await sent.boundingBox();                                         // the card closes itself 2.5 s after the answer: in and out before that
  const sentOut = await moveIn(page, {x: q.x + q.width, y: line.y}, {scale: 1.8, ms: 500});    // the smallest words on screen, and the proof
  await d.sleep(540);
  await spotlight(page, sent, {ms: 1600, pad: 5});
  await d.sleep(450);
  await d.mark('delivered');
  await d.sleep(550);
  if (!(await sent.isVisible())) throw new Error('the card closed before its line could be read');
  await sentOut(450);
  await cafe.locator('main .book').waitFor({state: 'visible', timeout: 40_000});
  await chat.getByText('under the opening hours now').waitFor({timeout: 20_000});
  await n5;
  await column.waitFor({state: 'hidden', timeout: 10_000});                       // the card has done its part and closes itself
  await d.sleep(900);
  const n6 = v.say('n6');
  const c = await chat.boundingBox();
  await glide(page, c.x + c.width * 0.6, c.y + c.height * 0.6);
  await spotlight(page, cafe.locator('main .book'), {ms: 3000});
  await d.sleep(500);
  await d.mark('end');
  await n6;
};
