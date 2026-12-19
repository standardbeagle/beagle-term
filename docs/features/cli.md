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
| Which row is the desktop's CLI | `CliRoles` in the daemon's `LayoutService` | `role` on each process row: `cli`, `extra-shell`, `machine-shell` |
| The CLI's machines, their sticky numbers, its target and shell | the CLI's row (`console_json`) | `console` on the CLI's process row |
| The one cross-machine order of commands | `desktop.consoleAccept` (`console_queue`, `console_next_seq`) | `seq` on the accepted row and on the command's history entry |
| Where a moved item is | `desktop.recordConsoleMove` (`console_moved`) | move records |

## The CLI on each desktop (migration 22)

`LayoutService.Load` assigns the CLI once per desktop (`CliRoles.Assign`), and never deletes, stops or merges
anything:

1. A console is a `powershell` row that is not another console's machine shell.
2. If one console is marked `is_cli`, it is the CLI. If several are (a cross-host move from an older build), the one
   earliest in the desktop's process order keeps the mark and the others become extra shells; the demotion is
   logged.
3. If none is marked, the first console in process order (the leftmost tab) is marked. Once a row is marked this
   never picks again, so reordering tabs later does not move the CLI.
4. Every other console is an **extra shell**: a pane that keeps its session, history and running work.
5. A desktop with no console reports `needsCli`, and restore makes a fresh CLI on this computer's default shell.

A new desktop's first shell is its CLI as it is added. A re-add from the window (a rename, a move) never clears the
mark.

## Machine shells

A machine shell is an ordinary shell row on another machine, marked `console_of = <CLI id>`, that is never drawn as
a tab. The CLI's home machine (where it was opened) is number 1 and is the CLI's own shell.

| Op (`desktop.{op}` on the daemon, `desktop:{op}` from the window) | Does |
|---|---|
| `ensureConsole {consoleId, homeHostKey, shell?}` | Makes the CLI's settings on first use, seeding the shell from the window's old per-desktop choice. |
| `addMachineShell {consoleId, homeHostKey, hostKey, process, target?}` | Adds the machine with the next sticky number and its shell row, and targets it. Idempotent per machine: two quick adds answer one shell. |
| `closeMachineShell {consoleId, hostKey}` | The user's own act. Retires the number (it leaves a gap), forgets the shell row, cancels the machine's waiting commands, and answers the row so the window ends its session. The home machine cannot be closed. |
| `setConsoleTarget {consoleId, homeHostKey, hostKey?, shell?}` | Sets the sticky target and the shell (`pwsh` or `ps-bash`). |
| `foldIntoCli {processId, homeHostKey, hostKey}` | Makes an extra shell the CLI's shell for its machine (same session, nothing restarts). Refused (`machine-taken`) when the CLI already has a shell there. |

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
