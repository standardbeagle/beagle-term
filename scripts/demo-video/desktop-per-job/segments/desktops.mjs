// A half-typed commit waits on one desktop while an urgent build gets a desktop of its own; closing that desktop
// leaves the build running, and it comes back further along.
// The take stops if the typed line changes, the commit fails, or the build is another process when it comes back.
import {ACTIVE, glide, installCursor, openApp, runCommand, waitForPty, desktopState, moveIn, spotlight, clickOn, sel, say} from '../../lib/beagle.mjs';
import {lastStep, waitStepAbove} from '../../lib/build-steps.mjs';
import {stackSh} from '../../lib/stack.mjs';
import {note} from '../../lib/slate.mjs';

export default async (d, {labels}) => {
  const {page} = d;
  const bar = page.locator(sel.textarea);
  const type = async (text, ms) => { for (const c of text) { await page.keyboard.type(c); await d.sleep(ms); } };
  const pid = async () => (await stackSh('pgrep -x build.sh')).trim();
  const names = async (want) => { const {names} = await desktopState(page); if (names.join() !== want.join()) throw new Error(`desktops: ${names}`); };
  // The build's terminal has the keyboard, so the desktops are switched and closed in the sidebar.
  const row = (...texts) => texts.reduce((l, hasText) => l.filter({hasText}), page.locator(sel.tabs)).first();
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh("cd ~/beagle-demo && git reset -q && echo '- retry a failed payment twice' >> notes.md && git add notes.md");
  await stackSh('cd ~/beagle-demo && npm run > /dev/null');        // npm's first start on a machine takes seconds
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await runCommand(page, 'git diff --cached --stat', {delay: 0, jitter: 0});
  await page.locator(sel.block).last().filter({hasText: '1 file changed'}).waitFor({timeout: 15_000});

  const box = await bar.boundingBox();
  await bar.click();
  await type('git commit -m "', 0);                            // halfway through already when the film opens
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  // From the whole window slowly down to the line being typed.
  const out = await moveIn(page, {x: box.x, y: box.y + box.height}, {scale: 2.1, ms: 2900, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await d.sleep(500);
  await type('Retry failed pay', 110);
  const typed = await bar.inputValue();
  d.mark('typed');
  await n1;
  await out();

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(5600);                                         // the key when the voice names it
  await page.keyboard.press('Control+t');
  const prompt = page.getByTestId('new-desktop-prompt');
  await prompt.waitFor({timeout: 10_000});
  await d.sleep(500);
  await type('hotfix', 120);
  d.mark('named');
  await d.sleep(400);
  await page.keyboard.press('Enter');
  await prompt.waitFor({state: 'hidden', timeout: 10_000});
  await page.locator(`${sel.textarea}[placeholder^="Enter command"]`).waitFor({timeout: 20_000});
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await runCommand(page, 'cd beagle-demo', {delay: 5, jitter: 2});
  await runCommand(page, 'npm run build', {wait: 'started', delay: 50});
  await waitForPty(page);
  await waitStepAbove(page, 5, 20_000);
  const build = await pid();
  d.mark('building');
  await n3;
  await d.sleep(900);                                          // long enough to see it count

  const n4 = say(d, 'n4', {wait: false});
  await d.sleep(500);
  await clickOn(page, row('beagle-demo', 'Desktop 1'));
  // Until the switch is drawn, the bar in front is still the other desktop's, which is empty.
  await page.waitForFunction(([s, line]) => document.querySelector(s)?.value === line, [sel.textarea, typed], {timeout: 5_000})
    .catch(async () => { throw new Error(`the half-typed line is "${await bar.inputValue()}"`); });
  await spotlight(page, bar, {ms: 2200});
  d.mark('kept');
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await bar.click();
  await page.keyboard.press('End');
  await type('ments"', 200);
  await d.sleep(300);
  await page.keyboard.press('Enter');
  await page.locator(sel.block).last().filter({hasText: /\[main .*1 file changed/s}).waitFor({timeout: 10_000});
  d.mark('committed');
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await clickOn(page, row('hotfix'));
  await waitForPty(page);
  await d.sleep(1700);
  const asked = (q) => { throw new Error(`closing asks: ${q.message()}`); };
  page.once('dialog', asked);                                   // the X closes at once, without a question
  await row('hotfix').hover();
  const shut = row('hotfix').getByTitle('Close desktop'), at = await shut.boundingBox();
  await glide(page, at.x + at.width / 2, at.y + at.height / 2);
  await d.sleep(500);
  const atClose = await lastStep(page);                          // read as the button goes down
  await page.mouse.down();
  await page.mouse.up();
  const closed = page.locator('.detached-item', {hasText: 'hotfix'});
  const head = page.locator('.detached-header');
  await head.waitFor({timeout: 15_000});
  if (await head.getAttribute('aria-expanded') === 'false') await clickOn(page, head);
  await closed.waitFor({timeout: 10_000});
  await names(['Desktop 1']);
  d.mark('closed');
  page.off('dialog', asked);
  await n6;
  const n6b = say(d, 'n6b', {wait: false});
  await spotlight(page, closed, {ms: 2600});
  await d.sleep(3200);
  const stop = closed.getByRole('button', {name: /^Shut down /});
  const s = await stop.boundingBox();
  const near = await moveIn(page, {x: 0, y: s.y}, {scale: 1.8, ms: 900});
  await d.sleep(950);
  const on = await stop.boundingBox();
  await glide(page, on.x + on.width / 2, on.y + on.height + 26); // beside the button: it is shown, not pressed
  await spotlight(page, stop, {ms: 2400});
  await n6b;
  await near();

  const n7 = say(d, 'n7', {wait: false});
  await clickOn(page, closed.getByRole('button', {name: /^Reattach /}).last());
  await waitForPty(page);
  await waitStepAbove(page, atClose + 5);
  if (await pid() !== build) throw new Error('the build is another process');
  const unlabel = await note(page, `${labels.closed} ${atClose}`, {live: sel.anyPty, left: '74%', top: '45%'});
  d.mark('back');
  await n7;
  await unlabel();
  const n8 = say(d, 'n8', {wait: false});
  await d.sleep(1900);
  await clickOn(page, row('beagle-demo', 'Desktop 1'));        // both results: the commit here, the build still running in the sidebar
  const commit = page.locator(sel.block).last().filter({hasText: /\[main .*1 file changed/s});
  await commit.waitFor({timeout: 10_000});
  await spotlight(page, commit, {ms: 2600});
  if (await pid() !== build) throw new Error('the build has ended');
  d.mark('both');
  await n8;
  d.mark('end');
};
