# Terminal programs in BeagleTerm

Popular terminal programs, run for real in a BeagleTerm terminal: do they find out what the terminal can do, does the picture show, and is it still there after a reattach? The suite runs on demand only. No other config, script or workflow runs it.

## Running it

Linux, x86-64. In `tests/playwright`:

```bash
cli-apps/setup.sh              # installs the programs into cli-apps/.programs (about 3 GB); --list names them
CI=true pnpm test:cli-apps     # starts the app itself; leave CI out to use dev servers that are already up
pnpm test:cli-apps neovim      # one spec
```

- `setup.sh` needs `curl`, `tar`, `unzip`, `bzip2` and a network. It writes nothing outside its directory. `BEAGLE_CLI_APPS_DIR` puts that directory somewhere else, for the script and the tests; it must be empty or the script's own, without spaces in its path.
- A program that is not installed, or that `setup.sh` could not install, is **skipped** with the reason.
- A **known gap** is an expected failure (`knownGap` in `terminal.ts`). The program must run and must ask for the feature first; only the last check may fail. When BeagleTerm closes the gap the test reports "expected to fail, but passed": remove the `knownGap`, keep the check, and update the table.
- A failed test leaves `traffic.json` in `test-results/cli-apps/`: what the program wrote and what the terminal answered.
- ncspot needs a Spotify Premium account. To run its test, sign in once with `HOME=<folder> ncspot` and pass that folder as `BEAGLE_CLI_APPS_NCSPOT_HOME`.

## Results

With the versions `setup.sh` pins, on Linux, 2026-12-28.

| Program | How it decides what to draw | In BeagleTerm | After a reattach |
|---|---|---|---|
| yazi 26.9.1 | asks for name, attributes, kitty graphics, cell size | sixel, shows | shows |
| chafa 1.18.3 | environment, then asks for attributes | sixel, shows | shows |
| chafa `-f symbols` | told | coloured cells, shows | **gap**: loses colour (1) |
| chafa `-f iterm` | told | **gap** (2) | |
| timg 1.6.3 | cell size, name, then attributes | sixel, shows (4) | shows |
| timg `-pi` | told | iTerm2 image, shows | shows |
| viu 1.8.0 | asks for attributes; prefers sixel | sixel, shows | shows |
| viu `--protocol iterm`, `-b` | told | iTerm2 image, blocks: both show | shows |
| kitten icat 0.51.1 | asks for kitty graphics, has nothing else | **gap**: kitty graphics | |
| chafa, timg, mpv told to use kitty | told | **gap**: kitty graphics | |
| ranger 1.9.4, `iterm2` previews | `preview_images_method` | **gap** (3) | |
| fzf 0.77.0, text preview | | shows, follows typing | |
| fzf with a `chafa -f sixel` preview | told | sixel, shows | shows |
| fzf with its `fzf-preview.sh` | chafa, which cannot ask inside a preview | coloured cells, shows (5) | not checked |
| Neovim 0.13.0 | `COLORTERM` and questions | 24-bit colour | text shows |
| Neovim, Ctrl+I apart from Tab | kitty keyboard | **gap**: kitty keyboard | |
| image.nvim 1.5.1, `sixel` backend | setting | sixel, shows | shows |
| snacks.nvim 2.32.0 | name must be kitty, Ghostty or WezTerm; kitty graphics only | **gap**: kitty graphics | |
| mpv 0.42.0 `--vo=tct` | told | coloured cells, shows | shows |
| mpv `--vo=sixel` | told | skipped: conda-forge builds mpv without it | |
| notcurses 3.0.18 | asks for nearly everything | finds 24-bit colour and sixel | |
| ncplayer `-b pixel` | the same | sixel, shows | shows |
| btop 1.4.8, lazygit 0.69.0 | `COLORTERM` | show, take keys, leave cleanly | show |
| ncspot 1.5.1 | cover pictures are not in its release build | skipped: needs an account | |

`capabilities.spec.ts` checks the questions themselves. BeagleTerm answers primary attributes (with 4, sixel), its name, cell and text area size, sixel colour registers, synchronized output, background colour, and dark or light. It does not answer the kitty graphics question, the kitty keyboard question or XTGETTCAP.

### Found by this suite

1. **A reattach loses the background colour of blanks at the end of a row.** The session server's repaint stops at the last cell that has a character (`BufferLine.GetTrimmedLength`), so coloured blanks after it come back uncoloured. Status bars and block pictures lose their colour until the program draws again.
2. **iTerm2 images need a `size`, and PNG, JPEG or GIF.** The protocol makes the size optional and iTerm2 takes more formats. chafa sends TIFF without a size, so nothing shows. This is in `@xterm/addon-image` 0.9.0.
3. **An iTerm2 image with a wrong size shows nothing.** ranger states the length of the base64 text instead of the file's. iTerm2 forgives this; the addon waits for bytes that never come.
4. **A program that is the terminal's own command can start before the terminal has its size in pixels.** timg then asks for the cell size and waits 50 ms, which is shorter than the way to the window and back, and settles for block characters (3 of 4 runs). From a shell prompt the size is there. The tests therefore start a program once the window answers, so this one has no test: it depends on timing.
5. **Not BeagleTerm's: `fzf-preview.sh` hangs in every terminal on a system with uutils coreutils** (Ubuntu 25.10 and later). It runs `stty size`, and that `stty` also writes the settings back, for which the system stops a background program. The test is skipped there.

## How programs find out

Read from each program's source at the pinned version.

1. **Environment**: `TERM`, `TERM_PROGRAM`, `KITTY_WINDOW_ID`, `COLORTERM`. BeagleTerm sets `TERM=xterm-256color`, `COLORTERM=truecolor` and `TERM_PROGRAM=BeagleTerm`. It also sets `TMUX`, for its built-in tmux commands, and some programs then wrap images for tmux.
2. **Name** (XTVERSION, `CSI > q`): matched against a list. BeagleTerm is on none, so it gets whatever the questions below give.
3. **Attributes** (DA1, `CSI c`): a `4` in the reply means sixel. This is what makes pictures work here.
4. **A trial** (kitty graphics `a=q`): a terminal without them stays silent, so programs send a question every terminal answers right behind it.
5. **Size**: pixels from `TIOCGWINSZ`, or `CSI 14 t` and `CSI 16 t`.

## Which programs, and why

By GitHub stars on 2026-12-28, among programs that use more than plain text and colour: Neovim 104,637 · fzf 85,104 · lazygit 84,787 · yazi 44,368 · mpv 38,842 · kitty 36,265 · btop 35,890 · ranger 17,489 · snacks.nvim 8,288 · ncspot 6,834 · chafa 5,500 · notcurses 4,810 · viu 3,334 · timg 2,830 · image.nvim 2,129.

Left out: bat (61,960) and glow (28,541) print coloured text only; tmux (51,074) and zellij (36,906) are terminals inside a terminal and need a suite of their own; helix (47,475) asks for the same as Neovim; lf (9,653) shows pictures through chafa; ueberzug++ (1,335) draws a window over the terminal.

### Sources

- The programs' repositories, at the versions in `setup.sh`: [yazi](https://github.com/sxyazi/yazi), [chafa](https://github.com/hpjansson/chafa), [timg](https://github.com/hzeller/timg), [viu](https://github.com/atanunq/viu) and [viuer](https://github.com/atanunq/viuer), [kitty](https://github.com/kovidgoyal/kitty), [ranger](https://github.com/ranger/ranger), [ncspot](https://github.com/hrkfdn/ncspot), [Neovim](https://github.com/neovim/neovim), [image.nvim](https://github.com/3rd/image.nvim), [snacks.nvim](https://github.com/folke/snacks.nvim), [btop](https://github.com/aristocratos/btop), [lazygit](https://github.com/jesseduffield/lazygit), [fzf](https://github.com/junegunn/fzf), [mpv](https://github.com/mpv-player/mpv), [notcurses](https://github.com/dankamongmen/notcurses)
- [Kitty graphics protocol](https://sw.kovidgoyal.net/kitty/graphics-protocol/) and [kitty keyboard protocol](https://sw.kovidgoyal.net/kitty/keyboard-protocol/), with the programs that use them
- [iTerm2 inline images](https://iterm2.com/documentation-images.html)
- [awesome-tuis](https://github.com/rothgar/awesome-tuis), [Terminal Trove's terminal comparison](https://terminaltrove.com/compare/terminals/)
- What BeagleTerm's session server does not emulate: `third_party/XTerm.NET/EMULATOR-GAPS.md`

## Changing it

- **A new version**: change its URL and SHA-256 in `setup.sh`, run it, run the suite, update the table. `setup.sh` installs again whatever changed.
- **mpv, ImageMagick, `file` and Python** have no portable Linux builds of their own and come from conda-forge; so do the compiler and libraries that build notcurses. `locks/*.lock` pin every package by URL and SHA-256. To renew one: `micromamba create` with the packages named at its top, `micromamba env export --explicit`, then add each package's `sha256` from the environment's `conda-meta/*.json`.
- **A new program**: an `install_<name>` in `setup.sh`, then a test that says `needs('<name>')`, runs it and looks at the screen. `picture()` makes a picture of four coloured quarters and `showsPicture()` finds it on the screen, whatever the size or protocol.
