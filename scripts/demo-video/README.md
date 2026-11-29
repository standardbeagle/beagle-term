# Promo videos

Scripted, re-recordable promo videos of BeagleTerm. Each video is a directory with a `demo.json`
for the agnt demo engine (`~/work/core/agnt/docs-site/screenshots/engine`). The engine renders
title cards, records browser segments that drive the real UI with Playwright, adds narration and
burned-in captions, puts the logo on, and writes `out/<name>.webm` + `.vtt`.

```
scripts/demo-video/
  start-demo-stack.mjs   the app under demo: an isolated backend + daemon + Vite (setup.upstream)
  rehearse.mjs           run segments without recording; a screenshot at every d.mark()
  finish.sh              poster still + animated webp from an assembled video
  lib/beagle.mjs         segment helpers: cursor dot, human-paced typing, readiness waits, desktops
  lib/imgdemo.py         prints a sixel card and an iTerm2 card (the `show-images` command)
  assets/                logo for the brand overlay
  tour/                  the first video: demo.json + segments/*.mjs
```

## Requirements (the recording host)

ffmpeg/ffprobe, node, dotnet 10 SDK, pnpm, go, git, Playwright's chromium (the engine's
`docs-site/node_modules/playwright`), and `edge-tts` on PATH for narration (`pip install edge-tts`;
without it the engine assembles silent and there are no captions). `python3` with Pillow gives the
image cards a title; without Pillow a pure-Python fallback draws them untitled. `htop` is used by the
tour. Record on a box with these (basebox); the agent hub has no ffmpeg.

## Record a video

```bash
# once per checkout (and after source changes): .NET build, frontend deps, beaglectl
node scripts/demo-video/start-demo-stack.mjs --prepare

# record every segment and assemble (run from the engine's directory)
cd ~/work/core/agnt/docs-site/screenshots
node engine/demo.mjs <beagle-term>/scripts/demo-video/tour

node engine/demo.mjs <beagle-term>/scripts/demo-video/tour --only=images   # re-record one segment
node engine/demo.mjs <beagle-term>/scripts/demo-video/tour --assemble-only # re-cut from existing takes
node engine/demo.mjs <beagle-term>/scripts/demo-video/tour --inspect       # contact sheets for picking cuts

# poster + README animation
<beagle-term>/scripts/demo-video/finish.sh tour
```

Output: `tour/out/tour.webm`, `tour.vtt`, `tour-poster.webp`, `tour-demo.webp` (all gitignored).

From the agent hub, the same thing runs on basebox through fleet-run; see "From the hub" below.

## The stack under demo

`start-demo-stack.mjs` is the engine's `setup.upstream`: the engine spawns it, waits for the
frontend URL, records, and sends SIGTERM. It never touches a real database, daemon or host:

- one root (`$TMPDIR/beagleterm-demo`, or a fresh `mkdtemp` one if that is taken) holds HOME, every XDG dir, TMPDIR, and every BeagleTerm path setting
  (`BEAGLE_PATHS_FILE` plus each `BEAGLE_*_DIR`);
- `BEAGLETERM_INSTANCE=demo` and a run-unique `UID` give it its own socket namespace;
- the SSH config and known_hosts it is given are empty files in that root, and the tour connects
  to no remote host;
- the terminals' PATH starts with the root's `bin/`: the `beaglectl` built from this tree,
  `show-images` (prints the two image cards) and `write-notes` (fills an editor overlay a line at a
  time through `beaglectl editor write`, then saves it: an agent writing into what you see);
- the seeded `~/.config/htop/htoprc` shows process names only, so a recording never shows the
  recording host's command lines;
- `/claude` runs the deterministic mock (`tests/playwright/fixtures/mock-claude.js`).

On exit it stops the daemon by its own instance (`SessionServer.dll --stop-local` under the same
env), kills its two process groups, then reaps every process whose environment carries this run's
`BEAGLE_DEMO_RUN` marker (the daemon, its PTYs, their children) and deletes the root. Ports:
`BEAGLE_DEMO_BACKEND_PORT` (5380) and `BEAGLE_DEMO_FRONTEND_PORT` (5373); `BEAGLE_DEMO_KEEP=1`
keeps the root for a post-mortem.

The seeded home has `~/beagle-demo`, a git repo with two commits, a staged change, a modified
file, an untracked `notes.md`, a `logo.png` and a `build.sh` that prints a numbered build step every
200 ms (a program, so it runs in a PTY — the reload beat; `bash -c '...'` would stream instead, and a
streamed command repeats a few lines across a reload).

## Write another video

1. `mkdir scripts/demo-video/<name>/segments` and copy `tour/demo.json` as a start. Keep
   `setup` as it is; change `name`, the cards and the segments.
2. A browser segment is `export default async (d) => { ... }`. `d.page` is already on the app
   (`"url"` in the segment, `http://127.0.0.1:5373/`); `d.mark(name)` stamps
   a time; `d.sleep(ms)` holds the shot. Start every segment with:

   ```js
   import {installCursor, openApp, runCommand} from '../../lib/beagle.mjs';
   export default async (d) => {
     await installCursor(d.page);
     await openApp(d.page, d.env.UPSTREAM_URL);   // + '?auto-session' in a video's first segment
     d.mark('ready');            // keep: [["mark:ready", "end"]] cuts the load
     await runCommand(d.page, 'Get-ChildItem');
     await d.sleep(2500);
   };
   ```

   `runCommand` types at ~55 ms a key and waits for the command to finish (`wait: 'started'` for a
   program you drive next, such as `htop`). `clickOn` glides the cursor dot to an element and
   clicks; `clickButton(page, 'Close')` presses an overlay's button by its label. `newDesktop`,
   `selectDesktop`, `reload`, `waitForPty`, `waitText`, `typeSlow` cover the rest. An editor or
   viewer overlay covers the command bar: close it before the next `runCommand`.

   The app follows the OS appearance, and the headless recorder reports light. `openApp` therefore
   emulates `prefers-color-scheme: dark` by default; pass `{colorScheme: 'light'}` for a light cut.

   A desktop that is mid-command shows "Running..." instead of "Enter command", so the ready
   wait never fires: open or reload onto one with `openApp(page, url, {ready: false})` /
   `reload(page, {ready: false})` and then wait for what the shot shows (`waitForPty`, `waitText`).
   A PTY that has EXITED comes back from a reload as its command line only; keep a program open
   (`show-images` waits for `q`) when the point is that its screen survives.
3. Only the FIRST segment opens with `?auto-session` (it makes the first desktop's shell). That
   parameter adds a new shell to the active desktop on every load, so every later segment opens
   the bare URL and lets the layout restore, and `reload()` drops the query.
   The daemon keeps state between segments (it is the point of the product), so a later segment
   opens onto the desktops an earlier one made. Each segment is its own browser page; a segment
   that needs a clean slate makes a new desktop.
4. Rehearse until it reads well, without recording:

   ```bash
   node scripts/demo-video/rehearse.mjs <name>/segments/one.mjs <name>/segments/two.mjs
   ```

   Screenshots land in `scripts/demo-video/out/rehearsal/`, one per `d.mark()`.
5. Record, `--inspect` to choose `keep` cuts, `--assemble-only` to re-cut, `finish.sh` for the
   poster and webp.

Narration lines anchor to segments (`"<seg>+<sec>"`). A segment with `keep` ranges cannot use
`mark:` anchors (mark times are take-relative), so anchor to seconds after the segment starts.
Keep `"optional": true` on narration so a host without edge-tts still assembles.

## From the hub

```bash
fleet-run --dirty --host basebox --name promo --cores 6 --mem 12G --max-time 60m -- \
  'node scripts/demo-video/start-demo-stack.mjs --prepare && \
   PATH=$HOME/work/scratch/demo-engine/venv/bin:$PATH && \
   cd $HOME/work/scratch/demo-engine/docs-site/screenshots && \
   node engine/demo.mjs $OLDPWD/scripts/demo-video/tour && $OLDPWD/scripts/demo-video/finish.sh tour'
scp basebox:work/scratch/beagle-term/promo/scripts/demo-video/tour/out/tour* .
fleet-run done --host basebox --name promo
```

`~/work/scratch/demo-engine` on basebox is a copy of this machine's engine (rsynced, with
`docs-site/node_modules` linked to the agnt checkout's) plus a venv holding edge-tts.
