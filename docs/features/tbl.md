# `tbl`: command output as a table beside the prompt

In a PowerShell terminal that BeagleTerm starts, end a command with `| tbl`:

```powershell
Get-Process | tbl                         # a table beside the terminal; click a heading to sort
Get-Service | tbl -PassThru | Stop-Service   # tick rows, press Use ticked rows: those services go on down the pipeline
```

`tbl` is short for `Show-BeagleTable`. Use `-Title` to name the table and `-Name` to keep a second table beside the first;
reusing a name replaces that table. It works in PowerShell 7 and Windows PowerShell 5.1, on this computer and on a WSL or SSH
host running BeagleTerm's session server. It works only in PowerShell terminals that BeagleTerm starts.

**What leaves the session:** Only text leaves the PowerShell session: column headings, cell text, numeric sort values, and row
numbers. The original objects stay in the PowerShell session, and `-PassThru` returns those same objects. For a hashtable or
other dictionary, `tbl` shows one row per entry, and `-PassThru` returns the ticked entries (`DictionaryEntry` objects with a
key and a value), not the dictionary. The table title is
the first command's name only, never its arguments. Columns match PowerShell's table view for the type. If the type has no table view,
`tbl` uses its default properties. If it has no default properties, `tbl` uses all its properties.

## Where it lives

| Piece | File |
|---|---|
| Module (one assembly for 5.1 and 7) | `src/BeagleTerm.Tbl` |
| Loading the module into terminals started by the session server | `src/BeagleTerm.SessionServer/PromptTable.cs` |
| Commands the module runs: `bctl widget publish --prompt`, `bctl widget pick` | `tools/bctl/widget_cli.go`, `tools/bctl/widget_pick.go` |
| Waiting for ticked rows | `src/BeagleTerm.SessionServer/Surfaces/SurfaceStore.Picks.cs`, `SurfaceRpcHandler.Picks.cs` |
| Table UI | `src/BeagleTerm.Frontend/src/lib/components/surfaces/SurfaceTable.svelte` |

The table is a [published widget](surfaces.md#published-widgets) of the terminal, with the same owner rule and limits. The
module runs the `bctl` from its own installation. `bctl` authenticates the terminal with the token it inherits; the module
never reads the token.

## How the command is loaded

When a terminal starts as plain `pwsh` or `powershell` (with at most `-NoLogo`), BeagleTerm starts it with `-NoExit -Command`
and a single import command, which PowerShell runs after the user's profile. No profile file or execution policy is modified.
Because PowerShell omits its startup banner when given a command, these terminals start without a banner.

- A command line with any other argument starts exactly as given, without `tbl`.
- If the user already has a `tbl` (an alias, a function, or on Windows a program), theirs keeps the name. A notice appears
  once explaining that BeagleTerm's command is available as `Show-BeagleTable`. A `tbl` inside a module that is not yet
  imported is not detected.
- If the module fails to load, a notice appears once with PowerShell's reason, and the prompt still works. Because the
  assembly is not signed yet, a machine that enforces signed code (Constrained Language Mode) refuses it.
- The module loads from a copy in `<program copies>/tbl`, named for its contents. A running shell holds its loaded file open,
  which on Windows would block an upgrade from replacing the installation. Copies that no shell is using are removed on the
  next start.
- **Turn it off:** Settings > Add-ons > `tbl`, per host. Terminals started afterward do not load `tbl`.

## Waiting for ticked rows

`-PassThru` waits until the user presses *Use ticked rows*. The session server alone decides whether the wait is still active.
The wait's states are in [tbl-pick](../states/tbl-pick.md), generated from the model the session server is tested against.

    surface.publish    {name, document, pick: true}                        → {surface: {pick: {id, state}}, window}
    surface.waitPick   {name, pickId, window?, waitMs}                     → {state, rows?, reason?, window}
    surface.cancelPick {name, pickId}                                      → {cancelled}
    surface.usePick    {ownerProcessId, id, pickId, rows}   (window only)  → {used}

- Ctrl+C ends the wait immediately. Closing the table or the desktop also ends it and returns nothing. The first event to
  end the wait determines the result.
- Closing a window does not end the wait. The prompt says that the wait is still active and reports when a window is back.
  If no window is open when the command starts, the command reports this and does not wait.
- A live upgrade preserves the wait. If the session server restarts, the new session server never held the wait.
  The prompt reports that the table is gone, and the command returns nothing.
- If the waiting program is killed, no program is left to receive the result. The wait ends 45 seconds later, and the
  *Use ticked rows* button stays visible but is disabled.
- Ticks belong to the window until *Use ticked rows* is pressed. A page reload clears the ticks, but the wait stays active.

If a desktop is recorded on another host's session server, closing that desktop does not end active waits for its terminals
on this host.

## Limits

A table holds at most 500 rows, 24 columns, 500 characters per cell, and 240 KiB total. When data is left out, the line below
the table states how much. Every cell is rendered as text regardless of its contents; control characters and terminal colors
are removed.
