# The CLI: one console per desktop, many machines

Every desktop has exactly one console, its **CLI**. It is where you type commands, where their results stay, and
where everything else on the desktop is started from. One CLI can run commands on several machines: it holds one
shell per machine it has been asked to use, and the entry says which machine and shell the next command runs in.

The user-facing word for the frame is **Console** (the existing pane label); "CLI" is the design's name for "the
desktop's one console" and appears in docs and code, not in the window's text.

## Who decides what

The desktop owner's daemon decides; the window sends facts and renders the answers.

| Fact or decision | Owner | Wire |
|---|---|---|
| Which row is the desktop's CLI | `CliRoles` in the daemon's `LayoutService` | `role` on each process row: `cli`, `machine-shell` |
| The CLI's machines, their sticky numbers, its target and shell | the CLI's row (`console_json`) | `console` on the CLI's process row |
| The one cross-machine order of commands | `desktop.consoleAccept` (`console_queue`, `console_next_seq`) | `seq` on the accepted row and on the command's history entry |
| Where a moved item is | `desktop.recordConsoleMove` (`console_moved`) | move records |

## The CLI on each desktop (migration 22)

A desktop has exactly one command window. `LayoutService.Load` assigns the CLI once per desktop (`CliRoles.Assign`)
and carries every other shell of the desktop into it. It never deletes or stops anything (model:
[one-console](../states/one-console.md)):

1. A console is a `powershell` row that is not another console's machine shell.
2. If one console is marked `is_cli`, it is the CLI. If several are (a cross-host move from an older build), the one
   earliest in the desktop's process order keeps the mark; the demotion is logged.
3. If none is marked, the first console in process order (the leftmost tab) is marked. Once a row is marked this
   never picks again, so reordering tabs later does not move the CLI.
4. Every other console becomes the CLI's shell on its machine (`CarryShellsLocked`): the same row and session, its
   history, its running commands, and the commands waiting in it, which join the CLI's one order. This also holds for
   a shell any client adds later. Nothing is asked and nothing restarts.
   - Where the CLI already has a shell on that machine, the carried one is a **spare**: it is kept, under a closed
     machine entry that names it. Once connected, the window asks its daemon to merge it (`sm.mergeShell`): its history
     joins the other shell's, and its session ends only when nothing runs in it. Until then what runs in it stays in
     the console's list. The window then has the row forgotten by name (`forgetSpareShell`).
   - From an older daemon, a window takes such a row the same way: it never draws a second command window.
   - A shell does not move to another desktop (`cli-not-movable`, `machine-shell-not-movable`).
5. A desktop with no console reports `needsCli`, and restore makes a fresh CLI on this computer's default shell.

A new desktop's first shell is its CLI as it is added. A re-add from the window (a rename, a move) never clears the
mark.

## Machine shells

A machine shell is an ordinary shell row on another machine, marked `console_of = <CLI id>`, that is never drawn as
a tab. The CLI's home machine (where it was opened) is number 1 and is the CLI's own shell.

| Op (`desktop.{op}` on the daemon, `desktop:{op}` from the window) | Does |
|---|---|
| `ensureConsole {consoleId, homeHostKey, shell?}` | Makes the CLI's settings on first use. The shell is `ps-bash` when none is stored; an older window still sends its old per-desktop choice, which is taken once. |
| `addMachineShell {consoleId, homeHostKey, hostKey, process, target?}` | Adds the machine with the next sticky number and its shell row, and targets it. Idempotent per machine: two quick adds answer one shell. |
| `closeMachineShell {consoleId, hostKey}` | The user's own act. Retires the number (it leaves a gap), forgets the shell row, cancels the machine's waiting commands, and answers the row so the window ends its session. The home machine cannot be closed. |
| `setConsoleTarget {consoleId, homeHostKey, hostKey?, shell?, ifTarget?}` | Sets the sticky target and the shell (`pwsh` or `ps-bash`). With `ifTarget` it is refused (`target-moved`) unless the target is still that machine. |
| `foldIntoCli {processId, homeHostKey, hostKey}` | For older windows, which still offer it: answers the shell's machine, since the shell is the CLI's already. Refused (`machine-taken`) for a spare. |
| `forgetSpareShell {consoleId, processId}` | Forgets a spare's row once its session was merged and ended. Refused (`not-spare`) for any other shell. |

Refusals are fixed text with a `reason` word (`not-cli`, `unknown-console`, `unknown-machine`, `home-machine`,
`machine-taken`, `too-many-machines`, `invalid`).

## The accepted-command order

`consoleAccept {consoleId, homeHostKey, acceptId, hostKey, command, place}` allocates the next `seq` and stores a
`waiting` row in one transaction. `acceptId` is minted once by the window per Enter; a retry with the same id gets the
same row back. It runs on the client's `desktop:layout` chain, so two windows share one order.

`consoleClaim {consoleId, acceptId, from, to, executionId?, reason?}` is a compare-and-set. A dispatcher claims
`waiting → started` **before** it runs the command, so two windows dispatching the same waiting row run it once.
`failed → waiting` is Retry; nothing leaves `started` or `cancelled`. `consoleRead {consoleId}` answers the queue in
`seq` order and the move records.

`sm:exec` carries `consoleSeq` and `acceptId` through to the machine's daemon, which keeps them on the command's
history entry (persisted in its transcript) and returns them from `sm.getHistory`. The list sorts by `seq`; a
machine's clock is never used.

Only settled rows (`started`, `cancelled`) age out, keeping the newest 200 per console. A console's rows go with its
process row and with its desktop.

## Moves

`recordConsoleMove {daemonProcessId, consoleId, executionId?, hostKey?, seq?, name?, place: {desktopId?, kind}, pending?}`
records where an item the CLI started went; `endConsoleMove {daemonProcessId, how}` marks it ended (idempotent);
`forgetConsoleMove {daemonProcessId}` is Bring back or dismissing an ended stub. Only ended records age out, at most
200 per console; live and pending ones are never evicted.

## Compatibility

All of it is additive and nullable. An older build reads none of the new columns and its upsert leaves them alone.
An older daemon answers the ops with MethodNotFound, which the window reports as `reason: unsupported`.

## The entry's target (machine · shell)

The entry starts with one quiet button, `{machine} · {shell} ▾` (for example `buildhost3 · ps-bash ▾`). It is the one
place where the machine and the shell are chosen. With an older daemon, which has no console ops, it still chooses
the shell, for as long as the page is open.

- The desktop's own machine is plain text; another machine gets the bordered chip; a connecting shell shows a turning
  arc; a shell that could not connect shows `⊘`; `ps-bash` where PsBash failed to load shows `⚠` with the load
  error in the tooltip. The tooltip lists the machine numbers (`Ctrl+Alt+2 buildhost3, …`).
- **The target dialog** (click, or `Ctrl+Alt+H` from anywhere) holds a pending shell and a pending machine, chosen
  independently. **Shell comes first** (left), so tapping a machine — which applies at once with the selected
  shell — never loses a shell choice made before it. `Use {machine} · {shell} ↵` applies both; Enter applies from
  anywhere in the dialog; Esc cancels.
- **Machine list**: *In this console* (sticky numbers, state, `✕` to close a machine's shell, with a confirm),
  *Other machines* (this computer, WSL distros and `~/.ssh/config` hosts from `connections:list`), and *Connect to
  another machine…* (the Connection picker). Typing filters; `1–9` jump to a number only while the filter is empty.
  Choosing another machine adds it to the CLI (`desktop:addMachineShell`); it connects in the background and the
  entry stays usable.
- **Shell** is per console, saved on the CLI's row (`setConsoleTarget`), `ps-bash` when none is stored.
  `pwsh` runs the line as typed; `ps-bash` transpiles it with PsBash onto the same runspace.
- `Ctrl+Alt+1…9` retargets to machine N, keeping the shell. It matches on the typed character, so AltGr+7 typing
  `{` is never taken.

### One place

The machine and folder the entry shows are where everything started from it runs, typed commands and slash commands
alike: `/claude` and `/acp` start as `claude` typed there would. The target captured at the keypress carries the machine
(`ExecutionTarget.shell`), and `promptPlace` (`stores/prompt-place.ts`) is the one reader of it: the shell, its folder,
and the process that owns a file opened there. Completion, command help, `/x`, `/tile`, `/task`, `/edit`, `/view`, `/db`,
`/upload`, `/download`, `/sync`, `/ssh` and `/docker` all go through it. The tab's own session is not a second answer:
after a `cd` to another host it is still on the first machine, in whatever folder it was left in. While the machine is
not connected yet, a slash command says so and starts nothing anywhere.

### `@machine` for one command

At the very start of the line, `@buildhost3 uname -a` runs one command on buildhost3; `@2 ls` names machine 2;
`@"office build" make` takes a label with spaces. `@(`, `@{`, `@'` and `@"…"` not followed by a space are never read
as a machine. A slash command takes it too: `@buildhost3 /claude`. While the token names a machine, the button is dashed and reads `buildhost3 · pwsh · once`, and the cwd is
buildhost3's. An `@word` that names no machine reads `@word ?`, and Enter asks — `Run it as typed on …` or `Cancel` —
before anything is sent. Applying a choice in the dialog, or `Ctrl+Alt+N`, while a token is typed removes the token
and makes the choice sticky; the polite live region says so.

### When the target is not ready

- **Connecting**: Enter accepts the command with the daemon (`consoleAccept`); it waits and starts by itself when the
  shell is up, in `~`. A connect that fails marks it `failed · {machine} never connected` and runs it nowhere else.
- **Couldn't connect / disconnected**: Enter runs nothing and asks — `Pick another machine` or `Dismiss`.

Every dispatch claims its accepted row (`waiting → started`) before it runs, so a command runs once.

Ctrl+C takes back a line that was not sent yet (being accepted, or waiting for its machine): it shows as cancelled, runs
nowhere, and its row is cancelled with the daemon. The states: [ctrl-c-before-sent](../states/ctrl-c-before-sent.md).

## The list

While the CLI is in front, its list is one feed of every command it ran, on any of its machines, sorted by the
daemon's `seq` (`console-list.ts`); a row from before the upgrade keeps its place after the row before it. After a
reload each machine shell's history (`sm.getHistory`, which carries `consoleSeq`) joins the CLI's list with its
machine.

- A finished row **collapses** once a newer command has started, unless you opened it; the newest finished one stays
  open until then. Collapsed, it shows its last output line, faint.
- A message from BeagleTerm, such as an upload's progress, is not a command: it collapses nothing above it and does not
  count towards the Earlier fold.
- A **failed** row keeps its last three lines in view under its header, so the reason shows without a click.
- With two or more machines, **every** row shows its machine in a fixed, right-aligned column; with one, there is
  no column.
- Past 12 finished rows on the far side of the oldest live one, the oldest fold under `▸ N earlier commands`.
- Nothing live is ever collapsed or folded. Commands waiting for a machine that is still connecting show as
  `◌ cargo test · waiting for build-a` in the pane's corner, over the list and never in it, until they start.
- **Opening and folding** keep the reader's place. At the end, opening or folding the last row leaves them at the end.
  Any other row stays where it was pressed, also at the end; the next command typed takes them to the end again, as
  after a scroll up. (Folding an older row at the very end can leave too little below it: the list then comes down to
  the entry.) Output drawn late moves only a reader who is at the end.
- **Entry at the top** mirrors the list: newest first, anchored at the top. A new row appears directly under the entry;
  a reader scrolled away keeps their place (the browser's scroll anchoring compensates for rows inserted above).

## Nothing between the output and the entry

The output's last line sits directly on the command bar (with the entry at the top, the bar sits directly on the
list). No status row, strip or banner is drawn between them, and only a command's own output counts as output: a row
about a moved, waiting or ended command does not. `output-meets-command-bar.spec.ts` holds every pane state to that.

- What would repeat another surface is not drawn there at all: a running block's own header has its spinner and Stop,
  the console header counts what is live and what needs you, the dock and the tab carry the state.
- A busy tab's queue controls, `Background` and `Stop all`, sit at the command bar's own end; the bar's text already
  says `Running N commands…`. (Floating over the list they covered the newest running block's own Stop.)
- What else has no other home floats in the **pane's corner** (`PaneCorner.svelte`, `pane-corner.ts`): the top
  corner with the entry at the bottom, the bottom corner with it at the top — always away from the newest output. It
  is a zero-height sticky anchor in the scroller, always mounted (the scroller's stick-to-bottom reads a child coming
  and going as new output), so it takes no room in the list, and it fades while the output under it scrolls (not
  while the pointer or the keyboard is on it, nor while a command in it asks before it runs). It carries the undo offer
  for the last move, the commands waiting for a machine, and the full live list. What needs you is not there: those
  buttons stand for as long as the question does, and over a list too short to scroll they covered the first blocks'
  own buttons. They are in the console's header. `Ctrl+Alt+L` (a focused terminal keeps that key) focuses the first of them, or the corner when nothing
  needs you (the live list opens when nothing else is showing); `←` / `→` move, `Esc` goes back to the entry.
- An error that needs attention tints the bar itself: a failed command or folder change (its line inside the bar), a
  connect that failed. A host that needs setup shows its setup card at the top of the output area.
- With the entry at the top, the pane's headers (title, console header, notices) stay above the entry.

**Moving** an inline terminal out of the CLI — Dock, Move to a desktop, or dragging its grip to a pane (the existing
`dockTerminal`, `moveTerminal`, `liftTerminal`) — records the move with the daemon (`recordConsoleMove`) and leaves a
trail:

1. Nothing in the output. The item stays in the console's live list (below) while it runs, under where it is now, with
   `Go to` and `Bring back`. Bring back is the existing merge (`mergeTile`): it works while the terminal is on this
   desktop and the CLI holds its session. A block's × docks it, and records the move the same way.
2. Its row stays in the live list with its new place.
3. `Undo` in the pane's corner for 10 s, and `Ctrl+Alt+Z` from anywhere in that time.

## One CLI per desktop in the window

- The CLI has no `✕`, no Dock button and no grip, and no `Move to`: its `⋯` offers **Close desktop** (detach, as the
  tab's close) and **Shut down desktop…** (the existing confirmed shutdown). It can still be split beside, zoomed and
  resized.
- The arrow beside **Split right** and **Split down** in any pane's header chooses what starts in the new pane: a terminal,
  Claude or Codex, to the right or below, on the pane's machine and in its folder. Claude and Codex start as their
  command-line programs in a terminal. A plain click on a split button opens a terminal.
- **New process** (`Shift+Alt+N`, or **New terminal** in the leader menu) opens a terminal pane to the right of
  the CLI running `pwsh` on the CLI's target machine, in the folder the CLI's shell there is in — never a second
  console. If there is no CLI yet, it opens the Connection picker.
- `/wsl [distro]` and `/workspace user@host` add the machine to the CLI and target it, instead of opening a shell tab.
  Against a daemon without console ops they open a tab, as before.
- Extra shells from before the migration stay as panes with their own minimal entry (see above).

## A new desktop asks only for a name

`Ctrl+T` and `Ctrl+Shift+N` make the desktop at once — the tab appears and is active, and its CLI starts on this
computer with its default shell — then a small prompt asks for a name, with the default (`Desktop 5`) as the
placeholder. Enter names it (trimmed, at most 60 characters; a name another desktop uses is accepted). Empty, Esc or
a click elsewhere keeps the default. Either way the keyboard then goes to the new CLI's entry, so nothing typed into
the prompt can become a command. The wire is the existing `desktop:create` followed by `desktop:rename`.

## Commands that outlive their window, and leases

Accepted commands are the daemon's. After a reload, or in a second window, the CLI reads its rows back
(`consoleRead`) and its move records with them:

- A `waiting` row shows as `◌ cmd · waiting for build-a` in the pane's corner and runs once its machine's shell is up. Before it runs, the
  window takes a **lease** (`consoleClaim` `waiting → dispatching`, 60 s), then marks it `started` — so two windows
  never run one row.
- A lease that ends without word reads `unknown` (`state unknown: it may have run · Dismiss`): it is never run again by
  itself.
- A row accepted more than ten minutes ago asks first: `Still run? accepted 2h ago · Run · Cancel`.
- A moved terminal that exits leaves the live list by itself, and its record goes (`forgetConsoleMove`). A record an
  older window left ended is dropped when it is read.
- The daemon refuses to move the desktop's CLI to another desktop (`reason: cli-not-movable`).

## Clearing

`clear`, `cls`, `Clear-Host` and `Ctrl+L` remove the console's finished output for good, on every machine its list shows;
a finished block's `✕` (or `X` on the block cursor) removes that one. The hosts delete it (`sm.clearOutput`), so it does
not come back with a reload, a restart of the session server, or in another window. Nothing that runs is ended: a live
terminal goes to the dock, and a command running on the shell stays where it is. What was typed is kept: `↑` and `Ctrl+R`
still find the commands. When a host could not delete its copy, a notice says the output may come back.
The states are in [console-clear](../states/console-clear.md).

## Entry extras

- **History follows the target.** `↑` / `↓` recall only the effective target's commands; for another machine, the
  commands the CLI ran there. With text typed, `↑` / `↓` find the entries starting with it, and `Ctrl+R` opens bash's
  inline reverse search; both search the effective target's session history (`sm.historySearch`, ps-bash's
  `HistorySearch`), the same history `!!` expands against and `history` prints.
- **`@` completion.** From two characters, `@bu` shows a ghost of the machine's label; `Tab` takes it.
- **Path completion in bash mode.** `Tab` on a path completes it as bash does (ps-bash's `BashPathCompletion`, answered
  by the daemon from the session's cwd, so it works while a command runs): any argument, a redirect target, `~` and
  `~/x`; `my\ dir` escaped (or kept in the quote you opened); `/` after a directory, a space after a file. One match goes
  straight in; several insert what they share and open the list. Command names, flags and variables still complete
  through the runspace, as in PowerShell mode.
- **`Ctrl+Enter`** runs the line as a terminal in a new pane to the right, on the effective target, accepted in the
  CLI's order (`place: pane-right`). On a line an [enhanced command](enhanced-commands.md) covers, it runs the standard
  command in place instead.
- **`Ctrl+Shift+Enter`** always runs the line in a new pane to the right, also when an enhanced command covers it. With an
  empty line it does nothing.
- **PsBash check.** With `ps-bash` and another machine as the target, Enter first asks that machine's session whether
  PsBash loaded (`bashMode:status`); if it did not: `PsBash didn't load on buildhost1. Run this as pwsh · Cancel`.
- **The home shell** is the CLI's own runspace; `exit` does not end it (the host ignores `SetShouldExit`), and a shell
  lost to a daemon restart comes back through the recovered-transcript path, history kept.

## Its icon and name

`ConsoleIcon.svelte` draws the console wherever it is listed or headed: the sidebar (every lens and the filter), the dock's
cards and icons, the pane's header and tab, Go to, the desktop overview and the phone. It is a prompt sign
on a tile of its own. Only the row with role `cli` wears it: a machine shell and any terminal show a boxed
prompt or their own letters. Its state, or that its machine is connecting or not connected, is a small still badge on that icon (`consoleBadge` in `console-face.ts`) and never
takes the sign's place: needs you, disconnected, failed or ended first, then connecting, then working; at rest there is none.

It is called `Console` everywhere, with the machine its next command runs on (`console-identity.ts`), also for a screen
reader, and it cannot be renamed. It is listed first on its desktop.

## The console header, the full live list, and the running box

- A 28 px header sits above the CLI's list: `›_ Console · buildhost2 · buildhost3 · 4 live · 1 needs you · ⋯`. Up to three
  machine labels, the target first, then `+N machines`. The count opens the full live list. After it
  comes a button for each item that needs you (amber; up to three as the row has room, the rest `+N`), going to
  its item wherever it moved. With `Live` on it says
  `Live · 9 finished hidden · Show all`. Under 760 px wide the count says only `4 live` and the filter only `Show all` (`All` under 340 px),
  so the ⋯ stays in the pane. Its `⋯` holds: the filter, `Undo last move` while it stands, `Stop all…` (asks first), and — against a daemon without console ops — the
  notice `This machine's BeagleTerm is older: commands to other machines open as tabs.`
- **The full live list** (the header's count, the leader menu's pane group, *Running from console*, or `Ctrl+Alt+L` when
  nothing needs you and the corner shows no button; it
  opens in the pane's corner and takes the keyboard): everything the console started that is running, grouped by where
  it is — *In this console*, *Docked*, *In another pane or desktop*. Each row has the project, the session's title or
  its agent (never the line that started it: that is the tooltip), its state and last sign of life, `Go to`, `Bring back`
  for one that moved, and `Stop` for one still here, which asks inline for an interactive terminal. Only running work is
  listed and counted: what ends is gone from the list, and with nothing running the count is not drawn.
- **The running box.** While other live items exist, a running command's tail is capped at 12 lines (6 with the entry
  at the top) in a box of fixed height from its start, so streaming never reflows what is around it; `Show all lines`
  lifts the cap.
- **Card sizes.** An interactive card (an inline terminal) is as tall as its terminal while it is the only live item;
  with others live, the focused card (the one last focused, else the newest) is a window of 60 % of the list's view (at
  least 12 rows) and every other card a 3-line glance of its last drawn rows (`console-cards.ts`). A card that needs
  you is never a glance. A size is a WINDOW, never a resize: the terminal's container is pinned at its height, the
  card clips it and slides it up so the last drawn row and the cursor are at the bottom (`cardWindow`), so focusing
  another card never sends a running program a resize. A full-screen program (the alternate screen) is one frame drawn
  from its top row, so its focused card is its whole screen, not 60 %: a window onto the frame's bottom cut off its
  title with nothing to scroll back to (Claude Code's /usage). Its glance is still its last 3 rows. A click or focus on a glance brings it to the front. Dragging
  a card's bottom edge or `⋯ → Fill the console` takes it out of the sizing (it stays as the user sized it).
- **Needs you in place.** An inline terminal that needs you gets the amber bar and outline and is never auto-collapsed
  while it does.
- **Entry at the top.** A `ResizeObserver` keeps the list anchored at the top through every height change while the
  reader is there; scrolled away, the browser's scroll anchoring keeps their place.

## Moving by keyboard, and making desktops

- **`m`** on a focused block, or **`Ctrl+Alt+M`** from anywhere (an inline terminal included), opens `Move to` for the
  focused (else the newest) live inline terminal: `New pane right (r)`, `New pane below (b)`, `Dock (d)`,
  `Desktop "<name>" (1–9)`, `New desktop (n)`. Each leaves the stub and the undo offer described above.
- **Drop targets.** A terminal carried by its grip out of the console — or a tile of this desktop dragged while the
  console is on screen — brings up four big targets, `Pane right · Pane below · Dock · New desktop` (120×44 px,
  labelled; `ConsoleDropBar`): with a mouse a bar on the console's edge opposite the entry, in touch mode a row beside
  the lifted item's slot (2×2 when narrow). Hovering one lights only it (they are process-drag zones checked before
  the panes and the dock). The lifted block's slot is dimmed, `Release here or press Esc to leave it` — a release there
  is a cancel. **Dropping a tile on the console's list** (its middle; the edges still split its pane) brings back a
  tile this console started — the console shows `Back into this console` — through the same `Bring back`; any other tile
  is refused with `Started by another shell: it can go to a pane, the dock or a desktop` while the console is alone
  (in a split the middle keeps its swap). **`New pane below`** (menu, `b`, the bar) is a real split of the console's
  pane under it, and `New pane right` one to its right (desktop-panes `movePane`, tmux join-pane). Each leaves the stub
  and the undo offer.
- **Whatever asks for a shell on a desktop that has its console adds a machine to it** (`openInConsole`): a new tab, a
  connect to a host, a profile, an attached session. An attached session on a machine the console already has a shell
  on is refused with that reason. An older daemon, without console ops, gets a desktop of its own for it.
- **The rail's `+`** makes a desktop at once with the name prompt, like `Ctrl+T`. The connection picker it used to
  open is reached from the target dialog's `Connect to another machine…`.
- **The Connection picker adds to the current console.** A host typed into the Host box, a saved SSH or WSL profile, a
  suggested host or a Recent entry joins the current desktop's console as a machine (`desktop:addMachineShell`, the
  path `/wsl`, `/workspace` and *Other machines* take — `console-add.ts`) and becomes its target; Enter on the empty
  box targets this computer. A profile connects through the profile (`profile:connect {into: "console"}` validates it
  and records it under Recent; the reply opens no tab). No desktop and no tab are made. A profile with no session
  server behind it (Docker, PowerShell remoting), or a desktop whose daemon has no console ops, gets a desktop of its
  own, with its own console.
- **Connecting, failed, cancelled** are the machine's states, shown where the console's machines are: the target
  button (turning arc, `⊘`) and the machine's row in the target dialog — `connecting… · will start in ~ · Cancel`,
  `⊘ cancelled · Retry`, `⊘ couldn't connect · Retry · Test connection` (the error is the row's tooltip). The console's own machine has Retry
  whenever it is not connected. One machine is one entry, with or without the default port in its key.
  Cancel asks
  the transport to stop (`workspace:cancel`) and settles the row at once, so its waiting commands fail and nothing runs
  later or elsewhere; a connect that lands after a Cancel is ended, not kept. A connect that fails on its own also
  raises the `Connection failed` toast (and, for a typed host, opens the connection test, as the tab did). It also
  writes one entry in the output with the reason and Edit, Retry and Back to a connected machine, and the line goes
  back to the machine it was on (`setConsoleTarget` with `ifTarget`), unless something is typed on it or another
  machine was chosen since: what is typed for one machine never runs on another by itself. Cancel on
  a profile in the picker cancels the console machine connecting there too. Re-adding a failed machine connects it
  again. Programmatic paths that name a desktop on a host — `?auto-session=wsl://…`, `bctl desktop new --host`,
  a host row's `New desktop on …` — still make that desktop.

A page opened with a local `?auto-session` uses (and connects) the desktop's console when the desktop has one,
leaving in front whatever was in front; only a desktop without a console gets a new shell. A remote `?auto-session=wsl://…` opens that
machine's desktop: the open one whose console is on it, else the active one while it has no console, else a new one.
A new one whose connect fails is removed again, and the toast says why.
