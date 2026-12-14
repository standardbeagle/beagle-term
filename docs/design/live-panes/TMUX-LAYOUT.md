# Tmux layout in BeagleTerm's fake tmux

Status: implemented. Code: `tools/beaglectl/tmux.go`, `tmux_layout.go` (the shim);
`src/BeagleTerm.SessionServer/PaneRegistry.cs`, `ProcessRpcHandler.Panes.cs` (the daemon);
`src/BeagleTerm.Frontend/src/lib/utils/pane-layout.ts`, `stores/desktop-panes.ts`, `stores/tmux-panes.ts`,
`components/Terminal.svelte` (the window).

## The problem

The user asked for a desktop of panes showing performance stats for every machine in the fleet, and
then said "I don't see 6 htops". The script was ordinary tmux:

    tmux new-window -n fleet htop
    for h in web db cache q1 q2; do tmux split-window -t fleet "ssh -tt $h htop"; tmux select-pane -T $h; done
    tmux select-layout -t fleet tiled

The fake tmux answered every one of those commands, and the result was still wrong:

- `new-window` behaved like `split-window`.
- A desktop showed at most two terminals side by side, so the other four became taskbar tabs.
- `select-layout` and `resize-pane` did nothing.
- The titles all landed on the pane that ran the script.

## The model

| tmux        | BeagleTerm                                                                      |
|-------------|---------------------------------------------------------------------------------|
| session     | the tree of windows opened from one terminal (`PaneRegistry.RootWindow`)        |
| window `@N` | a **desktop** (`new-window`, `new-session -d`, `break-pane` make one)           |
| pane `%N`   | a desktop process, shown as a leaf of the desktop's pane tree                   |
| layout      | the desktop's `PaneLayout` tree (`pane-layout.ts`), persisted daemon-side       |

### Who owns what

**The daemon owns identity.** It owns pane numbers, which window each pane is in, window names, the
desktop behind a window, the active pane of each window, and each session's current window.

**The window owns geometry.** A desktop's pane tree is shown and resized in the GUI. It is saved with
the desktop, on its host, as a desktop attachment with kind `panes`, id `panes:<desktopId>` and
payload `{layout}`. That kind is not a session kind, so restore needs no verification and the schema
needs no change. It survives a reload and a detach/reattach. Shutting the desktop down drops it with
the desktop's other rows.

**The daemon validates, the window lays out.** Layout commands are checked in the daemon (op, layout
name, direction, axis, pane exists) and relayed to whichever window holds the pane, as
`process.paneLayout`. So a bad layout name fails in the shim the way tmux fails, and the tree has one
writer.

### The pane tree

A leaf is a process id. A split has a `dir` (`h` = side by side, `v` = stacked) and `sizes`
(fractions that sum to 1). It works like tmux:

- `split-window -h|-v -b -f -p N -l N|N%` splits the target pane. The new pane's share is `-p`/`-l`;
  the shim converts `-l` in cells to a percentage of the target, using the target's size from
  `pane.list`.
  - A split in the same direction as the parent joins the parent as a sibling and takes its share
    from the target.
  - `-f` splits the whole window.
- `select-layout` rebuilds the tree from the panes in reading order:
  - `tiled` is a near-square grid: `tiledGrid(n)` gives the columns, and the rows are even.
  - `even-horizontal` and `even-vertical` are single splits.
  - `main-vertical` and `main-horizontal` put the first pane on one side and stack the rest.
  - Unique prefixes work, as in tmux (`even-h`). Custom layout strings are refused.
- `resize-pane`:
  - `-L/R/U/D n` moves the nearest border in that direction by n cells. The GUI converts cells using
    the pane's size, which the daemon sends with the op.
  - `-x/-y N|N%` sets the pane's share.
  - `-Z` toggles zoom: one pane over the whole area, and the tree is kept.
- `swap-pane -s -t | -D | -U` swaps two leaves.
- `select-pane -t`, `-L/R/U/D` move the keyboard. `select-pane -T` sets the title shown in the pane
  header.
- `join-pane -s -t` (and `move-pane`) moves a pane into the target's window, split beside the target.
  `break-pane` moves a pane out to a window and desktop of its own. Its terminal keeps running and is
  re-homed (`desktop:addProcess`).
- `rename-window` and `new-window -n` name a window, and the name is a target from then on
  (`-t fleet`).
- `list-windows` lists every window with a live pane: its name (its own, else its desktop's, else its
  program's), its pane count, and whether it is current.

**Caps.** A desktop's tree holds at most `MAX_PANES` (12) leaves. Past that, a new pane is a taskbar
tab, exactly as before, still running and drivable. Terminals in panes draw with WebGL under a
page-wide budget, `MAX_GPU_CONTEXTS` (12, under Chromium's ~16) in `gpu-renderer.ts`. A terminal that
finds the budget spent uses the DOM renderer, and the first context handed back goes to the
longest-waiting terminal.

### Rendering

The tree is shown only when it has 2+ leaves and the desktop's foreground process is one of them.
Foregrounding a process outside the tree shows that process alone and keeps the tree for later.

`rects(layout)` gives one box per pane, as fractions. Terminal.svelte renders each box as an
absolutely positioned `.pane-col`, keyed by process id, so a relayout moves boxes and never remounts
a terminal. A zoomed-out pane stays mounted (`display: none`).

Borders are `handles(layout)`:

- dragging one calls `moveBorder` (clamped to `MIN_SHARE`) and saves when the drag is released;
- arrow keys on a focused border nudge it by 5%.

A live PTY in a pane fills it. Its block takes the full-size path (`fillsPane`) and is a flex column
down to the box's bottom edge, with no fixed height. xterm re-fits on a ResizeObserver of its own
container. The remainder under the last row is painted with the terminal theme's background
(`--pty-bg`), not the app's. `components/pty-fill.test.ts` pins this, after "the background is poking
out of the bottom of full docked panels".

## Windows are desktops

### `new-window`

`pane.newWindow` starts the terminal in the session manager of the asking pane and puts it in a window
of its own. It makes a desktop in the daemon's desktop store (`DesktopRpcHandler.CreateForWindow`,
within `MaxDesktops`).

It then tells the asking window with ONE notice, `process.windowOpened {desktop:{id,name}, pane,
sourceProcessId, detached}`. This is deliberately small and isolated: a general `desktop.changed`
broadcast is separate work and will subsume it. The frontend (`tmux-panes.ts` `windowOpened`) does
the rest:

1. It creates the desktop under the daemon's id (idempotent).
2. It adds the pane as its tile.
3. It makes the tab active only when the BeagleTerm window has focus and `-d` was not given.
   Otherwise it lights the tab through the attention store.

### `new-session`

`new-session -d` from inside BeagleTerm is the same thing, named by `-s`. An attached `new-session`
and bare `tmux` remain a person starting the real tmux.

### Before any GUI holds the window

A window made by `new-window` has no holder until the GUI attaches its pane. Notices about it, such as
a `split-window -t fleet` sent at once, go to the window it was opened from
(`PaneRegistry.OpenerOf`, followed by `WindowHolder`).

## "No -t" means the current pane

In tmux, a script that runs `new-window` and then `split-window` splits the new window. After a split,
the new pane is active, so a following `select-pane -T` titles it. The fleet script depends on both.

### Within one invocation

Commands chained with `;` follow the pane the last command opened or selected (`tmuxRun.current`).

### Across invocations

The daemon tracks each session's current window (`PaneRegistry.SetCurrent`). The current window is
set by:

- `new-window` without `-d`;
- `split-window` without `-d`, which also makes the new pane its window's active pane;
- `break-pane` without `-d`;
- `select-pane -t`.

When a command has no `-t`, the shim sends `~%N`, meaning "the current pane as seen from %N". The
daemon resolves that to the active pane of the session's current window, falling back to %N itself.

### Commands that keep the caller's pane

This applies only to commands that **act on the layout**: split, new-window, select-pane,
select-layout, resize, swap, break, join and rename. Reading commands (`display-message`,
`list-panes`, `send-keys`, `capture-pane`, `kill-pane`) with no `-t` still mean the caller's own pane.
That is what Claude Code's agent teams ask `display -p '#{pane_id}'` for, and a script that spawns
panes must not suddenly read or type into its newest teammate.

A consequence worth knowing: like tmux, `@N` now names the window's active pane, which after a split
without `-d` is the new pane. Agent teams pass `-d` and address panes by `%N`, so they are unaffected.

## A blank `-t` is refused where tmux accepts it

tmux reads `-t ""` as the current pane. BeagleTerm refuses it, with tmux's own words (`can't find pane: `),
for the commands that end a pane or type into one: `kill-pane`, `respawn-pane` and `send-keys`. A blank
target is nearly always an unset variable (`tmux kill-pane -t "$PANE"`), and the current pane is then one
nobody named. Every other command reads a blank `-t` as tmux does, and leaving `-t` out still means the
current pane everywhere.

## Refusals

Flags that cannot be honoured fail the way tmux reports a bad command, so a script finds out instead
of silently getting a different layout:

| Command                      | Error                                        |
|------------------------------|----------------------------------------------|
| `select-layout <string>`     | `invalid layout`                             |
| an ambiguous layout prefix   | `ambiguous layout`                           |
| `select-layout -E/-n/-o/-p`  | `-X: not supported by BeagleTerm's tmux`     |
| `select-pane -m/-M/-e/-d`    | same                                         |
| `resize-pane -M/-T`          | same                                         |
| `split-window -I`            | same                                         |
| `new-window -k/-S`           | same                                         |
| `break-pane -a/-b`           | same                                         |
| `swap-pane -Z`               | same                                         |
| `join-pane` without `-s`     | "no marked pane"                             |
| `break-pane` of a lone pane  | `can't break with only one pane`             |
| a bad size                   | `size is invalid` / `width is invalid` / `adjustment is invalid` |

The daemon refuses the same things on its side (`pane.layout`: `bad-op`, `bad-layout`,
`bad-direction`, `bad-axis`; `no-pane` for an unknown pane).

## RPCs

| method              | params                                                          | notifies                                |
|---------------------|-----------------------------------------------------------------|-----------------------------------------|
| `pane.split`        | `target, argv, cwd, dir, before, percent, full, detached`       | `process.paneOpened {…, split}`         |
| `pane.newWindow`    | `target, argv, cwd, name, detached`                             | `process.windowOpened {desktop, pane}`  |
| `pane.break`        | `target, name, detached`                                        | `process.windowOpened {movedProcessId}` |
| `pane.join`         | `source, target, dir, before, percent, full`                    | `process.paneLayout {op:'join'}`        |
| `pane.layout`       | `target, op, layout / direction / cells / percent / axis / other` | `process.paneLayout`                  |
| `pane.renameWindow` | `target, name`                                                  |                                         |
| `pane.windows`      | `target`                                                        |                                         |

`pane.layout` ops are `select-layout`, `focus`, `select-dir`, `resize`, `resize-to`, `zoom` and
`swap`.

**Ordering** (`DispatchOrdering`):

- `newWindow` and `windows` are unordered, like `split` and `list`.
- `break`, `join`, `layout` and `renameWindow` are scoped to their target pane, alongside `kill`,
  `respawn` and `setTitle`.

**Forwarding.** The GUI forwards `process.paneLayout` and `process.windowOpened` as
`process:paneLayout` and `process:windowOpened` (`ProcessHandler`).

## Not done

- **Directional focus** (`select-pane -L/R/U/D`) is resolved in the window from the geometry it
  shows. The daemon's notion of the active pane follows `select-pane -t`, not directional moves.
- **`select-window`** does not switch desktops. Which desktop shows is the person's choice. A
  program's switch would yank the view away from what they are reading.
- **`kill-window`** and **`link-window`** are unchanged (`kill-window` is unknown).
