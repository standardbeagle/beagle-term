// e2e: linux
import { expect, test } from '../cli-apps/terminal';
import { quarterPicture, quarterTiff } from '../cli-apps/picture';

/**
 * Pictures in a terminal, sent as real programs send them. The programs themselves run on demand (cli-apps); here a file
 * holds the same bytes.
 */
const png = quarterPicture().toString('base64');
const SENT = [
  { how: 'as the protocol asks', header: `inline=1;size=${quarterPicture().length}`, body: png },
  { how: 'as chafa does, a TIFF without a size', header: 'inline=1;width=40;height=15', body: quarterTiff().toString('base64') },
  { how: 'as ranger does, with the length of the text for a size', header: `inline=1;preserveAspectRatio=0;size=${png.length};width=320px`, body: png },
];

for (const { how, header, body } of SENT) {
  test(`an iTerm2 image, sent ${how}, shows, with the text behind it, also after a reattach`, async ({ terminal }) => {
    terminal.file('image', `\x1b]1337;File=${header}:${body}\x07`);
    await terminal.run('cat image; echo; echo text-after');
    await terminal.ends();
    await terminal.showsPicture('image');
    await terminal.shows('text-after');

    await terminal.reattach();
    await terminal.shows('text-after');
    await terminal.showsPicture('image');
  });
}

test('the command a terminal starts with finds the size in pixels at its first look', async ({ terminal }) => {
  // TIOCGWINSZ: rows, columns, width, height. It looks once, as timg does.
  await terminal.run(`perl -e 'ioctl(STDIN, 0x5413, my $size = "\\0" x 8) or die; printf "size-%d-%d-%d-%d;", unpack("S4", $size)'`, { atOnce: true });
  await terminal.ends();
  const [, rows, cols, width, height] = /size-(\d+)-(\d+)-(\d+)-(\d+);/.exec(terminal.written)!.map(Number);
  expect(width / cols, 'the width of a cell').toBeGreaterThan(4);
  expect(height / rows, 'the height of a cell').toBeGreaterThan(8);
});
