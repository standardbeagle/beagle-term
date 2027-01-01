// The desk's window and the phone's client side by side, both live: a build and a scripted coding assistant, watched and answered from
// the phone. The take stops if the two show different builds or if the assistant's question is not answered by the phone's tap.
import {allPtyText, frontConsole, moveIn, openTile, runCommand, say} from '../../lib/beagle.mjs';
import {openDesk} from '../../lib/desk.mjs';
import {note} from '../../lib/slate.mjs';
import {DESK_ID, openPhone, phoneScreen, tap} from '../../lib/phone.mjs';
import {bctl, findTerminal} from '../../lib/stack.mjs';

const PROJECT = '/home/demo/beagle-demo';
const stepIn = (text) => Math.max(0, ...[...text.matchAll(/\[ *(\d+)\/\d+\]/g)].map((m) => Number(m[1])));

export default async (d, {labels}) => {
  const {page} = d;
  const setup = await openDesk(d);
  await runCommand(setup, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await frontConsole(setup);
  const build = await openTile(setup, 'npm', ['run', 'build'], PROJECT);
  await openTile(setup, 'claude', ['--role', 'api', 'Add retry with backoff to the payments client'], PROJECT,
    {beside: build, split: {dir: 'h', share: 0.5}});
  // Halves, as a drag on the border makes them; else the pane that waits for an answer takes most of the room.
  await setup.evaluate(async () => {
    const {desktopStore} = await import('/src/lib/stores/desktop.svelte.ts');
    const id = desktopStore.activeDesktopId;
    for (let i = 0; !desktopStore.splitPairFor(id); i++) {
      if (i > 50) throw new Error('the two terminals are not side by side');
      await new Promise((r) => setTimeout(r, 200));
    }
    desktopStore.setSplitRatio(id, 0.5);
  });
  await setup.waitForTimeout(1000);   // the daemon keeps it for the window the film opens
  const assistant = await findTerminal(['claude', 'api']);
  const screenOf = async () => bctl('term', 'read', assistant.processId);
  await setup.close();

  const phone = await openPhone(page, `${d.env.UPSTREAM_URL}m/`, {desk: d.env.UPSTREAM_URL});
  const desk = page.frameLocator(`#${DESK_ID}`);
  await phoneScreen(page, false);
  await phone.getByTestId('mobile-link').and(phone.locator('[data-link="connected"]')).waitFor({timeout: 60_000});
  const cards = phone.getByTestId('mobile-terminal-card');
  await phone.getByTestId('mobile-tab-terminals').dispatchEvent('click');
  await cards.filter({hasText: /build/}).first().waitFor({timeout: 30_000});
  await desk.locator('.xterm').filter({visible: true}).first().waitFor({timeout: 60_000});

  const at = await page.locator(`#${DESK_ID}`).boundingBox();
  d.mark('go');
  const moveOut = await moveIn(page, {x: at.x + at.width, y: at.y + at.height / 3}, {scale: 1.35, ms: 3400});   // to the two terminals
  await say(d, 'n1');
  await moveOut();
  await phoneScreen(page, true);
  const drawn = await note(page, labels.phone_note);
  d.mark('phone-on');
  await say(d, 'n2');
  await drawn();

  const n3 = say(d, 'n3', {wait: false});
  await tap(page, cards.filter({hasText: /build/}).first());
  const screen = phone.getByTestId('watch-screen');
  await screen.filter({hasText: /\[ *\d+\/\d+\]/}).waitFor({timeout: 20_000});
  const [here, there] = [stepIn(await screen.innerText()), stepIn(await deskText(page))];
  if (!here || Math.abs(here - there) > 5) throw new Error(`the phone shows step ${here}, the desk ${there}`);
  d.mark('same');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await tap(page, phone.getByTestId('terminal-back'));
  await tap(page, cards.filter({hasText: /Claude Code/}).first());
  const yes = phone.getByTestId('terminal-answer').filter({hasText: /Yes/}).first();
  await yes.waitFor({timeout: 30_000});
  d.mark('asks');
  await d.sleep(1800);
  await tap(page, yes);
  // No "Type anyway" here: this stack's phone page shares the window's connection, so nothing is held by the desk.
  await phone.getByTestId('terminal-status').filter({hasText: 'Sent.'}).waitFor({timeout: 10_000});
  d.mark('answered');
  await n4;
  const n5 = say(d, 'n5', {wait: false});
  for (let i = 0; !/vitest/.test(await screenOf()); i++) {
    if (i > 40) throw new Error('the assistant did not go on after the phone\'s answer');
    await d.sleep(500);
  }
  d.mark('goes-on');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await tap(page, phone.getByTestId('terminal-back'));
  d.mark('list');
  await n6;
  await say(d, 'n7');
  await say(d, 'n8');
  d.mark('end');
};

/** What the desk window's terminals show, from its own buffers. */
const deskText = async (page) => {
  const frame = await (await page.locator(`#${DESK_ID}`).elementHandle()).contentFrame();
  return allPtyText(frame);
};
