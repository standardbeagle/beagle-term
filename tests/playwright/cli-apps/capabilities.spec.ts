// e2e: linux
import { quarterPicture } from './picture';
import { expect, knownGap, test, type Terminal } from './terminal';

/** What the programs of this suite ask a terminal before they decide what to draw. No program needed. */
async function ask(terminal: Terminal, query: string): Promise<void> {
  // Without echo, so that the replies are not on the screen as text. The program never reads them: the test does.
  await terminal.run(`stty raw -echo; printf '${query}'; printf 'asked'; sleep 3; stty sane`);
  await terminal.shows('asked');
}

const answers = (terminal: Terminal, reply: RegExp, timeout = 10_000) =>
  expect.poll(() => terminal.sent, { timeout, message: `no reply like ${reply}` }).toMatch(reply);

const ANSWERED = [
  { what: 'DA1 says sixel (4)', query: '\\033[c', reply: /\x1b\[\?\d+(;\d+)*;4(;\d+)*c/ },
  { what: 'XTVERSION says BeagleTerm', query: '\\033[>q', reply: /\x1bP>\|BeagleTerm [\d.]+\x1b\\/ },
  { what: 'the cell size in pixels', query: '\\033[16t', reply: /\x1b\[6;\d+;\d+t/ },
  { what: 'the text area in pixels', query: '\\033[14t', reply: /\x1b\[4;\d+;\d+t/ },
  { what: 'sixel colour registers (XTSMGRAPHICS)', query: '\\033[?1;1;0S', reply: /\x1b\[\?1;0;\d+S/ },
  { what: 'synchronized output (mode 2026)', query: '\\033[?2026$p', reply: /\x1b\[\?2026;[12]\$y/ },
  { what: 'the background colour (OSC 11)', query: '\\033]11;?\\033\\\\', reply: /\x1b\]11;rgb:[0-9a-f/]+/ },
  { what: 'dark or light (996)', query: '\\033[?996n', reply: /\x1b\[\?997;[12]n/ },
];

for (const { what, query, reply } of ANSWERED) {
  test(`answers: ${what}`, async ({ terminal }) => {
    await ask(terminal, query);
    await answers(terminal, reply);
  });
}

test('answers: kitty graphics', async ({ terminal }) => {
  await ask(terminal, '\\033_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\\033\\\\');
  await knownGap('kitty graphics', () => answers(terminal, /\x1b_Gi=31;OK/, 3_000));
});

test('answers: kitty keyboard flags', async ({ terminal }) => {
  await ask(terminal, '\\033[?u');
  await knownGap('kitty keyboard input', () => answers(terminal, /\x1b\[\?\d+u/, 3_000));
});

test('answers: terminfo by name (XTGETTCAP)', async ({ terminal }) => {
  await ask(terminal, '\\033P+q544e\\033\\\\');
  await knownGap('XTGETTCAP', () => answers(terminal, /\x1bP[01]\+r/, 3_000));
});

/**
 * iTerm2 images as programs really send them. The size is optional in the protocol; xterm.js's image addon wants it, and
 * wants it right.
 */
const png = quarterPicture();
const base64 = png.toString('base64');
const SENT = [
  { what: 'with its size', size: `size=${png.length};`, gap: null },
  { what: 'without a size (as chafa does)', size: '', gap: 'iTerm2 images without a size' },
  { what: 'with the size of its base64 text (as ranger does)', size: `size=${base64.length};`, gap: 'iTerm2 images with a wrong size' },
];
for (const { what, size, gap } of SENT) {
  test(`shows: an iTerm2 image ${what}`, async ({ terminal }) => {
    terminal.file('image.txt', `\x1b]1337;File=inline=1;${size}width=40;height=15:${base64}\x07\n`);
    await terminal.run('cat image.txt');
    await terminal.ends();
    if (gap) await knownGap(gap, () => terminal.showsPicture('image', 5_000));
    else await terminal.showsPicture('image');
  });
}

test('keeps over a reattach: coloured blanks at the end of a row', async ({ terminal }) => {
  // As status bars and block pictures are drawn: blanks with a background colour, and nothing after them.
  const blanks = (rgb: string) => `\x1b[48;2;${rgb}m${' '.repeat(10)}`;
  const half = (left: string, right: string) => `${blanks(left)}${blanks(right)}\x1b[0m\n`.repeat(4);
  terminal.file('blanks.txt', half('255;0;0', '0;255;0') + half('0;0;255', '255;255;0'));
  await terminal.run('cat blanks.txt');
  await terminal.ends();
  await terminal.showsPicture('cells');
  await terminal.reattach();
  await terminal.shows('ended-0');
  await knownGap('a reattach loses the background colour of blanks at the end of a row', () => terminal.showsPicture('cells', 5_000));
});
