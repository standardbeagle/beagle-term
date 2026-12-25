# Model-based state tests for the daemon (statewalk, run by testwalk)

Small models of the daemon's lifecycles, checked and driven by statewalk (a .NET tool on nuget.org) and run
by testwalk as the `models` tier of `testwalk.kdl` at the repository root. Each model names the states a client
can tell apart, the actions between them, the refusals and their codes. statewalk proves the model sound (its
own search, and TLC as a second opinion), generates a scenario per transition, per pair of transitions and per
reachable world with refusals to probe, and runs them against the daemon's own handlers built from this
checkout, comparing state and data after every step.

```
fleet-run -- testwalk --tier models        # build the driver, generate the scenarios, check and run every model
tman state-docs [-Check]                   # write (or compare) docs/states; about 10 s, light enough for any machine
fleet-run -- testwalk --tier models-tlc    # TLC on every model (docker: the container is --rm, --network none, labelled)
testwalk --tier models --select mailbox    # one model's checks and scenarios (ids match by substring)
```

testwalk prints one JSON verdict line (`pass`, `fail`, `unreadable`, …) and writes each generation, model check and
scenario as a JUnit test (`gen <model>`, `check <model>`, `run <model> > <scenario>`); a scenario statewalk could not
check is a skip. A failed scenario's finding carries statewalk's expected/observed table and the shortest path that
reproduces it, and statewalk's coverage (`statewalk-coverage-<line>.json`) is copied with the tier's reports to
the directory `WORKTRACK_TEST_REPORTS` names, when it is set. A selection must name the model (`mailbox`), not
`run <model>`: that would leave out the `gen` node whose scenarios the run reads. A
driver fault ends only its own node or scenario: the rest run, what it kept from running is listed `NOT RUN`, and
with no product failure the tier is `unreadable`, never a verdict on the product. The `models` tier's own `build`
nodes build the driver (`-c Statewalk`, into its own `bin/Statewalk`) and its `statewalk gen` nodes generate the scenarios into
`{reports}/features/<model>`, the tier's own report directory, which testwalk makes fresh for every run: they never drift
from a model's edit, and two runs in one checkout never share or clear each other's; both run only when
the tier does, so `models-tlc` (and any tier added later) builds none of it. Needs dotnet, statewalk and testwalk;
it is not part of `tman gate`; CI runs both tiers (`models.yml`).

What each model holds the daemon to is in its page under [docs/states](../../docs/states/index.md), generated from the
model: its states and how each is seen, its actions, refusals and rules, and how the rule breaks without the protection.
Never edit a page. After a change to a model run `tman state-docs` (statewalk on PATH) and commit the pages with it;
`StateDocsTests` (fast gate) fails when a model and its page are out of step, and `tman state-docs -Check`
compares the whole text, where statewalk is installed.

The models under `models/window/` are the window's own lifecycles, driven against its TypeScript by a driver of their own (see
"The window driver" below).

Some models are checked only, because their cases are driven by .NET tests, by the page's own tests, or need two
processes. They live in `models/checked/`, and each one's header says so in a line that begins `Checked only:` or `Check and TLC
only:` and names what drives its cases, so its page says it too. `testwalk.kdl` names each directory once, with a glob
(`statewalk "run" "tests/Statewalk/models/*.kdl" ...`): a model added to a directory is checked, and run or not, with no
edit to it, so two branches that each add a model touch no line in common. Moving a model between the two directories
is what starts or stops its run. `TestwalkFileTests` (fast gate) holds the file to globs and each directory's models to
their headers.

A model under `unprotected/` (beside its model, in either directory) is the model it names without its protection. It is evidence that the rule needs the
protection, so it must fail `statewalk check`: generating the pages stops when one passes.

## The window driver

`src/BeagleTerm.Frontend/scripts/statewalk-driver.mjs` speaks the same protocol on node. Vite loads the window's modules
with its server build (`$state` is a plain variable and effects do not run, so no component is driven), happy-dom stands in for the page, and the real message bus talks to the scenario, which plays the
backend. Timers are node's mock timers, so a deadline passes at once. The scenarios are in
`src/BeagleTerm.Frontend/src/test-setup/statewalk/`, one per fixture, listed in `scenarios.ts`; the type check covers them. It
draws nothing: what is on screen, focus and typing stay with the mounted tests.

- `a-chat-asking-for-its-agent` (`agent-chat-start.ts`): the start and end of an agent chat
  (`stores/agent-chat-lifecycle.ts`), with the scenario as the host and as the component's calls to it.
- `a-chat-taking-up-its-agent` (`agent-chat-attach.ts`): the same lifecycle for a chat that attaches to an agent which already
  runs, with what the agent says before, during and after.
- `a-terminal-tile-to-bring-back` (`terminal-tile-restore.ts`): one terminal tile after a reload (`stores/desktop-restore.ts`),
  through the whole desktop store: its connects, the host's word on its terminal, and a tab or tile closed meanwhile.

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
  sets, and the machine's pressure and memory in use, polled every 15 s of test time.
- `runner-a-held-by-a-command` (`Fleet/StuckLeaseDriver`): the lease table and the check for leases that look stuck behind one
  `FleetRpcHandler`; the driver is the command (it renews every 30 s of test time and says whether it did anything) and the fake tman.
- `runner-a-long-run` (`Fleet/LongRunDriver`): the real over-use check over a fake tman whose run is inside its booking and
  over its predicted time; the notes typed into its agent's terminal are counted.
- `lead-and-claude-mate` (`Mailbox/MailboxDriver`): `MessageRpcHandler` over a `ProcessRpcHandler` holding two
  terminals (a bash lead, a claude mate) and the activity tick (`ActivityPublisher.Poll`) that drives the ping.
- `host-connected` (`Hosts/HostConnectionDriver`), `host-away-answering` (`Hosts/HostStopDriver`) and
  `host-away-absent` (`Hosts/HostOvertakenDriver`): the window's
  `RemoteConnectionManagerBase` over the unit tests' fake host and jumping clock (`FakeHostManager`,
  `JumpingTimeProvider`, compiled from tests/BeagleTerm.Tests/Helpers). Every wait ends at once, so anything the manager
  would do later it does now: it is always either asking the host for a connect or doing nothing.
- `ssh-host-connected` (`Hosts/HostConnectionDriver` over `ModelHost.Ssh`): the real `WorkspaceConnectionManager`;
  nothing is dialled, the scenario answers each connect (`HostForTest`).
- the concurrency models' fixtures: see "Concurrency models and the pause points" below.
- `one-conversation-three-agents`, `a-question-of-an-ended-agent` and `daemon-taking-terminals-back` (`Follow/`): the
  process, message, surface and post handlers over one `posts.db` (`ResumableDaemon`), with `ConversationFollow` wired as the
  daemon wires it. The next daemon is another of these over the same files. Only a spawn's own rule writes the evidence of
  which conversation a terminal runs; that a daemon has settled who runs is set by the driver.
- `two-downloads-of-one-name` (`Transfers/SaveDownloadDriver`): the window's `LocalFileSaver` saving two files into one folder of
  the run's temp directory. The driver stands in for the rename and the wait (`FinishedDownload.Steps`): it decides when each
  happens and whether another program refuses it, and a rename that goes ahead is the real one.
- `daemon-no-desktops` (`Desktops/DesktopsDriver`): `DesktopRpcHandler` over a `LayoutService` built as the
  daemon builds it, on a `desktops.db` in the run's temp directory.
- `claude-quiet` (`Activity/ActivityQuietDriver`): one claude terminal that prints nothing (silence is the test
  clock's), its hooks sent as `bctl activity hook` sends them, observed through `process.listActivity`.
- `claude-watched` (`Activity/ActivityWaitDriver`): one claude terminal and another agent's `process.waitActivity` on it.
  The wait looks only when the scenario raises an event about the terminal, and the terminal's state is observed without
  reading it (`HandedState`), so a hook that recorded no change shows.
- `one-prompt-on-two-devices` (`Activity/PromptAnswerDriver`): one claude terminal whose program the driver plays (it draws a
  menu, moves its highlight on an arrow, and notes what it was asked and heard on Enter), pressed from a window and a phone.
- `an-answered-prompt-still-up` (`Activity/PromptAskedAgainDriver`): the same played program, which leaves its question up
  after the answer. The daemon's look at the screen runs on the test clock.
- `backlog-one-slot` (`Backlog/BacklogSlotDriver`): a backlog with a running cap of one whose item runs a claude terminal,
  its hooks sent as `bctl activity hook` sends them, with the service's tick after every step. The items behind it start in
  fake terminals; handler, terminal and service read one test clock.
- `two-keys-nobody-answered` (`Activity/TypedKeysDriver`): one bash terminal typed into with numbered keys. An upgrade is the
  next handler over the record the last one hands over, a crash one without it; a reconnect is another client of the same handler; which program is in front is set by the driver.
- `claude-reads-late` (`Activity/TypedShownDriver`): the watch that says when typed letters are shown, over the session server's
  own screen. The driver reads and draws as Claude Code does, each when the model says; its clock stands still.
  `claude-behind-an-enter` is the same with an Enter in a box that has text: whether letters typed behind it may show.
  `claude-asks-for-a-secret` starts there too: the program puts a box that asks for a key in the place of its message box, and hangs.
- `a-line-the-shell-reads-at-once` (`Activity/TypedLineDriver`): the same question at a shell's prompt. The driver holds the
  terminal's write of the Enter open, so the shell reads it and starts a program before `process.input` has returned. Or an
  agent presses Enter there, and the driver looks at what the window was told before it got the next output.
- `a-project-in-a-temp-folder` (`Projects/ProjectOfferDriver`): the project registry with the daemon's rule for what lists
  offer, over folders of the driver's own, on a test clock.
- `claude-turn-hooks` (`Activity/HookOrderDriver`) and `agent-turns` (`Activity/OutcomeSettleDriver`): a claude
  terminal whose hooks (each stamped with when it fired) and reads land in the order the model says; the order of
  arrival is the interleaving, so no pause point is needed.
- `a-question-on-two-terminals` (`Activity/QuestionAskedDriver`): a claude terminal whose hook asks and a shell whose
  `bctl activity report` does, given the same keys through `process.input`; both must agree on whether the user is needed.
- `handed-agent-turns` (`Activity/HandoverTurnTimesDriver`): a claude terminal and the daemons that hold it in turn, each a
  process handler with its own activity tick on one test clock. A hand-over is the donor's manifest entry through its JSON
  into the next one; an older donor is the same entry without its turn.
- `a-cleared-ask` (`Activity/WaitClearDriver`): a claude terminal that asks, two windows whose clears name the ask each was
  shown, and the daemons that hold the terminal in turn (as in `handed-agent-turns`). Every look is a new connection.
- `claude-chat` (`Activity/ClaudeHandoverDriver`): a `/claude` chat on a real session manager whose spawns return
  `FeedPty`s. A CLI the daemon kills keeps its last words and the end of its output until the model's `report`
  (`FeedPty.HoldsItsEnd`), so the time between "gone" and "its exit is reported" lasts as long as the scenario wants; the
  terminal's start is parked in the driver's own spawn (`terminal.spawn`), and the handover's bound runs on the test clock.
- `chat-with-a-waiting-message` (`Chat/ChatThreadDriver`): the chat queue over its real files, with the agents and the
  folders played by the driver. The hand-over to the thread's queue parks between its two saves (`chat.thread.saved`); a
  restart is a second queue over a copy of the files.
- `chat-moves-by-itself` (`Chat/ChatAutoMoveDriver`): the same queue and judge in a project that moves separate work by itself.
- `an-agent-chat` (`Chat/AgentChatJournalDriver`): the journal behind every agent chat over its real files; the driver plays the
  agent. A restart is a second store and journal over the same files.
- `chat-being-judged` (`Chat/ChatJudgeDriver`): the chat queue and the judge, with the model, the agent and the folders played
  by the driver. The judge's answer parks before the queue hears of it (`chat.judge.answered`).
- `claude-asks-in-rounds` (`Durable/AnswersDriver`) and `lead-and-mate-over-a-file` (`Durable/MailboxDurableDriver`):
  messages, surfaces and posts over one `posts.db` (`Durable/DaemonOverFiles`). A crash or a live upgrade is a second set
  of handlers over the same file; a full disk is a trigger in that file that fails the writes; a lost reply is a
  connection that breaks when it is written to. What is "on disk" is read from the file, past the daemon.
- `two-hosts-and-a-courier`, `an-old-host-and-two-couriers`, `two-couriers-one-message`, `two-conversations`,
  `a-note-about-now`, `a-window-and-the-phone-service` and `a-copied-disk` (`Durable/OutboxDrivers`): two hosts' message handlers, each over its own files, and the driver as the courier
  (`Durable/OutboxHosts`). Each courier step is one `delivery.*` call, so no pause point is needed. The window's own courier
  (`DeliveryCourier`) is tested in `MessageRpcTests.Delivery`.
- `an-answer-for-a-host-that-is-away` and `a-desktop-renamed-while-its-host-is-away` (`Durable/GivenDrivers`): the daemons of the computers the user
  is at and the one the item is for, each over its own files and clock, with the real `post.answer` and the real layout
  service behind `delivery.accept`. The driver is the courier here too.
- `two-daemons-one-file` (`Durable/HandoverRequestsDriver`): both daemons of an upgrade at once, with the gate every
  request goes through (`HandoverGate`) between the client and the old one; a request parked at `handover.admitted` has
  been let in and has not started. Passing on is the same request to the second daemon's handlers: the socket
  between them is `LiveUpgradeRequestTests`'.
- `a-server-hands-over` (`Upgrade/LiveUpgradeRollbackDriver`): real session servers in one process, with a real terminal (`cat`)
  and the real exchange of a live upgrade between them. The driver takes the new server's steps one at a time, so no pause point
  is needed. The only driver that binds a socket: one named after its own temp directory. Linux only.
- `claude-under-bash` (`Status/ProgramStatusDriver`): one bash terminal whose process table, as the daemon reads
  it, has claude under it; the terminal and `process.listActivity` read the test clock
  (`ManagedProcess.StatusClock`, `ProcessRpcHandler.ActivityClock`).

Common to all:

- Isolation: every reset is a fresh handler, table, clock and temp directory; the process sets
  `BEAGLETERM_INSTANCE=statewalk`, its own `BEAGLE_SERVER_LOG`, and a `BEAGLE_PATHS_FILE` that does not
  exist. It opens no socket (`a-server-hands-over` opens its own), so it cannot reach a running daemon, the user's desktops or any machine. A terminal
  is a `FeedPty` (there: a real `cat`): no program, no OS process; what its program prints is fed, what the daemon types is kept.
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
| `reservation-exit-race` | `a-terminal-that-reserves-here` (`Fleet/ReservationExitDriver`) | `fleet.reserve.proven`, `fleet.reserve.started` |
| `reservation-forward-race` | `a-terminal-that-reserves-on-hub` (`Fleet/ReservationForwardDriver`) | none: the real window backend runs between the two handlers, and the driver holds its request and its answer |
| `lease-waiter-race` | `runner-a-held-l1-queued-on-c1` (`Fleet/WaiterDriver`) | `fleet.waiter.untied` |
| `overuse-escalation-race` | `runner-a-agent-told` (`Fleet/EscalationDriver`) | `fleet.overuse.escalating`, `fleet.overuse.asked` |
| `machine-poll-race` | `runner-a-hold-waiting` (`Fleet/PollDriver`) | the fake tman's `poll.started`, `poll.printed` |
| `follow-answer-race` | `a-question-of-an-ended-agent` (`Follow/FollowAnswerDriver`) | `post.answer.addressed` |
| `follow-clear-race` | `a-terminal-that-went-on` (`Follow/FollowRaceDrivers`) | none: `ConversationFollow.Settled` holds the pass |
| `reply-has-a-hearer` | `a-notice-with-a-file` (`Follow/ReplyHearerDriver`) | none: `ConversationFollow.Settled` holds a daemon that has just started |
| `host-stop-race` | `host-away-answering` (`Hosts/HostStopDriver`) | the manager's own calls out, none in the product: `probe.answering` (the fake host), `probe.published` (is this connection usable?), `probe.announcing` (the tab's event handler), `user.telling` (`OnDisconnectedByUser`), `user.cancelled` (the loop's cancel), `probe.told` (the manager's word that the bridge is back) |
| `host-overtaken-race` | `host-away-absent` (`Hosts/HostOvertakenDriver`) | the manager's own calls out, none in the product: `loop.speaking` (`OnReconnectAttemptStarting`, between a loop's look for a cancel and its word to the tab), `host.answering` (the fake host) |
| `host-join-replaced` | `host-away-joined` (`Hosts/HostJoinDriver`) | `terminal.woken`: the manager's `JoinerWokeForTests`, where a connect that waited on a reconnect attempt wakes, before it looks again |
| `host-drop-race` | `host-link-dropping` (`Hosts/HostDropDriver`) | the manager's own calls out, none in the product: `loop.ending` (`OnReconnectLoopEnded`, the earlier loop), `drop.evicted` (`OnConnectionDropped`), `user.telling` (`OnDisconnectedByUser`) |
| `host-left-and-back` | `host-connected-leaving` (`Hosts/HostLeftAndBackDriver`) | `user.held` (the manager's `HeldForTests`: the host is marked as left, nothing is cancelled) and the manager's own call out `user.telling` (`OnDisconnectedByUser`, before Disconnect tells the tab); `back.said` in the tab's handler, as the next connect says Connected and before its connection is in the registry |
| `first-task-question` | `first-task-question` (`Start/FirstTaskDriver`) | none: `FirstTaskRpcHandler` over its file, commands of `sm.exec` on a real runspace, and two terminals (`FeedPty`), the person's and an agent's, that print and end when the scenario says so; the window's half is `TelemetryMessageHandler` and `TelemetryService` over their files |
| `start-found` | `start-found` (`Start/StartFoundDriver`) | none: `StartRpcHandler` over two sources whose reads end when the scenario says so, on the test clock |
| `start-looks` | `start-looks` (`Start/StartLooksDriver`) | none: `StartRpcHandler` over one source whose read ends when the scenario says so; the other windows are requests of their own |
| `window-subscription` | `window-subscription` (`Hosts/WindowSubscriptionDriver`) | none: the real `DaemonDesktopBackend`, `HostLinks`, routes and forwarding over two connections without a transport, one host used by two names, with a tab on it or without |
| `answer-ack-race` | `one-answer-in-the-file` (`Durable/AnswerAckRaceDriver`) | `surface.unheard.read` |
| `answer-is-heard` | `agent-asked-without-waiting` (`Durable/AnswerHeardDriver`) | none (the hooks are its order) |
| `masked-answer-kept` | `agent-asked-for-a-password` (`Durable/MaskedAnswerDriver`) | none |
| `pressed-button` | `a-page-with-buttons` (`Durable/PressedButtonDriver`) | none (its two overlaps are in `SurfaceRpcTests.UnheardAnswers`) |
| `answer-twice-race` | `one-question-in-two-windows` (`Durable/AnswerTwiceRaceDriver`) | `surface.action.checked`, `post.answer.addressed` |
| `answer-changed-race` | `a-question-a-program-may-change` (`Follow/AnswerChangedDriver`) | `post.answer.addressed` |
| `prompt-answer-race` | `one-prompt-on-two-devices` (`Activity/PromptAnswerDriver`) | `prompt.answer.checked` |
| `prompt-asked-again` | `an-answered-prompt-still-up` (`Activity/PromptAskedAgainDriver`) | none (the test clock is its order) |
| `prompt-late-arrow` | `an-arrow-the-program-has-not-read` (`Activity/PromptLateArrowDriver`) | none (the test clock is its order) |
| `mailbox-reader-gone-race` | `mate-waiting-for-mail` (`Durable/MailReaderRaceDriver`) | `mailbox.offering` |
| `backlog-folder-race` | `two-items-in-one-project` (`Backlog/BacklogFolderDriver`) | the driver's own source: `Claim` answers when the step says so |
| `backlog-lease-end-race` | `an-imported-run-about-to-end` (`Backlog/BacklogLeaseEndDriver`) | the service's own words, none in the product: `Changed` (an exit on record, not yet reported) and `Removed` (the item is out); the driver's own tracker answers when the step says so |
| `backlog-pull-race` | `an-imported-item-at-work` (`Backlog/BacklogPullDriver`) | none: the driver's own tracker makes its answer when it is asked and sends it when the step says so |
| `backlog-sources-told` | `a-backlog-nobody-watches` (`Backlog/BacklogSourcesToldDriver`) | none: the sources' own word `Changed` waits in the driver until the step that says it |
| `chat-thread-race` | `chat-with-a-waiting-message` (`Chat/ChatThreadDriver`) | `chat.thread.saved` |
| `chat-auto-move-race` | `chat-moves-by-itself` (`Chat/ChatAutoMoveDriver`) | `chat.judge.answered` |
| `chat-judge-race` | `chat-being-judged` (`Chat/ChatJudgeDriver`) | `chat.judge.answered` |
| `check-announce-race` | `a-check-under-way` (`Checks/CheckAnnounceDriver`) | `checks.announcing` |
| `surface-feed-race` | `a-surface-in-two-hands` (`Surfaces/SurfaceFeedDriver`) | none: the store's own words `Changed` and `Removed` wait in the driver until the step that says them |
| `tile-start-race` | `one-tile-in-two-windows` (`Durable/TileStartRaceDriver`) | `process.spawn.claimed`, `process.spawn.recorded` |
| `pane-respawns` | `a-pane-respawned-twice` (`Durable/PaneRespawnsDriver`) | none: `TileStarts` is called directly |
| `desktop-shutdown-race` | `a-desktop-with-one-tile` (`Desktops/DesktopShutdownRaceDriver`) | `session.stop.read`, `process.spawn.claimed`; the driver's own fake terminal: `terminal.spawn` |
| `user-consent-race` | `an-agent-asks-the-user` (`Durable/UserConsentDriver`) | `consent.timeUp` |
| `status-command-race` | `a-command-on-the-status-bar` (`Status/StatusCommandDriver`) | `status.item.writing`, in the store's own writes, and `status.run.over`, which only says that a run has ended |
| `event-watch-race` | `a-client-about-to-watch-events` (`Events/EventWatchDriver`) | `events.subscribed` |
| `secret-store-race` | `a-host-asks-to-store-a-secret` (`Secrets/SecretStoreDriver`) | `secret.store.declining` |
| `secret-lend-race` | `a-secret-held-here` (`Secrets/SecretLendDriver`) | `secret.lending` |
| `project-trust-race` | `one-project-answered-twice` (`Projects/ProjectTrustDriver`) | `trust.saving` |
| `project-registry-race` | `one-project-in-three-hands` (`Projects/ProjectRegistryDriver`) | `registry.saving` |
| `powershell-load-race` | `no-session-yet` (`PowerShell/LoadDriver`) | the driver's own load: `load.halfway` |
| `db-limit-race` | `an-endless-db-query` (`Database/DbLimitDrivers`) | `db.query.stepping` |
| `db-limit-thread-race` | `no-db-limit-set` (`Database/DbLimitDrivers`) | `db.limits.leaving` |

## Not covered

Fleet: `bctl`'s own argument handling and the window relay (a lease or reply forwarded from another host's
daemon); a lease asked for during a live upgrade; a kind target over several resources and capacity above 1; FIFO among more than one waiter; the
`whileConnected` tie of a waiting lease; leases restored after the owner's restart; reservations; a raised
booking, a busy agent's mailbox and nudge, an agent on another host, nested runs and unattributed load.

Mailbox: `noPing` messages, typed and when-ready messages, the user's unsent line (the ping waits for it, then
skips), broadcast and remote addresses, peek and render "agent".

Durable answers and mail: mail whose process never comes back; dismissed and withdrawn posts; masked values.

A chat's threads: New thread for a message in a paused queue (the queue stays paused: `ChatThreadMoveTests`), more than one
message, and "Stop and send here".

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
