// An agent that talks to the user through the window: a question answered in place, an interview
// page, a plan to approve, a live table and chart, and a teammate pane it messages and reads.
// The agent is lib/talker.sh (`release-agent`): every step is a real beaglectl call from a terminal.
import {installCursor, openApp, runCommand, waitForPty, clickOn, glide, waitAnyPty, say} from '../../lib/beagle.mjs';

/** Open the question column for the agent's newest question (its marker on the terminal). */
async function openQuestion(page, inside, timeout = 60_000) {
  const col = page.getByTestId('notice-column');
  if (await col.locator(inside).first().isVisible().catch(() => false)) return col;
  const marker = page.getByTestId('post-marker').last();
  await marker.waitFor({state: 'visible', timeout});
  await clickOn(page, marker);
  await col.locator(inside).first().waitFor({state: 'visible', timeout: 15_000});
  return col;
}

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  await runCommand(page, 'release-agent', {wait: 'started'});
  await waitForPty(page);
  await n1;

  // 1. A question with options, answered in place.
  // A post question is drawn by the interview's option cards (ChoiceKind): a `.pick` button per option.
  let col = await openQuestion(page, '[data-testid="post-question"] .pick');
  d.mark('notice');
  await say(d, 'n2');
  // The agent's recommendation arrives already picked; pick it only if it is not.
  const eu = col.locator('[data-testid="post-question"] .pick[data-option="eu"]');
  if ((await eu.getAttribute('aria-pressed')) !== 'true') await clickOn(page, eu);
  else { const b = await eu.boundingBox(); await glide(page, b.x + b.width / 2, b.y + b.height / 2); }
  await d.sleep(700);
  await clickOn(page, col.getByTestId('post-send'));
  await waitAnyPty(page, /You chose: eu/);
  d.mark('noticed');
  await d.sleep(1500);

  // 2. An interview page: take the recommendations, send.
  col = await openQuestion(page, '[data-testid="interview"]');
  d.mark('interview');
  await say(d, 'n3');
  await clickOn(page, col.getByRole('button', {name: /Accept all recommendations/}));
  await d.sleep(1200);
  await clickOn(page, col.getByRole('button', {name: /Send answers/}));
  d.mark('interviewed');
  await d.sleep(1500);

  // 3. A plan to approve.
  col = await openQuestion(page, '[data-testid="surface-plan"]');
  d.mark('plan');
  await say(d, 'n4');
  await clickOn(page, col.getByRole('button', {name: /^Approve$/}));
  await waitAnyPty(page, /Plan:/);
  d.mark('approved');
  await d.sleep(1200);
  await page.getByTestId('notice-column-close').click().catch(() => {});

  // 4. A table and a chart, posted beside the terminal.
  await page.locator('[data-testid="surface-latency"]').waitFor({timeout: 30_000});
  await page.locator('[data-testid="surface-results"]').scrollIntoViewIfNeeded().catch(() => {});
  d.mark('surfaces');
  await say(d, 'n5');

  // 5. A teammate pane, given work by message; the agent reads its answer back.
  await page.waitForFunction(() => document.querySelectorAll('body .xterm').length >= 2, null, {timeout: 30_000});
  d.mark('teammate');
  const n6 = say(d, 'n6', {wait: false});
  await waitAnyPty(page, /teammate: Done/, 90_000);
  d.mark('replied');
  await n6;
  await d.sleep(2500);
};
