// e2e: linux
import { knownGap, test } from './terminal';
import { needs } from './programs';
import { ITERM_IMAGE, KITTY_GRAPHICS, SIXEL } from './protocols';

type Viewer = {
  name: string; program: string; command: string; starts: string | RegExp; how: 'image' | 'cells';
  /** Why the picture is not whole again after a reattach, where that is so. */
  reattachGap?: string;
};

/** Programs that print a picture and end. */
const VIEWERS: Viewer[] = [
  { name: 'chafa, its own choice', program: 'chafa', command: 'chafa --size 40x15 picture.png', starts: SIXEL, how: 'image' },
  { name: 'chafa, block characters', program: 'chafa', command: 'chafa -f symbols --symbols block --size 40x15 picture.png', starts: '\x1b[', how: 'cells',
    reattachGap: 'a reattach loses the background colour of blanks at the end of a row' },
  { name: 'timg, its own choice', program: 'timg', command: 'timg -g 40x15 picture.png', starts: SIXEL, how: 'image' },
  { name: 'timg, iTerm2 images', program: 'timg', command: 'timg -pi -g 40x15 picture.png', starts: ITERM_IMAGE, how: 'image' },
  { name: 'viu, its own choice', program: 'viu', command: 'viu -w 40 picture.png', starts: SIXEL, how: 'image' },
  { name: 'viu, iTerm2 images', program: 'viu', command: 'viu --protocol iterm -w 40 picture.png', starts: ITERM_IMAGE, how: 'image' },
  { name: 'viu, block characters', program: 'viu', command: 'viu -b -w 40 picture.png', starts: '\x1b[', how: 'cells' },
];

for (const { name, program, command, starts, how, reattachGap } of VIEWERS) {
  test(`${name}: the picture shows, and is there again after a reattach`, async ({ terminal }) => {
    needs(program);
    terminal.picture();
    await terminal.run(`${command} && echo text-after`);
    await terminal.ends();
    await terminal.wrote(starts, 'the picture');
    await terminal.showsPicture(how);
    await terminal.shows('text-after');
    await terminal.reattach();
    await terminal.shows('text-after');
    if (reattachGap) await knownGap(reattachGap, () => terminal.showsPicture(how, 5_000));
    else await terminal.showsPicture(how);
  });
}

for (const { program, command } of [
  { program: 'chafa', command: 'chafa -f kitty --size 40x15 picture.png' },
  { program: 'timg', command: 'timg -pk -g 40x15 picture.png' },
]) {
  test(`${program}, kitty graphics`, async ({ terminal }) => {
    needs(program);
    terminal.picture();
    await terminal.run(command);
    await terminal.ends();
    await terminal.wrote(KITTY_GRAPHICS, 'a kitty image');
    await knownGap('kitty graphics', () => terminal.showsPicture('image', 5_000));
  });
}

test('chafa, iTerm2 images', async ({ terminal }) => {
  needs('chafa');
  terminal.picture();
  await terminal.run('chafa -f iterm --size 40x15 picture.png');
  await terminal.ends();
  await terminal.wrote(ITERM_IMAGE, 'an iTerm2 image');
  await knownGap('iTerm2 images as TIFF without a size, which is how chafa sends them', () => terminal.showsPicture('image', 5_000));
});

test('kitten icat', async ({ terminal }) => {
  needs('kitten');
  terminal.picture();
  await terminal.run('kitten icat --stdin=no picture.png');
  await terminal.wrote(KITTY_GRAPHICS, 'its question whether kitty graphics work');
  await terminal.shows(/ended-\d+/);
  await knownGap('kitty graphics', () => terminal.showsPicture('image', 5_000));
});
