# `tbl`: a command's output as a table beside the prompt

In a PowerShell terminal BeagleTerm starts, end a command with `| tbl`:

```powershell
Get-Process | tbl                         # a table beside the terminal; click a heading to sort
Get-Service | tbl -PassThru | Stop-Service   # tick rows, press Use ticked rows: those services go on down the pipeline
```

`tbl` is short for `Show-BeagleTable`. `-Title` names the table, `-Name` keeps a second table beside the first (the same
name replaces it). It works in PowerShell 7 and in Windows PowerShell 5.1, on this computer and on a WSL or SSH host that
runs BeagleTerm's session server. It works in a BeagleTerm terminal only.

**What leaves the session** is text: column headings, cell text, numbers to sort by, and row numbers. The objects stay in the
PowerShell session; `-PassThru` returns those same objects. The table's title is the first command's name only, never its
arguments. The columns are the ones PowerShell's own table view of the type shows, else its default properties, else all.

## Where it lives

| Piece | File |
|---|---|
| The module (one assembly for 5.1 and 7) | `src/BeagleTerm.Tbl` |
| Loading it into the terminals the daemon starts | `src/BeagleTerm.SessionServer/PromptTable.cs` |
| What it runs: `bctl widget publish --prompt`, `bctl widget pick` | `tools/bctl/widget_cli.go`, `tools/bctl/widget_pick.go` |
| The wait for ticked rows | `src/BeagleTerm.SessionServer/Surfaces/SurfaceStore.Picks.cs`, `SurfaceRpcHandler.Picks.cs` |
| The table | `src/BeagleTerm.Frontend/src/lib/components/surfaces/SurfaceTable.svelte` |

The table is a [published widget](surfaces.md#published-widgets) of the terminal, with its owner rule and its limits. The
module starts the `bctl` of its install, which proves the terminal by the token it inherits; the module never reads the token.

## How the command gets there

A terminal started as plain `pwsh` or `powershell` (at most with `-NoLogo`) is started with `-NoExit -Command` and one
import, which PowerShell runs after the user's profile. No profile file and no execution policy is touched. PowerShell
prints no start banner when it is given a command, so such a terminal starts without one.

- A command line with any other argument is started exactly as given, without `tbl`.
- A `tbl` of the user's own (alias, function, or on Windows a program) keeps the name. BeagleTerm's is then `Show-BeagleTable`,
  and that is said once. One inside a module that is not imported yet is not seen.
- A module that does not load is said once, with PowerShell's reason, and the prompt works. The assembly is not signed yet,
  so a machine that enforces signed code (Constrained Language Mode) refuses it.
- The module is loaded from a copy under the data directory, named for its contents: a shell keeps the file it loaded open,
  which on Windows would stop an upgrade from replacing the install. Copies nothing runs from are removed at the next start.
- **Off**: Settings > Add-ons > `tbl`, per host. Terminals started from then on lack it.

## The wait for ticked rows

`-PassThru` waits until the user presses *Use ticked rows*. The daemon alone decides whether the wait still stands; its states
are in [tbl-pick](../states/tbl-pick.md), generated from the model the daemon is tested against.

    surface.publish    {name, document, pick: true}                        → {surface: {pick: {id, state}}, window}
    surface.waitPick   {name, pickId, window?, waitMs}                     → {state, rows?, reason?, window}
    surface.cancelPick {name, pickId}                                      → {cancelled}
    surface.usePick    {ownerProcessId, id, pickId, rows}   (window only)  → {used}

- Ctrl+C ends it at once. Closing the table or the desktop ends it, and nothing is returned. The first end wins.
- A window that closes does not end it: the prompt says so, and says when a window is back. With no window open at the start
  the command says so and does not wait.
- A live upgrade keeps it. A daemon that restarted never held it: the prompt says the table is gone, and returns nothing.
- A program that was killed leaves a wait nobody hears; it ends 45 s later, and the table stops offering its button.
- Ticks are the window's until the button is pressed: a page reload clears them, the wait stands.

Where a desktop is recorded on another host's daemon, closing it does not end the waits of its terminals here.

## Limits

500 rows, 24 columns, 500 characters a cell, and 240 KiB for the whole table. Whatever is left out, the line above the table
says how much. A cell is drawn as text, whatever is in it; control characters and terminal colours are removed.
