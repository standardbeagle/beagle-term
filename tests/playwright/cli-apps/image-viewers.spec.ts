// e2e: linux
import { knownGap, test } from './terminal';
import { needs } from './programs';
import { ITERM_IMAGE, KITTY_GRAPHICS, SIXEL } from './protocols';

type Viewer = { name: string; program: string; command: string; starts: string | RegExp; how: 'image' | 'cells' };

/** Programs that print a picture and end. */
const VIEWERS: Viewer[] = [
  { name: 'chafa, its own choice', program: 'chafa', command: 'chafa --size 40x15 picture.png', starts: SIXEL, how: 'image' },
  { name: 'chafa, block characters', program: 'chafa', command: 'chafa -f symbols --symbols block --size 40x15 picture.png', starts: '\x1b[', how: 'cells' },
  { name: 'chafa, iTerm2 images', program: 'chafa', command: 'chafa -f iterm --size 40x15 picture.png', starts: ITERM_IMAGE, how: 'image' },
  { name: 'timg, its own choice', program: 'timg', command: 'timg -g 40x15 picture.png', starts: SIXEL, how: 'image' },
  { name: 'timg, iTerm2 images', program: 'timg', command: 'timg -pi -g 40x15 picture.png', starts: ITERM_IMAGE, how: 'image' },
  { name: 'viu, its own choice', program: 'viu', command: 'viu -w 40 picture.png', starts: SIXEL, how: 'image' },
  { name: 'viu, iTerm2 images', program: 'viu', command: 'viu --protocol iterm -w 40 picture.png', starts: ITERM_IMAGE, how: 'image' },
  { name: 'viu, block characters', program: 'viu', command: 'viu -b -w 40 picture.png', starts: '\x1b[', how: 'cells' },
];

for (const { name, program, command, starts, how } of VIEWERS) {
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
    await terminal.showsPicture(how);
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

// It looks up the terminal's size in pixels once, at once, and draws block characters when there is none.
test('timg as the command a terminal starts with', async ({ terminal }) => {
  needs('timg');
  terminal.picture();
  await terminal.run('timg -g 40x15 picture.png', { atOnce: true });
  await terminal.ends();
  await terminal.wrote(SIXEL, 'a sixel image');
  await terminal.showsPicture('image');
});

test('kitten icat', async ({ terminal }) => {
  needs('kitten');
  terminal.picture();
  await terminal.run('kitten icat --stdin=no picture.png');
  await terminal.wrote(KITTY_GRAPHICS, 'its question whether kitty graphics work');
  await terminal.shows(/ended-\d+/);
  await knownGap('kitty graphics', () => terminal.showsPicture('image', 5_000));
});
