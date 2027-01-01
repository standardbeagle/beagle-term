// Two programs run in the dock as live miniatures while the command bar stays free. A change breaks a test, the
// miniature shows it, one click brings that terminal back, and the fix turns it green again.
// The take stops if a program is missing from the dock, or the tests do not really fail and pass again.
import {installCursor, moveIn, openApp, runCommand, showDock, spotlight, glide, typeSlow, sel, say} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const PROGRAMS = ['node server.js', 'node --test --watch total.test.mjs'];

export default async (d) => {
  const {page} = d;
  const bar = page.locator(sel.textarea);
  const dock = page.locator('aside.dock-sidebar');
  const cards = dock.getByTestId('dock-card');
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`cd ~/beagle-demo && cat > server.js <<'S'
const http = require('http');
http.createServer((q, r) => { const l = q.method + ' ' + q.url + ' 200'; console.log(l); r.end('ok\\n'); })
  .listen(3000, '127.0.0.1', () => console.log('orders API on http://127.0.0.1:3000'));
S
echo 'export const total = (price, count) => price * count;' > total.mjs
cat > total.test.mjs <<'S'
import test from 'node:test'; import assert from 'node:assert';
import {total} from './total.mjs';
test('two at 5 cost 10', () => assert.equal(total(5, 2), 10));
S`);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});

  const start = async (command, delay, close) => {
    if (close) {
      // Out before Enter: a terminal that starts in an enlarged picture takes its size from it, and its card is huge.
      for (const c of command) { await page.keyboard.type(c); await d.sleep(delay); }
      await close();
      await page.keyboard.press('Enter');
    } else {
      await bar.click();
      await runCommand(page, command, {wait: 'started', delay});
    }
    // A program that starts takes the keyboard, so the dock key reaches its terminal without a click.
    await page.waitForFunction(() => !!document.activeElement?.closest('.xterm'), null, {timeout: 15_000});
    await d.sleep(700);
  };
  const toDock = async (count) => {
    await page.keyboard.press('Control+Shift+D');
    await page.waitForFunction((n) => document.querySelectorAll('aside.dock-sidebar [data-testid="dock-card"]').length === n, count, {timeout: 15_000});
  };
  const server = cards.nth(0), watcher = cards.nth(1);          // in the order they were docked
  /** The last line in a card's miniature that matches `any` says `want`, and it is in the picture; resolves to it. */
  const line = async (card, any, want) => {
    const found = card.getByTestId('dock-mini').locator('span').filter({hasText: any}).last();
    await found.filter({hasText: want}).waitFor({timeout: 20_000});
    // The cards slide and grow into place, so the check waits for where the line ends up.
    for (let i = 0; ; i++) {
      const [b, all] = [await found.boundingBox(), await dock.boundingBox()];
      if (b && b.y > all.y && b.y + b.height <= all.y + all.height) return found;
      if (i === 40) throw new Error(`the line ${want} is not in the picture`);
      await d.sleep(200);
    }
  };
  const test = () => line(watcher, /two at 5/, /two at 5/);     // the test's own last line, with its tick or cross
  /** Close on one line of a miniature, which ends up at the left, with a ring around it. Resolves to the way back out. */
  const closeOn = async (found, ms, scale = 3.4) => {
    const b = await found.boundingBox(), {width, height} = await page.evaluate(() => ({width: innerWidth, height: innerHeight}));
    const from = (at, to) => (scale * at - to) / (scale - 1);   // the point that stays put when `at` moves to `to`
    const out = await moveIn(page, {x: Math.min(width, from(b.x, width * 0.12)), y: Math.min(height, Math.max(0, from(b.y, height * 0.35)))}, {scale, ms: 800});
    await d.sleep(900);
    await spotlight(page, found, {ms, pad: 3});
    return out;
  };

  const box = await bar.boundingBox();
  await bar.click();
  await d.sleep(400);
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const wide = await moveIn(page, {x: box.x, y: box.y + box.height}, {scale: 2.1, ms: 2900, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await d.sleep(300);
  await start(PROGRAMS[0], 90, wide);
  await typeSlow(page, 'ls\n', {delay: 260});                   // the server has the keyboard now: that is the problem
  if (await page.locator('.execution-block').filter({hasText: 'total.mjs'}).count()) throw new Error('ls was not swallowed by the server');
  d.mark('taken');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(3700);                                          // the keys are pressed as they are named
  await toDock(1);
  await showDock(page);
  d.mark('docked');
  const near = await closeOn(await line(server, /orders API/, /orders API/), 2400, 4.6);
  await n2;
  await near();

  const n3 = say(d, 'n3', {wait: false});
  await start(PROGRAMS[1], 30);
  await toDock(2);
  await line(watcher, /pass \d/, /pass 1/);
  d.mark('two');
  const off = await closeOn(await test(), 2400);
  await n3;
  await off();

  const n4 = say(d, 'n4', {wait: false});
  await bar.click();
  await runCommand(page, 'curl -s localhost:3000/orders', {delay: 40});
  const logged = await line(server, /GET/, /GET \/orders 200/);
  d.mark('request');
  const away = await closeOn(logged, 2400, 4.6);
  await n4;
  await away();

  const n5 = say(d, 'n5', {wait: false});
  await runCommand(page, "sed -i 's/\\*/+/' total.mjs", {delay: 60});
  await line(watcher, /fail \d/, /fail 1/);
  d.mark('red');
  const back = await closeOn(await test(), 2600);
  await n5;
  await back();

  const n6 = say(d, 'n6', {wait: false});
  const card = await watcher.boundingBox();
  await glide(page, card.x + card.width * 0.5, card.y + 14);
  await page.mouse.down(); await page.mouse.up();                // at once: a pointer that rests there opens the card's details
  const big = page.locator(sel.activePty).filter({hasText: /7 == 10/}).last();
  await big.waitFor({timeout: 15_000}).catch(() => { throw new Error('the opened terminal does not say 7 == 10'); });
  d.mark('opened');
  const b = await big.boundingBox();
  const whole = await moveIn(page, {x: b.x, y: b.y + b.height / 2}, {scale: 1.5, ms: 900});
  await n6;
  await whole();

  const n7 = say(d, 'n7', {wait: false});
  await page.keyboard.press('Control+Shift+D');
  await bar.click();
  await runCommand(page, "sed -i 's/+/*/' total.mjs", {delay: 60});
  await line(watcher, /fail \d/, /fail 0/);
  d.mark('green');
  const last = await closeOn(await test(), 2600);
  await n7;
  const n8 = say(d, 'n8', {wait: false});
  await last(1400);
  await glide(page, 520, 300);
  await stackSh(': > /dev/tcp/127.0.0.1/3000');                 // the server is still there as the voice says so
  if (await cards.filter({hasText: 'running'}).count() !== 2) throw new Error('the dock does not show two running programs');
  await n8;
  d.mark('end');
};
