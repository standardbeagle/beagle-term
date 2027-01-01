// Release notes are written in vim beside the git log they come from, then htop watches the machine while a build runs
// in the console beside it. Both open with Ctrl+Enter, and the command bar stays in use.
// The take stops if the log can't be read beside vim, the saved line is not in the file, htop's screen does not fit its
// pane, or the build does not lead htop's list with most of a core.
import {clickOn, glide, installCursor, keycap, moveIn, openApp, runCommand, spotlight, typeSlow, waitAnyPty, focusPty, sel, say} from '../../lib/beagle.mjs';
import {stackSh} from '../../lib/stack.mjs';

const SUBJECT = 'Retry failed payments twice';
const NOTE = 'Failed payments are now retried twice';
// A build with real work in it, so htop has something to show: it packs 1 MB at a time on one core.
const BUILD = `import {readFileSync} from 'node:fs'; import {brotliCompressSync} from 'node:zlib';
process.title = 'build.mjs';
const all = readFileSync(process.execPath), mb = 1 << 20, parts = 60;
for (let i = 0; i < parts; i++) {
  const packed = brotliCompressSync(all.subarray(i * mb, (i + 1) * mb));
  console.log('[' + String(i + 1).padStart(2) + '/' + parts + '] packed 1.0 MB to ' + (packed.length / mb).toFixed(2) + ' MB');
}
`;

export default async (d) => {
  const {page} = d;
  const bar = page.locator(sel.textarea);
  const panes = page.getByTestId('layout-pane');
  const type = async (text, ms) => { for (const c of text) { await page.keyboard.type(c); await d.sleep(ms); } };
  /** The key alone puts the keyboard back in the command bar, without a click. */
  const toBar = async () => {
    await keycap(page, 'Alt + ←', {ms: 1500});
    await page.keyboard.press('Alt+ArrowLeft');
    await page.waitForFunction((s) => document.activeElement?.matches(s), sel.textarea, {timeout: 10_000})
      .catch(() => { throw new Error('the keyboard is not in the command bar'); });
  };
  const beside = async () => { await keycap(page, 'Ctrl + Enter', {ms: 1500}); await page.keyboard.press('Control+Enter'); };
  /** The border goes to the middle: a pane on either side that can be read. */
  const share = async (part) => {
    const handle = await page.getByTestId('split-handle').first().boundingBox();
    const area = await page.getByTestId('split-panes').boundingBox();
    const y = handle.y + handle.height / 2, to = area.x + area.width * part;
    await glide(page, handle.x + handle.width / 2, y);
    await page.mouse.down();
    await glide(page, to, y, {steps: 36});
    await page.mouse.up();
    await d.sleep(400);
    for (const side of [panes.first(), panes.last()]) {
      if (await side.getAttribute('data-pane-mode') !== 'live') throw new Error('one side is still a strip');
    }
  };
  /** The place of one line of text, for the ring: a line of output, or a row of a program's screen. */
  const lineOf = (pane, text) => ({boundingBox: () => pane.evaluate((el, text) => {
    const xterm = el.querySelector('.xterm'), t = xterm?.__beagleXterm;
    if (t) {
      const b = t.buffer.active, screen = xterm.querySelector('.xterm-screen').getBoundingClientRect(), h = screen.height / t.rows;
      for (let i = 0; i < t.rows; i++) {
        if (new RegExp(text).test(b.getLine(b.viewportY + i)?.translateToString(true) ?? '')) return {x: screen.x, y: screen.y + i * h, width: screen.width, height: h};
      }
    }
    const walk = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    for (let n = walk.nextNode(); n; n = walk.nextNode()) {
      const at = n.data.indexOf(text); if (at < 0) continue;
      const range = document.createRange(); range.setStart(n, at); range.setEnd(n, at + text.length);
      const b = range.getBoundingClientRect(); if (b.width) return {x: b.x, y: b.y, width: b.width, height: b.height};
    }
    throw new Error(`no line says ${text}`);
  }, text)});
  /** The pointer off the words, in the empty part of the program's pane. */
  const aside = async () => { const b = await panes.last().boundingBox(); await glide(page, b.x + b.width * 0.7, b.y + b.height * 0.6); };

  await installCursor(page);
  await openApp(page, d.env.UPSTREAM_URL + '?auto-session');
  await runCommand(page, 'cd ~/beagle-demo', {delay: 0, jitter: 0});
  await stackSh(`cd ~/beagle-demo && cat > build.mjs <<'S'
${BUILD}S
sed -i 's#"./build.sh"#"node build.mjs"#' package.json
# Only the meters that are about this container, not its whole host.
printf 'header_layout=two_50_50\\ncolumn_meters_0=Memory\\ncolumn_meter_modes_0=1\\ncolumn_meters_1=Tasks Uptime\\ncolumn_meter_modes_1=2 2\\n' >> ~/.config/htop/htoprc
npm run > /dev/null
git add -A && git commit -qm 'Start the release notes' && echo 'export const attempts = 2;' > retry.js && git add retry.js && git commit -qm '${SUBJECT}'`);
  await runCommand(page, 'git log --oneline | head -n 4', {delay: 0, jitter: 0});
  const log = page.locator(sel.block).filter({hasText: SUBJECT}).first();
  await log.waitFor({timeout: 15_000});
  await bar.click();
  await d.sleep(500);

  const top = await log.boundingBox();
  d.mark('go');
  const n1 = say(d, 'n1', {wait: false});
  const wide = await moveIn(page, {x: top.x, y: top.y}, {scale: 2.1, ms: 2900, ease: 'cubic-bezier(.3,0,.8,.9)'});
  await d.sleep(2200);
  await wide(1100);
  await type('vim notes.md', 70);
  await n1;

  const n2 = say(d, 'n2', {wait: false});
  await d.sleep(2100);                                          // the keys are pressed as they are named
  await beside();
  await waitAnyPty(page, /Release notes/);
  d.mark('vim');
  await d.sleep(600);
  await share(0.46);
  await panes.first().filter({hasText: SUBJECT}).waitFor({timeout: 10_000});
  d.mark('both');
  await n2;

  const n3 = say(d, 'n3', {wait: false});
  await spotlight(page, lineOf(panes.first(), SUBJECT), {ms: 2600, pad: 4});
  await focusPty(page);
  await aside();
  await d.sleep(600);
  await typeSlow(page, `GA${NOTE}`, {delay: 55});
  await page.keyboard.press('Escape');
  await typeSlow(page, ':w\n', {delay: 110});
  await waitAnyPty(page, /written/);
  d.mark('written');
  await n3;

  const n4 = say(d, 'n4', {wait: false});
  await d.sleep(1300);
  await toBar();
  await runCommand(page, 'tail -n 1 notes.md', {delay: 55, focus: false});
  const saved = panes.first().locator('.execution-block').filter({hasText: NOTE});
  await saved.first().waitFor({timeout: 10_000});
  d.mark('saved');
  await spotlight(page, saved.first(), {ms: 2200});
  await n4;

  const n5 = say(d, 'n5', {wait: false});
  await focusPty(page);
  await aside();
  await typeSlow(page, ':q\n', {delay: 110});
  // A program that ended keeps its pane until it is closed, so its last output can still be read.
  await clickOn(page, panes.last().getByTestId('ended-tile-dismiss'));
  await page.getByTestId('split-panes').waitFor({state: 'hidden', timeout: 15_000});
  await n5;

  const n6 = say(d, 'n6', {wait: false});
  await bar.click();
  await type('htop', 110);
  await d.sleep(1800);
  await beside();
  await waitAnyPty(page, /Tasks:/);
  d.mark('htop');
  await d.sleep(400);
  await share(0.44);
  await aside();
  await n6;

  const n7 = say(d, 'n7', {wait: false});
  await toBar();
  await runCommand(page, 'npm run build', {wait: 'started', delay: 60, focus: false});
  await panes.first().filter({hasText: /packed 1\.0 MB/}).waitFor({timeout: 15_000});
  d.mark('build');
  // Running, and most of a core: the line the voice points at.
  await waitAnyPty(page, /^ *\d+ R +(?:[89]\d|1\d\d)\.\d.* build\.mjs/m, 12_000);
  await spotlight(page, lineOf(panes.last(), ' R .* build\\.mjs'), {ms: 2600, pad: 3});
  d.mark('leads');
  await n7;
  // A program that draws for another width than its pane wraps, and the meter no longer starts its line.
  await waitAnyPty(page, /^ +Mem\[/m, 2000);
  await say(d, 'n8');
  d.mark('end');
};
