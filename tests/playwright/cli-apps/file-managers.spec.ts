// e2e: linux
import { expect, knownGap, test } from './terminal';
import { needs } from './programs';
import { ITERM_IMAGE, SIXEL } from './protocols';

test('yazi: the preview shows the picture, also after a reattach, and leaves with the program', async ({ terminal }) => {
  needs('yazi', 'file:media');
  terminal.picture();
  await terminal.run('yazi');
  await terminal.shows('picture.png');
  expect(terminal.written, 'yazi asks which terminal this is').toContain('\x1b[>q');
  await terminal.wrote(SIXEL, 'a sixel image');
  await terminal.showsPicture('image');
  expect(terminal.sent, 'the answer it got').toContain('\x1bP>|BeagleTerm');

  await terminal.reattach();
  await terminal.showsPicture('image');

  await terminal.press('q');
  await terminal.ends();
  await expect(terminal.showsPicture('image', 1_000), 'the picture went with yazi').rejects.toThrow('no R');
});

// The released ranger has no sixel method (its development branch does); of what it has, iTerm2 images come nearest.
test('ranger, iTerm2 images', async ({ terminal }) => {
  needs('ranger', 'file:media');
  terminal.picture();
  terminal.config('ranger/rc.conf', 'set preview_images true\nset preview_images_method iterm2\n');
  await terminal.run('ranger');
  await terminal.shows('picture.png');
  await terminal.wrote(ITERM_IMAGE, 'an iTerm2 image');
  await knownGap('iTerm2 images with a wrong size, which is how ranger sends them', () => terminal.showsPicture('image', 5_000));
});
