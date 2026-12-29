// e2e: linux
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';
import { expect, knownGap, test } from './terminal';
import { needs, PROGRAMS_DIR } from './programs';
import { KITTY_GRAPHICS, SIXEL } from './protocols';

const MPV = 'mpv --no-config --really-quiet --profile=sw-fast --image-display-duration=inf';

test('mpv in coloured cells (tct), also after a reattach', async ({ terminal }) => {
  needs('mpv:media');
  terminal.picture();
  await terminal.run(`${MPV} --vo=tct picture.png`);
  await terminal.showsPicture('cells');
  await terminal.reattach();
  await terminal.showsPicture('cells');
  await terminal.press('q');
  await terminal.ends();
});

test('mpv in sixel, also after a reattach', async ({ terminal }) => {
  needs('mpv:media');
  const outputs = execFileSync(join(PROGRAMS_DIR, 'bin', 'mpv'), ['--no-config', '--vo=help'], { encoding: 'utf8' });
  test.skip(!/^\s*sixel\s/m.test(outputs), 'this mpv was built without sixel output (conda-forge leaves it out)');
  terminal.picture();
  await terminal.run(`${MPV} --vo=sixel picture.png`);
  await terminal.wrote(SIXEL, 'a sixel image');
  await terminal.showsPicture('image');
  await terminal.reattach();
  await terminal.showsPicture('image');
});

test('mpv in kitty graphics', async ({ terminal }) => {
  needs('mpv:media');
  terminal.picture();
  await terminal.run(`${MPV} --vo=kitty picture.png`);
  await terminal.wrote(KITTY_GRAPHICS, 'a kitty image');
  await knownGap('kitty graphics', () => terminal.showsPicture('image', 5_000));
});

test('notcurses-info: finds 24-bit colour and sixel', async ({ terminal }) => {
  needs('notcurses-info:notcurses');
  await terminal.run('notcurses-info');
  await terminal.ends();
  await terminal.shows(/sixel/i);
  await terminal.shows(/rgb\+/);
  expect(terminal.sent, 'its question which terminal this is was answered').toContain('\x1bP>|BeagleTerm');
});

test('ncplayer (notcurses) in pixels, also after a reattach', async ({ terminal }) => {
  needs('ncplayer:notcurses');
  terminal.picture();
  await terminal.run('ncplayer -k -q -b pixel -s scale picture.png');
  await terminal.wrote(SIXEL, 'a sixel image');
  await terminal.showsPicture('image');
  await terminal.reattach();
  await terminal.showsPicture('image');
});
