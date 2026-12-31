// A curl line that fails becomes a request in a panel, where one field is fixed and sent again.
// The shop API is a small server in the stack. The take stops if anything is sent before Send is
// pressed, or if the answers are not 422 and then 201.
import {installCursor, openApp, clickOn, focusPty, moveIn, spotlight, say, sel, typeSlow} from '../../lib/beagle.mjs';
import {fill, shell, waitShown} from '../../lib/beats.mjs';
import {stackSh, stackSpawn} from '../../lib/stack.mjs';

const SERVER = `import http from 'node:http';
import fs from 'node:fs';
const items = [{id: 1, name: 'lamp', stock: 12}, {id: 2, name: 'desk', stock: 5}];
http.createServer((q, r) => {
  let b = '';
  q.on('data', (c) => { b += c; });
  q.on('end', () => {
    fs.appendFileSync('/tmp/shop.log', q.method + '\\n');
    const say = (code, v) => { r.writeHead(code, {'content-type': 'application/json'}); r.end(JSON.stringify(v) + '\\n'); };
    if (q.method !== 'POST') return say(200, {items});
    const v = JSON.parse(b);
    if (typeof v.stock !== 'number') return say(422, {error: 'stock must be a number', got: v.stock});
    const item = {id: items.length + 1, ...v};
    items.push(item);
    say(201, item);
  });
}).listen(3000, '127.0.0.1');
`;
const CURL = `curl -X POST http://localhost:3000/api/items --json '{"name": "chair", "stock": "4"}'`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`rm -f /tmp/shop.log; cat > ~/shop.mjs <<'EOS'\n${SERVER}EOS`);
  const server = stackSpawn('exec node ~/shop.mjs');
  try {
    await shell(page);
    const requests = async () => (await stackSh('wc -l < /tmp/shop.log')).trim();
    const panel = page.locator('.widget-panel [data-testid="http-widget"]:visible').last();
    const part = (t) => panel.getByTestId(t);
    const closeUpPanel = async (scale = 1.6) => {   // the panel's left edge goes to the window's, where the body and the answer are
      const box = await panel.boundingBox();
      return moveIn(page, {x: (box.x * scale - 16) / (scale - 1), y: box.y}, {scale, ms: 900});
    };

    await focusPty(page);
    await typeSlow(page, CURL, {delay: 0});   // on the screen from the first word; sent in the picture
    const screen = await page.locator(sel.activePty).last().boundingBox();
    d.mark('go');
    const out = await moveIn(page, {x: screen.x, y: screen.y}, {ms: 2600, scale: 1.4});
    const n1 = say(d, 'n1', {wait: false});
    await d.sleep(900);
    await page.keyboard.press('Enter');
    await waitShown(page, /stock must be a number/);
    d.mark('refused');
    await n1;
    await out();
    const n2 = say(d, 'n2', {wait: false});
    await page.keyboard.press('ArrowUp');
    await d.sleep(600);
    await page.keyboard.press('Home');
    await page.keyboard.type('bctl http ', {delay: 90});
    await d.sleep(900);
    d.mark('prefixed');
    await n2;
    const n3 = say(d, 'n3', {wait: false});
    await page.keyboard.press('Enter');
    await panel.waitFor({timeout: 15_000});
    await part('http-tab-body').click();
    d.mark('panel');
    await n3;
    if (await requests() !== '1') throw new Error('something was sent before Send was pressed');
    const n4 = say(d, 'n4', {wait: false});
    await clickOn(page, part('http-send'));
    await part('http-status').filter({hasText: '422'}).waitFor({timeout: 15_000});
    d.mark('422');
    await spotlight(page, part('http-status'), {ms: 2200});
    const fromError = await closeUpPanel();
    await n4;
    const n5 = say(d, 'n5', {wait: false});
    await d.sleep(500);
    await part('http-body').focus();
    for (const key of ['End', 'ArrowLeft', 'Backspace', 'ArrowLeft', 'Backspace']) { await page.keyboard.press(key); await d.sleep(650); }
    if (await part('http-body').inputValue() !== '{"name": "chair", "stock": 4}') throw new Error('the two quotes are not what was deleted');
    d.mark('fixed');
    await n5;
    await fromError();
    const n6 = say(d, 'n6', {wait: false});
    await clickOn(page, part('http-send'));
    await part('http-status').filter({hasText: '201'}).waitFor({timeout: 15_000});
    d.mark('201');
    await spotlight(page, part('http-status'), {ms: 2200});
    const fromCreated = await closeUpPanel();
    await n6;
    await fromCreated();
    const n7 = say(d, 'n7', {wait: false});
    await clickOn(page, part('http-collections'));
    await fill(page, part('http-save-name'), 'add an item');
    await fill(page, part('http-save-collection'), 'shop');
    await clickOn(page, part('http-save'));
    await panel.getByRole('button', {name: 'add an item'}).waitFor({timeout: 10_000});
    d.mark('saved');
    await n7;
    await say(d, 'n8');
    await say(d, 'n9');
    d.mark('end');
  } finally {
    server.kill();
    await stackSh('pkill -x -f "node /home/demo/shop.mjs" || true');
  }
};
