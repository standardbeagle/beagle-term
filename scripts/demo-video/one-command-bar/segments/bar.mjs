// A small orders API runs in its own block, so the command bar under it is free to send it requests. One fails, the
// API's own log above says why, one command fixes it, and the build runs beside it all.
// The take stops if the API loses its process, a request answers something else, or the log does not name the file.
import {clickOn, installCursor, openApp, runCommand, moveIn, spotlight, sel, say} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';
import {waitStepAbove} from '../../lib/build-steps.mjs';

const SERVER = `const http = require('http'), fs = require('fs');
http.createServer((req, res) => {
  try {
    const orders = fs.readFileSync('orders.json', 'utf8');
    console.log(req.method + ' ' + req.url + '  200');
    res.end(orders);
  } catch (e) {
    console.log(req.method + ' ' + req.url + '  500  ' + e.message);
    res.writeHead(500); res.end('500 Internal Server Error\\n');
  }
}).listen(3000, '127.0.0.1', () => console.log('orders API on http://localhost:3000'));
`;

export default async (d) => {
  const {page} = d;
  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`cd ~/beagle-demo && rm -f orders.json && echo ${Buffer.from(SERVER).toString('base64')} | base64 -d > server.js`);
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  const pid = async () => (await stackSh("pgrep -xf '[^ ]*node server.js'")).trim();
  const block = (text) => page.locator(sel.block).filter({hasText: text});
  const api = block('orders API on').first();
  // The pointer rests right of the words in the bar, not on them.
  const focus = async () => { const b = await page.locator(sel.textarea).boundingBox(); await page.locator(sel.textarea).click({position: {x: b.width * 0.66, y: b.height / 2}}); };
  const run = async (command, opts) => { await focus(); await runCommand(page, command, {...opts, focus: false}); };
  const curl = 'curl -s localhost:3000/orders';

  const bar = await page.locator(sel.textarea).boundingBox();
  await focus();
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  // From the whole window slowly down to the bar; the typing comes with the words.
  const out = await moveIn(page, {x: bar.x, y: bar.y + bar.height}, {scale: 2.1, ms: 3200, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await d.sleep(3300);
  await runCommand(page, 'node server.js', {wait: 'started', focus: false, delay: 70});
  await out();                                                 // a terminal outside the picture draws no text
  await api.waitFor({timeout: 15_000});
  const server = await pid();
  d.mark('server');
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await spotlight(page, api, {ms: 2600});
  await d.sleep(3300);
  await focus();
  await spotlight(page, page.locator(sel.textarea), {ms: 3000});
  d.mark('free');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await d.sleep(500);
  await run(curl, {delay: 32, jitter: 8});
  await page.locator(sel.block).last().filter({hasText: '500 Internal Server Error'}).waitFor({timeout: 10_000});
  d.mark('failed');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await api.filter({hasText: /GET \/orders {2}500 {2}ENOENT.*orders\.json/}).waitFor({timeout: 10_000});
  await spotlight(page, api, {ms: 3600});
  const box = await api.boundingBox();                          // the log line is the whole point: bring it close
  const back = await moveIn(page, {x: box.x, y: box.y}, {scale: 1.5, ms: 1100});
  d.mark('why');
  await n4;
  await back();

  const n5 = say(d, 'n5', {wait: false});
  await run(`echo '[{"id": 1042, "total": 59.90}]' > orders.json`, {delay: 30, jitter: 8});
  d.mark('written');
  await n5;
  const n5b = say(d, 'n5b', {wait: false});
  await run(curl, {delay: 18, jitter: 6});
  await page.locator(sel.block).last().filter({hasText: '1042'}).waitFor({timeout: 10_000});
  await api.filter({hasText: /GET \/orders {2}200/}).waitFor({timeout: 10_000});
  d.mark('fixed');
  const good = await api.boundingBox();                         // as close as the failure was: the 200 and the order together
  const wide = await moveIn(page, {x: good.x, y: good.y}, {scale: 1.5, ms: 900});
  await n5b;
  await wide();

  const n6 = say(d, 'n6', {wait: false});
  await d.sleep(300);
  await run('npm run build', {wait: 'started', delay: 45});
  await waitStepAbove(page, 3, 20_000);
  await run(curl, {delay: 14, jitter: 4});
  const answer = page.locator(sel.block).last().filter({hasText: '1042'});
  await answer.waitFor({timeout: 10_000});
  if (await pid() !== server) throw new Error('the API is another process');
  d.mark('both');
  await spotlight(page, answer, {ms: 2200});
  await n6;
  // Only what runs, by the console's own menu: the server and the build together, with the server's three requests.
  const n7 = say(d, 'n7', {wait: false});
  await clickOn(page, page.getByTestId('console-more').first());
  const only = page.getByTestId('console-filter');
  await clickOn(page, only, {position: {x: (await only.boundingBox()).width - 8, y: 14}});
  await clickOn(page, api);                                     // the block in use shows more of its lines
  for (const line of [/500 {2}ENOENT/, /\/orders {2}200/]) await api.filter({hasText: line}).waitFor({timeout: 5_000});
  await api.filter({hasText: /500[\s\S]*200[\s\S]*200/}).waitFor({timeout: 5_000});
  const shown = await page.locator(sel.block).filter({visible: true}).count();
  if (shown !== 2) throw new Error(`${shown} blocks are shown, not the server and the build`);
  const top = await api.boundingBox(), head = await page.getByTestId('console-header').first().boundingBox();
  if (top.y < head.y + head.height - 1) throw new Error('the server block is scrolled out of view');
  d.mark('live');
  await n7;
  d.mark('end');
};
