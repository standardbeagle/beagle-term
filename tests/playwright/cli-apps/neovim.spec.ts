// e2e: linux
import { expect, knownGap, test } from './terminal';
import { needs, pluginDir } from './programs';
import { KITTY_GRAPHICS, SIXEL } from './protocols';

test('Neovim: colours, and the screen again after a reattach', async ({ terminal }) => {
  needs('nvim');
  terminal.file('notes.txt', 'first line\nsecond line\n');
  terminal.file('init.lua', "vim.api.nvim_set_hl(0, 'Normal', { fg = '#ffffff', bg = '#0000ff' })\n");
  await terminal.run('nvim --clean -u init.lua notes.txt');
  await terminal.shows('second line');
  await terminal.wrote('48;2;0;0;255', 'a 24-bit colour, which it uses only when the terminal has them');
  await terminal.reattach();
  await terminal.shows('second line');
  await terminal.press('Escape', ':q', 'Enter');
  await terminal.ends();
});

test('Neovim: Ctrl+I and Tab are two keys', async ({ terminal }) => {
  needs('nvim');
  terminal.file('init.lua', [
    "vim.keymap.set('n', '<C-i>', function() vim.api.nvim_buf_set_lines(0, 0, -1, false, { 'key: ctrl-i' }) end)",
    "vim.keymap.set('n', '<Tab>', function() vim.api.nvim_buf_set_lines(0, 0, -1, false, { 'key: tab' }) end)",
    "vim.api.nvim_buf_set_lines(0, 0, -1, false, { 'ready' })",
    '',
  ].join('\n'));
  await terminal.run('nvim --clean -u init.lua');
  await terminal.shows('ready');
  await terminal.press('Tab');
  await terminal.shows('key: tab');
  await terminal.wrote('\x1b[?u', 'its question whether kitty keyboard input works');
  const sent = terminal.sent.length;
  await terminal.press('Control+i');
  await expect.poll(() => terminal.sent.length, { message: 'Ctrl+I never reached the program' }).toBeGreaterThan(sent);
  await knownGap('kitty keyboard input', () => terminal.shows('key: ctrl-i', 5_000));
});

test('image.nvim, sixel: the picture shows, also after a reattach', async ({ terminal }) => {
  needs('nvim', 'image.nvim', 'magick:media');
  const picture = terminal.picture();
  terminal.file('init.lua', [
    `vim.opt.rtp:prepend('${pluginDir('image.nvim')}')`,
    "require('image').setup({ backend = 'sixel', processor = 'magick_cli', integrations = {} })",
    '',
  ].join('\n'));
  await terminal.run(`nvim --clean -u init.lua '${picture}'`);
  await terminal.wrote(SIXEL, 'a sixel image');
  await terminal.showsPicture('image');
  await terminal.reattach();
  await terminal.showsPicture('image');
});

test('snacks.nvim, kitty graphics (all it has)', async ({ terminal }) => {
  needs('nvim', 'snacks.nvim', 'magick:media');
  const picture = terminal.picture();
  // `force`: without it the plugin sees that this is none of the terminals it knows, and draws nothing.
  terminal.file('init.lua', [
    `vim.opt.rtp:prepend('${pluginDir('snacks.nvim')}')`,
    "require('snacks').setup({ image = { enabled = true, force = true } })",
    '',
  ].join('\n'));
  await terminal.run(`nvim --clean -u init.lua '${picture}'`);
  await terminal.wrote(KITTY_GRAPHICS, 'a kitty image');
  await knownGap('kitty graphics', () => terminal.showsPicture('image', 5_000));
});
