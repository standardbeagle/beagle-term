# Promo videos

Scripted, re-recordable promo videos of BeagleTerm. Each video is a directory with a `demo.json`
for agnt's scripted demo engine (`site/screenshots/engine` in github.com/standardbeagle/agnt,
fetched and pinned by `fetch-engine.sh`). The engine renders title cards, records browser segments
that drive the real UI with Playwright, records terminal segments with VHS, adds narration and
burned-in captions, puts the Standard Beagle logo on, and writes `out/<name>.webm` + `.vtt`. The film is cut by filmcut, agnt's
own program, which encodes the picture once and writes the MP4 and the poster's picture in the same run.

```
scripts/demo-video/
  fleet.sh               record (or rehearse) on a fleet runner and copy the result back
  record.sh              record + assemble + deliver one video on THIS machine
  house.json             what every video shares: stack, viewport, frame rate, brand, caption band, voice
  fetch-engine.sh        the pinned agnt engine + Playwright + filmcut, cached under ~/.cache/bt-demo-engine
  start-demo-stack.mjs   the app under demo: an isolated backend + daemon + Vite (setup.upstream)
  stack/Dockerfile       the box the stack runs in: hostname devbox, user demo
  rehearse.mjs           run segments without recording; a screenshot at every d.mark()
  summit-review.sh       have the summit panel score how a film was made (BEAGLE_DEMO_SUMMIT=1)
  finish.sh              the poster of a finished film, and on request a README animation (record.sh runs it)
  lib/spec.mjs           loadSpec(demoDir): house.json with the video's demo.json over it
  lib/voice.mjs          speaks a video's narration where the key is; the runner gets only the sound
  lib/stamp.mjs          skips a build step when nothing it reads or made has changed
  lib/check-film.sh      is a film whole: sound, picture, lengths and colour labels, before it replaces the last one
  lib/evidence.py        what a recording cost: stages, the parts of "assemble", cores, memory and every ffmpeg call, for the review
  lib/beagle.mjs         segment helpers: cursor dot, human-paced typing, readiness waits, desktops
  lib/ssh-host.mjs       setup.upstream of a video with an SSH host: the stack plus a container named build-server
  lib/stack.mjs          act inside the running stack from a segment: stackSh, bctl
  lib/phone.mjs          a phone-sized frame around the mobile client, with touch input
  lib/imgdemo.py         prints a sixel card and an iTerm2 card (the `show-images` command)
  lib/demo-tman.mjs      a stand-in tman + lib/demo-fleet.kdl: the Fleet views' one machine (off until enableFleet())
  lib/fetch-loopback.py  bridgeLoopback(page): loads the stack's loopback servers (viewer files, browser panels)
  assets/                logo for the brand overlay
  close-the-window/      film: reopen the app, and the build is further along (persistence page)
  output-you-can-click/        film: a stuck port, found and freed by clicking the process list
  your-own-look/               film: a stylesheet for your own objects
  git-status-you-can-work-in/  film: a commit made in the result of git status
  command-as-a-form/           film: a command's options as a form
  table-from-any-script/       film: pick rows by hand in the middle of a pipe (tbl)
  pictures-in-the-terminal/    film: PNG previews in the file list, and a chart gnuplot draws in a terminal
  open-a-database/             film: an SQLite file opened from the ls listing
  test-failed-click-it/        film: from a failed test to the line in the editor
  more-than-one-prompt/  film: more than one prompt in one window (README, landing page, guide)
  needs-you/             film: two coding agents that report nothing, and their tabs say who waits (played back, no account)
  latest/                what's new: dock columns, rail lenses, status bar, project chips, exited tiles
  <name>/                one directory per video: demo.json + segments/*.mjs
  powershell/            PowerShell / Windows feature videos (a separate body of work)
```

## Requirements (the recording host)

ffmpeg/ffprobe, node, dotnet 10 SDK, pnpm, go, git, docker and `vhs` (terminal segments). For filmcut: cargo (Rust 1.88 or
newer), a C compiler, and `libvpx-dev`, `libopus-dev` and `libturbojpeg0-dev`.
`fetch-engine.sh` installs Playwright and its Chromium beside the engine, and `fetch-engine.sh --film`, which `record.sh` uses,
also builds filmcut there, once per pinned engine. What filmcut lacks is named before anything is built, and the recording
stops. Rehearsals and the voice need none of it. The fleet runners have all of these (`deploy-build-deps.sh` in dev-setup
installs the three libraries); the agent hub records nothing (it builds nothing), so use `fleet.sh` from there.

`fleet.sh` books 3 cores and 3 GB, and 4 cores and 3.5 GB for a film with SSH hosts. That has room for the recording and for
all its containers at their caps. Fifteen recordings on 2 January 2027 used 1.3 to 1.8 cores on average and at most 2.2 GB, containers
included. Cutting the film takes 2.9 cores on average, and up to 5 for a few seconds where the runner has them.

A recording holds its engine until it ends: one that fetches another pin removes the older engines, but not one in use.

Without docker (or with `BEAGLE_DEMO_CONTAINER=0`) the stack runs natively. That works, but the
backend and daemon then report the recording machine's real name and user to the UI, which a
public video must not show.

## Record a video

```bash
# from any checkout, on a fleet runner chosen by fleet-run; the result lands in out/deliver/<name>/
beaglectl secret run MINIMAX_AUTH_TOKEN -- scripts/demo-video/fleet.sh close-the-window
scripts/demo-video/fleet.sh close-the-window                  # again, with the lines already spoken
scripts/demo-video/fleet.sh close-the-window --only=window    # re-record one segment (needs KEEP_TAKES=1 before)
scripts/demo-video/fleet.sh --rehearse close-the-window/segments/window.mjs   # screenshots at each d.mark(), no video

# or on a machine that has the requirements
beaglectl secret run MINIMAX_AUTH_TOKEN -- node scripts/demo-video/lib/voice.mjs close-the-window
scripts/demo-video/record.sh close-the-window
```

`record.sh` runs `start-demo-stack.mjs --prepare` (the .NET build, frontend deps, a static
`bctl`, the stack image; each step is a stage of its own in the evidence), records and assembles with the engine, then writes
`<name>.webm`, `<name>.mp4`, `<name>.vtt`, `<name>-poster.webp` and
`<name>.timing.txt` to `BEAGLE_DEMO_DELIVER/<name>/`, all of them or none, and deletes the raw takes and mezzanines
(`KEEP_TAKES=1` keeps them for `--only` / `--assemble-only`). The engine's own flags pass through:
`--inspect` renders contact sheets for choosing `keep` cuts.

Both video files are in the limited colour range (`lib/deliver-video.sh`): full-range films stopped at their first picture in a
viewer's BeagleTerm, although they played on every test machine.

Before a film takes the place of the one delivered earlier, `lib/check-film.sh` looks whether it is whole: picture and sound in
both files, both as long as `<name>.timing.txt` says, the sound up to the last word at least and equally long in both, and in the
MP4 the limited range and a name for the matrix, the primaries and the transfer. If anything is wrong it says all of it, nothing
is delivered, and the earlier film stays. filmcut's films are BT.601 and say so; a film converted here is BT.709.

filmcut makes the MP4 (`"mp4": true` in `house.json`) and the picture for the poster while it cuts the film. The poster shows the
film at `POSTER_AT`, else at the demo's `"poster"`, else at 6 s. With `AGNT_DEMO_RENDERER=ffmpeg` there is neither, and
`lib/deliver-video.sh` and `finish.sh` make them from the finished WebM, which takes longer and more memory. `finish.sh` run by
itself also takes the poster from the WebM.

A README animation, `<name>-demo.webp`, is made only on request: `"animation": true` in the `demo.json`, or
`BEAGLE_DEMO_ANIMATION=1`. It is for a hero of 15 to 18 s; one of 93 s took 49 s to make and 21 MB. For a film already
delivered, `BEAGLE_DEMO_ANIMATION=1 scripts/demo-video/finish.sh <demo-dir>` makes it without recording again.

Two recordings on one machine each take a frontend port of their own (a lock per port). `fleet.sh` keeps its
fleet-run worktree (`FLEET_NAME`, default `bt-demo-videos`) so the next recording needs no build; use
your own `FLEET_NAME` when another agent is recording, and `fleet-run done --name <it>` at the end.

The .NET build takes about 80 to 110 s of a recording, and is skipped when nothing has changed (`lib/stamp.mjs`): the contents of what it
reads, uncommitted and untracked files included, its flags, the SDK, and the files it made. In doubt it builds. To force it,
delete `scripts/demo-video/.bin/dotnet.stamp`. The app shows the last commit that changed what it is built from, not HEAD.

`fleet.sh --each <demo> <demo>` records several films in one run. It builds once, before the first, for what all of them need; if
that fails, no film is recorded.

### When a recording fails

`record.sh` and `fleet.sh` name the stage it failed in and end with an error. What was gathered, at least the stages and
their times, is in `out/failed/<name>/`; `fleet.sh` brings it back from the runner and adds `evidence.md` and the run's log.
Nothing of the film is delivered, and a film delivered earlier stays as it is. The raw takes are deleted, unless
`KEEP_TAKES=1` was set or the run worked on takes kept earlier (`--only`, `--assemble-only`).

A film that was recorded but could not be copied stays on the runner; `fleet.sh` says where, and the next recording of that
film under the same `FLEET_NAME` replaces it. Every step has a limit: `BEAGLE_DEMO_TAKE_TIMEOUT` (15m) for recording and assembling, and
`FLEET_MAX_TIME` for the run on the runner, without its wait for room (45m, and 30m more for each further film of `--each`).

Shared settings: `house.json` holds them once, and a `demo.json` says only what is its own. A key in
`demo.json` wins over the house's (`"captionBand": 100`), objects merge key by key (`"setup":
{"pageLoadMs": 180000}` keeps the house's stack), and `null` takes a house setting away. File paths
are relative to the file they stand in.

Branding: the house `brand` puts the logo in the `captionBand` of every demo,
so it sits in the caption strip for the whole video and never over the app. Without a band the
engine shows it on cards only, which is not enough for a delivered video.
The band's wordmark lights up when a narration line says "BeagleTerm".

## Voice and picture

The voice is MiniMax `English_captivating_female1` with the settings in `house.json`, the house voice
of agnt's films. `lib/voice.mjs` speaks each line once into `out/voice/<demo>/`, keyed on its words and
settings, and prints how long it is; `fleet.sh` calls it before it ships the checkout. A line that was
never spoken stops the recording. Pauses are written in the line (`<#0.2#>`), and one line can carry
its own `"minimax": {"emotion": "happy"}`. How a script should sound is in
[docs/content/docs-voice.md](../../docs/content/docs-voice.md), and how a film is judged in
[docs/content/summit-rubric-films.md](../../docs/content/summit-rubric-films.md).

The page is laid out at 1280x720 and recorded at one and a half device pixels, which gives a sharp
1920x1080 film. The engine's `uiZoom` would do it with CSS zoom, and a terminal under CSS zoom
measures its cells wrongly. `capture.slow` stays unset: it would show a build faster than it ran.

`house.json`'s `endCard` closes every film with the site's address; a `card-outro` in `demo.json` adds
its own `title` and `sub`. The pacing lint is strict: a silence over 2.5 s, a still opening, two lines
over each other or more than 4 s of picture after the last word fails the recording. A scrolling
terminal counts as still, because so few pixels change: `openMoving()` just before `d.mark('go')` and `moveIn()` later (lib/beagle.mjs) move the picture
in on it, which also makes it readable. Read `<name>.timing.txt` and fix the
script, not the lint.

Pace a take on its narration: leave `at` off a line and call `say(d, 'n3')` (lib/beagle.mjs) where
it should be spoken. The take holds for the line, so lines never talk over each other.

## Review how a film was made

```bash
BEAGLE_DEMO_SUMMIT=1 scripts/demo-video/fleet.sh close-the-window    # record, then ask the panel
scripts/demo-video/summit-review.sh scripts/demo-video/out/summit/close-the-window filmcut   # ask again, one subject
```

With `BEAGLE_DEMO_SUMMIT=1` the recording also writes down when each stage began, the cores and memory it used, and every
ffmpeg call. `evidence.md` splits "assemble" into its parts (the stop of the app, cards, captions, the cut, the pacing check), each
with the time in which a program ran and the rest, and adds filmcut's own report of the cut. Then the summit panel scores two subjects by
[docs/content/summit-rubric-optimization.md](../../docs/content/summit-rubric-optimization.md): **fleet**, recording on a
runner, and **filmcut**, agnt's replacement for ffmpeg. `out/summit/<name>/` gets `evidence.md` and, per subject, `scores.md`
with the problems and improvements. The review files no tasks: check a judge's claim against the code first. The rounds so
far and their tasks are in [docs/design/film-pipeline-summit/](../../docs/design/film-pipeline-summit/), the latest in `round-2.md`.

Without the setting nothing changes. The delivered files are the same either way, and a missing panel, judge or evidence
never fails a recording. The judges run where `fleet.sh` runs, because their accounts are there.

To compare, `AGNT_DEMO_RENDERER=ffmpeg` makes the film with ffmpeg. To try another engine or filmcut, name what is on the
runner with `AGNT_ENGINE_DIR` and `AGNT_FILMCUT`. `fleet.sh` passes all three on.

## The stack under demo

`start-demo-stack.mjs` is the engine's `setup.upstream`: the engine spawns it, waits for the
frontend URL, records, and sends SIGTERM. It never touches a real database, daemon or host.

By default it runs inside the `stack/Dockerfile` image: it starts `docker run` on itself with the
checkout mounted at `/opt/beagleterm`, hostname `devbox`, the user `demo` (the host's uid, so files
it writes in the checkout stay yours) and HOME `/home/demo`, publishes only the frontend port, and
turns the engine's SIGTERM into `docker stop`. The container is capped at `BEAGLE_DEMO_STACK_CPUS`
(2) and `BEAGLE_DEMO_STACK_MEM` (2g), because docker runs it outside the caller's cgroup; `fleet.sh` passes both on. The box
has git, htop, vim, less, man, tmux and python3-pil for the terminals to use. Inside it:

- one root (`$TMPDIR/beagleterm-demo`, or a fresh `mkdtemp` one if that is taken) holds TMPDIR
  and every BeagleTerm path setting (`BEAGLE_PATHS_FILE` plus each `BEAGLE_*_DIR`), and HOME with
  every XDG dir (natively; in the container HOME is the demo user's `/home/demo`);
- `USER`/`LOGNAME` are `demo` and bash's prompt is `demo@devbox:~$`, wherever it runs;
- `env.sh` in the root exports exactly this environment; `lib/stack.mjs` sources it, so a segment
  can run `bctl` against the demo daemon (`await bctl('notice', 'post', ...)`);
- `BEAGLETERM_INSTANCE=demo` and a run-unique `UID` give it its own socket namespace;
- the SSH config and known_hosts it is given are empty files in that root, and the demos connect
  to no remote host. A demo with `"setup": {"upstream": "../lib/ssh-host.mjs"}` and
  `"remotePayloads": true` gets one: a container named `build-server` on a private docker network;
- the terminals' PATH starts with the root's `bin/`: the `bctl` built from this tree,
  `show-images` (prints the two image cards) and `write-notes` (fills an editor overlay a line at a
  time through `bctl editor write`, then saves it: an agent writing into what you see);
- the seeded `~/.config/htop/htoprc` shows process names only, so a recording never shows the
  recording host's command lines;
- `/claude` runs the scripted stand-in agent (`lib/fake-agent.sh`).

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

1. `mkdir scripts/demo-video/<name>/segments` and copy `close-the-window/demo.json` as a start. Change
   `name`, the cards and the segments; the rest comes from `house.json`.
2. A browser segment is `export default async (d) => { ... }`. `d.page` is already on the app
   (`"url"` in the segment, `http://127.0.0.1:5373/`); `d.mark(name)` stamps
   a time; `d.sleep(ms)` holds the shot. Start every segment with:

   ```js
   import {installCursor, openApp, runCommand} from '../../lib/beagle.mjs';
   export default async (d) => {
     await installCursor(d.page);
     await openApp(d.page, d.env.UPSTREAM_URL);   // + '?auto-session' in a video's first segment
     d.mark('go');               // keep: [["mark:go-0.2", "end"]] cuts the setup
     await runCommand(d.page, 'Get-ChildItem');
     await d.sleep(2500);
   };
   ```

   Never name a mark `ready`: the engine marks `ready` itself when the page has loaded, before the
   segment runs, and a keep endpoint resolves to the FIRST mark of its name, so `mark:ready` kept the
   whole setup and every narration line landed seconds after what it describes.

   `runCommand` types at ~55 ms a key and waits for the command to finish (`wait: 'started'` for a
   program you drive next, such as `htop`). `openTile(page, cmd, args, cwd)` opens a tile in a
   directory (`/tile` starts in the home directory, so its tile is named by the home folder, not
   the project); `spotlight` rings a small control for a beat and `keycap` shows a key press.
   `clickOn` glides the cursor dot to an element and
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
   scripts/demo-video/fleet.sh --rehearse <name>/segments/one.mjs <name>/segments/two.mjs
   node scripts/demo-video/rehearse.mjs <name>/segments/one.mjs     # on a recording host
   ```

   Screenshots land in `scripts/demo-video/out/rehearsal/`, one per `d.mark()`.
5. Record with `fleet.sh <name>`; `KEEP_TAKES=1` and `--inspect` to choose `keep` cuts,
   `--assemble-only` to re-cut.

Narration lines anchor to segments (`"<seg>+<sec>"`) or, better, to a mark in the take
(`"<seg>+mark:<name>+0.3"`): the engine carries marks through `keep` ranges, so a re-record on a
slower machine moves the voice with the action. `await d.say('n3')` instead paces the take to the
line.

Never record a real credential, hostname, user name or email. The container gives the box its
names; agents on camera are deterministic stand-ins (`/claude` is `lib/fake-agent.sh`, `lib/` scripts fake
the rest), and anything typed is the demo's own.


## Putting a film on a page

1. Add the finished film to `standardbeagle/beagle-term-media` with a pull request: a folder `<name>/` with
   `<name>.mp4`, `<name>.webm`, `<name>.vtt` and `<name>-poster.webp`, as `fleet.sh` delivers them.
2. Write the commit it was merged as into `site/films.json`. The site build downloads that commit to `site/public/films/`.
3. On the page, on a line of its own: `![What the film shows](film:<name>)`.

The build fails when a page names a film that the pinned commit does not have. Only films that a page shows are published, and
the build fails when the site is over 800 MB, as GitHub Pages takes at most 1 GB (`site/plugins/published-films.mjs`). A merge
publishes the site, so a film that shows something unreleased waits for its release.
