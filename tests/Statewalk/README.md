# Model-based state tests for the daemon (statewalk, run by testwalk)

Small models of the daemon's lifecycles, checked and driven by statewalk (a private .NET tool for now) and run
by testwalk as the `models` tier of `testwalk.kdl` at the repository root. Each model names the states a client
can tell apart, the actions between them, the refusals and their codes. statewalk proves the model sound (its
own search, and TLC as a second opinion), generates a scenario per transition, per pair of transitions and per
reachable world with refusals to probe, and runs them against the daemon's own handlers built from this
checkout, comparing state and data after every step.

```
fleet-run -- testwalk --tier models        # build the driver, generate the scenarios, check and run every model
fleet-run -- testwalk --tier models-tlc    # TLC on every model (docker: the container is --rm, --network none, labelled)
testwalk --tier models --select mailbox    # one model's checks and scenarios (ids match by substring)
```

testwalk prints one JSON verdict line (`pass`, `fail`, `unreadable`, …) and writes each generation, model check and
scenario as a JUnit test (`gen <model>`, `check <model>`, `run <model> > <scenario>`); a scenario statewalk could not
check is a skip. A failed scenario's finding carries statewalk's expected/observed table and the shortest path that
reproduces it, and statewalk's coverage (`statewalk-coverage-<line>.json`) is copied with the tier's reports to
the directory `WORKTRACK_TEST_REPORTS` names, when it is set. A selection must name the model (`mailbox`), not
`run <model>`: that would leave out the `gen` node whose scenarios the run reads, and the tier clears them first. A
driver fault ends only its own node or scenario: the rest run, what it kept from running is listed `NOT RUN`, and
with no product failure the tier is `unreadable`, never a verdict on the product. The `models` tier's own `build`
nodes build the driver (into its own `bin/Release`) and its `statewalk gen` nodes generate the scenarios into
`.statewalk/features/<model>` (gitignored) on every run, so they never drift from a model's edit; both run only when
the tier does, so `models-tlc` (and any tier added later) builds none of it. Needs dotnet, statewalk and testwalk;
it is not part of `tman gate` or CI.

| model | what it holds the daemon to |
|---|---|
| `lease.kdl` | a lease on runner-a (kind e2e, capacity 1): held at once or queued behind the holder; renewed; ended by its holder (`released`), by the user from the window (`released-by-user`), by its holder's exit (`holder-exited`) or by nobody renewing it within the TTL (`expired`); the waiter gets runner-a when the holder's lease ends, however it ends; runner-a's held list always counts the held leases. Refused: `not-found` for an ended lease, `not-yours` for another terminal, `no-identity` for a window acting as a holder |
| `overuse.kdl` | an over-use incident: told the agent; its answers (finishing, fixed-future, restarting, killed, needs-user); the user asked only for needs-user, no reply in 5 minutes, killed but still over 5 minutes later, or severe (at once, with or without an agent); watched without asking when nobody can be told; the user's Kill / Let it finish; ended. Refused: `no-incident` for an id nothing issued, `no-question` for an answer with no open question |
| `mailbox.kdl` | a lead terminal mails a Claude Code mate: queued, read by `msg.recv` (everything waiting) or acked one at a time; `msg.waiting`'s unread count; the idle ping — typed at once when mail arrives at an idle agent, else when it next becomes idle, once per batch, owed again only after a new message or a read or ack that leaves mail unread; the agent titling itself from the ping line never renames the terminal (`msg.directory`'s name keeps the last real title). Refused: `not-you` for another terminal naming the mate's mailbox, `not-queued` (the driver's word for `msg.ack` answering `acked: 0`) for a message not waiting |
| `mailbox-ids.kdl` (checked only) | message ids across daemon lifetimes: a question minted by one daemon, a live upgrade, a note minted by the next; an answer by `replyTo` alone reaches the asker or is refused (`no-recipient`), never whoever sent the new daemon's message of the same number. `unprotected/mailbox-ids-sequential.kdl` (ids `m1, m2, …` from every daemon) must fail it; `MessageRpcTests` and `ProcessMailboxesTests` drive the interleaving through two real stores |
| `program-status.kdl` | Claude Code's child status records under a shell (OSC 7501): its Stop hook closes the records of tasks that ended, and every working one when it speaks the records' ids, keeping blocked ones unless named; a working record unrenewed for 12 h goes unless the last Stop vouched for its task (blocked and done never age); the agent quitting drops working, blocked and idle records and keeps done; after a Stop with a task still running the turn reads phase `background` until a new turn. Refused: `not-you` for another terminal's hook, `no-identity` for one with no token |
| `desktops.kdl` | a daemon's desktops (`keepsAWindowTab: false`): created; closed = detached, its row kept with `detachedAt`, a repeat close or an unknown id changing nothing; reattached back as a tab; shut down, its row forgotten; closing or shutting down the last attached desktop makes nothing in its place unless the window names the replacement it drew, which is made; the row count always equals the desktops the model holds. Refused: `already-attached` and `unknown` (the driver's words for `desktop.reattach`'s `reattached: false` with `known` true or false) |

## The driver

`BeagleTerm.Statewalk.Driver` speaks statewalk's driver protocol v1 itself (no Statewalk.DriverKit, so the repo
needs nothing from outside nuget.org). It is a **test host**: it runs the daemon's own handlers in its own
process and sends them the JSON-RPC requests `beaglectl` and the MCP tools send. That is what makes the clock
movable: a lease's 2-minute TTL, the over-use check's 60-second debounce and 5-minute escalation, and a status
record's 12-hour age bound run on a `FakeTimeProvider`, and a run's thousands of scenarios take seconds. A
daemon process has no test clock a client can move. The model's fixture picks the host:

- `runner-a-e2e` (`Fleet/LeaseDriver`): `FleetRpcHandler` over a `FleetLeaseTable` with one resource.
- `runner-a-one-run` (`Fleet/OveruseDriver`): the over-use check behind `FleetRpcHandler`, over a fake tman
  (`OveruseDriver.Snapshot`): runner-a with one run whose tree burns the cores and holds the memory the scenario
  sets, polled every 15 s of test time.
- `lead-and-claude-mate` (`Mailbox/MailboxDriver`): `MessageRpcHandler` over a `ProcessRpcHandler` holding two
  terminals (a bash lead, a claude mate) and the activity tick (`ActivityPublisher.Poll`) that drives the ping.
- `daemon-no-desktops` (`Desktops/DesktopsDriver`): `DesktopRpcHandler` over a `LayoutService` built as the
  daemon builds it, on a `desktops.db` in the run's temp directory.
- `claude-under-bash` (`Status/ProgramStatusDriver`): one bash terminal whose process table, as the daemon reads
  it, has claude under it; the terminal and `process.listActivity` read the test clock
  (`ManagedProcess.StatusClock`, `ProcessRpcHandler.ActivityClock`).

Common to all:

- Isolation: every reset is a fresh handler, table, clock and temp directory; the process sets
  `BEAGLETERM_INSTANCE=statewalk`, its own `BEAGLE_SERVER_LOG`, and a `BEAGLE_PATHS_FILE` that does not
  exist. It opens no socket, so it cannot reach a running daemon, the user's desktops or any machine. A terminal
  is a `FeedPty`: no program, no OS process; what its program prints is fed, what the daemon types is kept.
- Identity: each terminal is a process id with a token minted by `ProcessTokens`, exactly as the daemon
  mints one per terminal; the window is a connection that declares `window: true`.
- Environment actions are the one place a driver reaches past the RPC surface, and each driver's summary
  lists them: the clock, a terminal exiting, the fake tman's readings, the user's answer to a daemon question,
  what a terminal's program prints (OSC 2 titles, OSC 7501 records), the process table under a shell, and the
  pings counted on the mate's terminal.

`FleetAllocations.UseOveruse` is the one product seam the fleet driver needs (it wires an over-use check built
on another host so that `fleet.overuseReply` reaches it); the program-status driver needs the two clocks above.

## Not covered

Fleet: `beaglectl`'s own argument handling and the window relay (a lease or reply forwarded from another host's
daemon); a kind target over several resources and capacity above 1; FIFO among more than one waiter; the
`whileConnected` tie of a waiting lease; leases restored after the owner's restart; reservations; a raised
booking, a busy agent's mailbox and nudge, an agent on another host, nested runs and unattributed load.

Mailbox: `noPing` messages, typed and when-ready messages, the user's unsent line (the ping waits for it, then
skips), a mate that exits (its mailbox is dropped), broadcast and remote addresses, peek and render "agent".

Program status: a root record (its app is what children inherit; here they carry their own), two tasks
vouched for at once, a vouched task that changes its record before the next Stop, a blocked record while the
turn is in the background, the aliases (OSC 9;4, BeagleState), capacity eviction, a full reset and the shell's
prompt mark, an agent that comes back after quitting.

Desktops: work on a desktop (processes and session attachments, which shutdown ends first:
`DesktopShutdownRpcTests`), `expected` and `force` on shutdown, the active desktop, a tmux window's desktop that
closes with its last pane, renames and order, the window's own copy (`keepsAWindowTab: true`) and forwarding.
