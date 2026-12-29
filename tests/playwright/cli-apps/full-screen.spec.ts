// e2e: linux
import { execFileSync } from 'node:child_process';
import { expect, test } from './terminal';
import { needs } from './programs';
import { SIXEL } from './protocols';

test('btop: draws its boxes, again after a reattach, and leaves', async ({ terminal }) => {
  needs('btop');
  await terminal.run('btop --force-utf');
  await terminal.shows('cpu');
  await terminal.shows('Pid:');
  await terminal.reattach();
  await terminal.shows('Pid:');
  await terminal.press('q');
  await terminal.ends();
});

test('lazygit: shows a repository, takes keys, and leaves', async ({ terminal }) => {
  needs('lazygit');
  terminal.file('changed.txt', 'one\n');
  terminal.config('lazygit/config.yml', 'disableStartupPopups: true\nupdate:\n  method: never\n');
  await terminal.run([
    'export GIT_CONFIG_GLOBAL=/dev/null GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@example.invalid',
    'export GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@example.invalid',
    'git init -q -b main . && git add changed.txt && git commit -qm "first commit" && echo two >> changed.txt && lazygit',
  ].join('\n'));
  await terminal.shows('changed.txt');
  await terminal.shows('first commit');
  await terminal.press('2'); // the files panel, whose diff has the new line
  await terminal.shows(/^.*│\+?two /m); // with or without a +, which lazygit's pager decides
  await terminal.reattach();
  await terminal.shows('first commit');
  await terminal.press('q');
  await terminal.ends();
});

test('fzf: the preview follows what is typed', async ({ terminal }) => {
  needs('fzf');
  await terminal.run(`printf 'alpha\\nbeta\\n' | fzf --preview 'echo preview-of-{}' > chosen && echo "chose-$(cat chosen)"`);
  await terminal.shows('preview-of-alpha');
  await terminal.press('bet');
  await terminal.shows('preview-of-beta');
  await terminal.press('Enter');
  await terminal.shows('chose-beta');
  await terminal.ends();
});

test('fzf, a sixel preview: the picture shows, also after a reattach', async ({ terminal }) => {
  needs('fzf', 'chafa');
  terminal.picture();
  await terminal.run(`echo picture.png | fzf --preview 'chafa -f sixel -s 40x15 {}'`);
  await terminal.wrote(SIXEL, 'a sixel image');
  await terminal.showsPicture('image');
  await terminal.reattach();
  await terminal.showsPicture('image');
  await terminal.press('Escape');
  await terminal.ends(130);
});

// The script leaves the choice to chafa, which asks the terminal nothing inside a preview and so draws with characters.
test('fzf with its own preview script: the picture shows in coloured cells', async ({ terminal }) => {
  needs('fzf', 'chafa', 'file:media');
  // The script asks `stty size`. The stty of uutils (Ubuntu 25.10 and later) writes the settings back as well, for which
  // the system stops it: fzf runs previews in the background. So in every terminal; GNU's only reads.
  test.skip(execFileSync('stty', ['--version'], { encoding: 'utf8' }).includes('uutils'),
    'fzf-preview.sh hangs in every terminal with the stty of uutils coreutils, which this machine has');
  terminal.picture();
  await terminal.run(`echo picture.png | fzf --preview 'fzf-preview.sh {}'`);
  await terminal.showsPicture('cells');
  await terminal.press('Escape');
  await terminal.ends(130);
});

test('ncspot: the library shows', async ({ terminal }) => {
  needs('ncspot');
  const home = process.env.BEAGLE_CLI_APPS_NCSPOT_HOME;
  test.skip(!home, 'ncspot needs a Spotify Premium account: name a home folder it is signed in from in BEAGLE_CLI_APPS_NCSPOT_HOME');
  await terminal.run(`HOME='${home}' ncspot`);
  await terminal.shows(/Library/i);
  expect(terminal.written, 'a full-screen program').toContain('\x1b[?1049h');
});
