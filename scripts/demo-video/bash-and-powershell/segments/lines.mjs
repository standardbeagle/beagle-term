// Which logs are the big ones? One pipeline answers it, with bash and PowerShell taking turns: ls and grep hand their
// rows on as files, so PowerShell's filter reads their size as a number, and its sort puts the largest first.
// The take stops if a row count, a file name or the order is not the one the voice gives.
import {installCursor, openApp, moveIn, runCommand, spotlight, sel, say} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const FILES = {'access.log': 3_800_000, 'api.log': 620_000, 'backup.sql': 48_200_000, 'cron.log': 9_100,
  'debug.log': 12_600_000, 'error.log': 87_000, 'mail.log': 240_000, 'worker.log': 1_500_000};
const BASH = 'ls -la | grep log';
const FILTER = `${BASH} | Where-Object { $_.SizeBytes -gt 1mb }`;
const SORTED = `${FILTER} | Sort-Object SizeBytes -Descending`;

export default async (d) => {
  const {page} = d;
  const bar = page.locator(sel.textarea);
  const last = page.locator(sel.block).last();
  const strip = last.getByTestId('pipeline-xray');
  const focus = async () => { const b = await bar.boundingBox(); await bar.click({position: {x: b.width * 0.66, y: b.height / 2}}); };
  const run = async (line, delay) => { await focus(); await runCommand(page, line, {delay, jitter: 6, focus: false}); };
  /** The last result names exactly these files, in this order. */
  const files = async (...want) => {
    await last.locator('.row[data-tree-row]').first().waitFor({timeout: 15_000});
    const seen = (await last.locator('.row[data-tree-row] .fname').allInnerTexts()).map((t) => t.trim());
    if (seen.join() !== want.join()) throw new Error(`the result lists ${seen}, not ${want}`);
  };
  const counts = async (...want) => {
    const seen = (await strip.locator('.xray-count').allInnerTexts()).map(Number);
    if (seen.join() !== want.join()) throw new Error(`the strip counts ${seen}, not ${want}`);
  };
  /** Close on the last result: the command, its strip and the file names stay in the picture. */
  const close = async (scale, ms) => { const b = await last.boundingBox(); return moveIn(page, {x: b.x, y: b.y}, {scale, ms}); };

  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await stackSh(`mkdir -p ~/beagle-demo/logs && cd ~/beagle-demo/logs${Object.entries(FILES).map(([f, n]) => ` && head -c ${n} /dev/zero > ${f}`).join('')}`);
  await runCommand(page, 'cd ~/beagle-demo/logs', {delay: 0, jitter: 0});

  await runCommand(page, 'ls -la', {delay: 0, jitter: 0});
  await last.filter({hasText: 'backup.sql'}).waitFor({timeout: 15_000});
  await focus();
  await d.sleep(600);
  const list = await last.boundingBox();
  d.mark('go');
  // The question is in the picture from the first frame: names on the left, sizes on the right, and the eye goes down them.
  const n1 = say(d, 'n1', {wait: false});
  const wide = await moveIn(page, {x: list.x, y: list.y}, {scale: 1.55, ms: 2900, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await d.sleep(5200);
  await wide(1200);
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(1800);
  await run(BASH, 60);
  await files(...Object.keys(FILES).filter((f) => f.endsWith('.log')));
  d.mark('grepped');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await run(FILTER, 42);
  await files('access.log', 'debug.log', 'worker.log');
  d.mark('filtered');
  const out = await close(1.35, 900);
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await counts(11, 7, 3);
  await d.sleep(2200);
  await spotlight(page, strip.getByTestId('xray-stage').last(), {ms: 2600});
  await d.sleep(3200);
  // The sizes it compared, beside the names.
  await spotlight(page, last.locator('.row[data-tree-row]').first(), {ms: 2600});
  d.mark('strip');
  await n4;
  await out();

  const n5 = say(d, 'n5', {wait: false});
  await run(SORTED, 30);
  await files('debug.log', 'access.log', 'worker.log');
  await counts(11, 7, 3, 3);
  d.mark('sorted');
  const back = await close(1.35, 900);
  await d.sleep(950);
  await spotlight(page, last.locator('.row[data-tree-row]').first(), {ms: 2800});
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await back(1800);
  await n6;
  d.mark('end');
};
