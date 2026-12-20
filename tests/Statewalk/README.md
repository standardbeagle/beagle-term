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
nodes build the driver (`-c Statewalk`, into its own `bin/Statewalk`) and its `statewalk gen` nodes generate the scenarios into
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
| `lease-takeover-race.kdl` | concurrent: a hub taking its lease table back after a restart, raced by the requests that waited for its address check (the holder's renew, a newcomer's lease). Every request waits for the take-over (`_taken`), so a renew of a lease the file gives back is never answered `not-found` and a newcomer never takes the machine from its restored holder |
| `lease-exit-race.kdl` | concurrent: a terminal asking for a lease while it exits (out of the process index, then ProcessGone). The handler asks the index again after the table took the request, so no lease is ever held for a gone holder |
| `lease-waiter-race.kdl` | concurrent: a waiter's place in line against the cleanup of the connection it redialled from. Untie-and-shorten and renew-and-tie are one lock each way, so a renewed waiter's long poll never watches its lease expire under it |
| `overuse-escalation-race.kdl` | concurrent: the over-use tick asking the user against the agent's reply and the user's Kill. The decision and the mark are one hold of the check's lock (a reply is seen, or answered `asked`), and a question's id is on the incident before the question is broadcast |
| `machine-poll-race.kdl` | concurrent: two overlapping polls of one machine and a hold tman admits between them. The later-started poll's picture wins, and a report printed before a hold's admission never ends it |
| `file-stage-race.kdl` | concurrent, check and TLC only (two processes): two daemons saving one fleet file during a live upgrade. Each stages under its own name, so the file is never a half-written stage |
| `activity-quiet.kdl` | when a working agent terminal is "quiet" (the window's "no output for a while", `ActivityQuiet`): never while its hooks say a tool call or a subagent runs (PreToolUse … PostToolUse, SubagentStart … SubagentStop), never at rest, and only after silence with nothing running — a hook is a sign of life that ends it. Its unprotected variant (`models/unprotected/`, never run) is the window's old rule, silence alone, which `statewalk check` shows calling a running tool stalled |
| `activity-hook-order.kdl` | an agent's hooks landing out of order (each is its own `bctl` on its own connection; `process.reportActivity` is unordered): PreToolUse, PostToolUse, Stop and SessionEnd, fired in that order, delivered in any. Each carries when it fired (`at`), and a hook that fired earlier never overwrites one that fired later — a late PostToolUse does not undo the Stop, a late start does not start a tool, nothing lands after SessionEnd. The unprotected variant stamps hooks on arrival, as before |
| `outcome-settle-race.kdl` | a read of an ended turn (`process.settleOutcome`) landing after the next turn ended: the settle names the outcome it read (`at`), so the newer one, which nobody has seen, stays in every Inbox. The unprotected variant settles whatever is there, as before |
| `leftover-reaper.kdl` (checked only) | a terminal's agent and what it leaves: its Monitor tail (a follower) and a server it started. The daemon notices either only once the agent has ended - being reparented to init is no evidence, a live Monitor's wrapper dies too - ends the tail after the grace (SIGTERM, then SIGKILL), and only reports the server: the user's Clean up ends it, Keep leaves it. `unprotected/leftover-reaper.kdl` notices by orphanhood and must fail `no-live-work-reaped`; `LeftoverRulesTests`, `LeftoverWatchTests` and `LeftoverReapLinuxTests` drive the cases through the rule, the watch and the real `/proc` |
| `host-connection.kdl` | the window's connection to a WSL or SSH host (`RemoteConnectionManagerBase`, not the daemon): dropped, tried in full for the ramp, then away and probed attach-only for as long as a pane needs the host; back without its session server; waiting on the user (a refused sign-in, something to install); stopped, disconnected or no longer needed; Reconnect now and opening a terminal from each, the window's own connects beside them, and an open still on its way when the user disconnects. A needed host is never just dropped, nothing unattended may do more than attach, and a host that waits on the user is not contacted. Refused: `detached-by-user` on a host the user disconnected, for the window's own connect and for an open sent before the press; one opened after it connects. The unprotected variant ends at the ramp, as before |
| `host-connection-ssh.kdl` | the same life for an SSH host, against `WorkspaceConnectionManager` itself: Reconnect now starts the full attempts over from every state, a live connection included, and is one connect after a disconnect, which forgets how the host was reached. Disconnect is the shared rule: connects are refused until Reconnect or the user opens something there |
| `host-stop-race.kdl` | concurrent: a quiet probe that finds its host as the user presses Disconnect, Stop trying or Reconnect now. The tab ends up saying what is true: a host the user left never reads connected. The unprotected variant does not look again once Connected has gone out, as before |
| `host-drop-race.kdl` | concurrent: a link that drops as the user presses Disconnect, between the dead connection leaving the registry and the reconnect loop starting. The host stays left and whoever waited on the link is told. The unprotected variant does nothing when it finds nothing to end, as before |
| `desktops.kdl` | a daemon's desktops (`keepsAWindowTab: false`): created; closed = detached, its row kept with `detachedAt`, a repeat close or an unknown id changing nothing; reattached back as a tab; shut down, its row forgotten; closing or shutting down the last attached desktop makes nothing in its place unless the window names the replacement it drew, which is made; the row count always equals the desktops the model holds. Refused: `already-attached` and `unknown` (the driver's words for `desktop.reattach`'s `reattached: false` with `known` true or false) |

## The driver

`BeagleTerm.Statewalk.Driver` speaks statewalk's driver protocol v1 itself (no Statewalk.DriverKit, so the repo
needs nothing from outside nuget.org). It is a **test host**: it runs the daemon's own handlers in its own
process and sends them the JSON-RPC requests `bctl` and the MCP tools send. That is what makes the clock
movable: a lease's 2-minute TTL, the over-use check's 60-second debounce and 5-minute escalation, and a status
record's 12-hour age bound run on a `FakeTimeProvider`, and a run's thousands of scenarios take seconds. A
daemon process has no test clock a client can move. The model's fixture picks the host:

- `runner-a-e2e` (`Fleet/LeaseDriver`): `FleetRpcHandler` over a `FleetLeaseTable` with one resource.
- `runner-a-one-run` (`Fleet/OveruseDriver`): the over-use check behind `FleetRpcHandler`, over a fake tman
  (`OveruseDriver.Snapshot`): runner-a with one run whose tree burns the cores and holds the memory the scenario
  sets, polled every 15 s of test time.
- `lead-and-claude-mate` (`Mailbox/MailboxDriver`): `MessageRpcHandler` over a `ProcessRpcHandler` holding two
  terminals (a bash lead, a claude mate) and the activity tick (`ActivityPublisher.Poll`) that drives the ping.
- `host-connected` (`Hosts/HostConnectionDriver`) and `host-away-answering` (`Hosts/HostStopDriver`): the window's
  `RemoteConnectionManagerBase` over the unit tests' fake host and jumping clock (`FakeHostManager`,
  `JumpingTimeProvider`, compiled from tests/BeagleTerm.Tests/Helpers). Every wait ends at once, so anything the manager
  would do later it does now: it is always either asking the host for a connect or doing nothing.
- `ssh-host-connected` (`Hosts/HostConnectionDriver` over `ModelHost.Ssh`): the real `WorkspaceConnectionManager`;
  nothing is dialled, the scenario answers each connect (`HostForTest`).
- the concurrency models' fixtures: see "Concurrency models and the pause points" below.
- `daemon-no-desktops` (`Desktops/DesktopsDriver`): `DesktopRpcHandler` over a `LayoutService` built as the
  daemon builds it, on a `desktops.db` in the run's temp directory.
- `claude-quiet` (`Activity/ActivityQuietDriver`): one claude terminal that prints nothing (silence is the test
  clock's), its hooks sent as `bctl activity hook` sends them, observed through `process.listActivity`.
- `claude-turn-hooks` (`Activity/HookOrderDriver`) and `agent-turns` (`Activity/OutcomeSettleDriver`): a claude
  terminal whose hooks (each stamped with when it fired) and reads land in the order the model says; the order of
  arrival is the interleaving, so no pause point is needed.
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

`FleetAllocations.UseOveruse` is the one product seam the sequential fleet drivers need (it wires an over-use
check built on another host so that `fleet.overuseReply` reaches it); the program-status driver needs the two
clocks above; the concurrency drivers need the pause points (below), which exist in the Statewalk build alone, and
the waiter driver reads one private table by reflection (which connection a lease is tied to, which the wire does
not show).

## Concurrency models and the pause points

The `*-race.kdl` models are of the daemon's protections themselves: each machine is a thread (a request on its own
dispatch chain — every `fleet.*` RPC is `Unordered` in DispatchOrdering — the poller, the over-use tick, a client's
cleanup, the take-over), each action one of its atomic steps (a lock held, a compare-and-swap, a stage or a rename, a
timer firing), and each safety property an invariant. The protection is in the guards: removing it (an
`unprotected` variant: drop the guard or the blocked state the model names in its header) makes `statewalk check`
find the counterexample the model was written from, which is how the daemon behaved before the fix.

The driver forces those interleavings in the real handlers with **pause points**: `StatewalkSeams.At("<point>")`
calls at the steps' boundaries in the daemon (`src/BeagleTerm.SessionServer/StatewalkSeams.cs`). They exist only in
the `Statewalk` build configuration, which defines `STATEWALK_SEAMS` (BeagleTerm.SessionServer.csproj) and which the
models tier builds the driver with (`-c Statewalk`, so the seamed daemon has its own `bin/Statewalk` and
`obj/Statewalk`); the type and every call are inside `#if STATEWALK_SEAMS`. Debug, Release, `tman gate`, the publish
scripts and the payload builds compile none of it. Held to that by `StatewalkSeamsAbsentTests` (fast gate: the
assembly the tests run has no seam type and no point's name; every mention in `src/` is inside the `#if`; only the
Statewalk configuration defines the symbol) and by `scripts/verify-package.ps1` (no packaged
`BeagleTerm.SessionServer.dll` names `StatewalkSeams`). The driver will not build in any other configuration.

`SeamControl` (Driver/Seams.cs) parks a thread at a point armed for its actor (an AsyncLocal, so nothing else is ever
stopped) until the scenario's next step lets it go. An actor that neither parks nor ends within 400 ms is blocked
(on a lock, a gate, a long poll); in the daemon as the model says it stays blocked however long one looks, so a
scenario's verdict never depends on the machine's speed. The poll model needs no product seam: its fake tman parks
the poll inside `FleetMachinePoller.Run`.

| model | fixture (driver) | pause points |
|---|---|---|
| `lease-takeover-race` | `hub-restarting-holding-l1` (`Fleet/TakeoverDriver`) | `fleet.own.beforeRestore`, `fleet.route.owned` |
| `lease-exit-race` | `runner-a-free-t1` (`Fleet/LeaseExitDriver`) | `fleet.lease.proven`, `fleet.lease.inserted` |
| `lease-waiter-race` | `runner-a-held-l1-queued-on-c1` (`Fleet/WaiterDriver`) | `fleet.waiter.untied` |
| `overuse-escalation-race` | `runner-a-agent-told` (`Fleet/EscalationDriver`) | `fleet.overuse.escalating`, `fleet.overuse.asked` |
| `machine-poll-race` | `runner-a-hold-waiting` (`Fleet/PollDriver`) | the fake tman's `poll.started`, `poll.printed` |
| `host-stop-race` | `host-away-answering` (`Hosts/HostStopDriver`) | the manager's own calls out, none in the product: `probe.answering` (the fake host), `probe.published` (is this connection usable?), `probe.announcing` and `user.telling` (the tab's event handler), `user.cancelled` (the loop's cancel) |
| `host-drop-race` | `host-link-dropping` (`Hosts/HostDropDriver`) | the manager's own calls out, none in the product: `drop.evicted` (`OnConnectionDropped`), `user.telling` (the tab's event handler) |

## Not covered

Fleet: `bctl`'s own argument handling and the window relay (a lease or reply forwarded from another host's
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

Hosts: SSH's own Reconnect now (it restarts the attempts from every state) and its Disconnect, two terminals opened
during one connect, replacing or upgrading the server, a host never reached since the app started, two windows. What
the page may send late (`late-delivery.ts`) has no model: the hold is one array that only synchronous calls touch, so no
two steps can interleave, and `messages.test.ts` drives each order there is (refused then reconnected, withdrawn then
reconnected).
