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
fleet-run -- testwalk --tier models-browser # the chat panels in a browser, once as /claude and once as /acp
fleet-run -- testwalk --tier models-browser-pairs # the same with every pair of steps: an hour, at night in CI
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
the tier does, so `models-tlc` builds none of it (`models-domain`, below, builds the driver for itself). Needs dotnet, statewalk and testwalk;
it is not part of `tman gate`; CI runs them in `models.yml`, and `models-browser-pairs` once a night in `models-nightly.yml`.

What each model holds the daemon to is in its page under [docs/states](../../docs/states/index.md), generated from the
model: its states and how each is seen, its actions, refusals and rules, and how the rule breaks without the protection.
Never edit a page. After a change to a model run `tman state-docs` (statewalk on PATH) and commit the pages with it;
`StateDocsTests` (fast gate) fails when a model and its page are out of step, and `tman state-docs -Check`
compares the whole text, where statewalk is installed.

The models under `models/window/` are the window's own lifecycles, driven against its TypeScript by a driver of their own (see
"The window driver" below). Those under `models/browser/` are the two agent chats as a person has them ("The browser driver"); `models/browser/acp/` has
those of one tool that only `/acp` runs.

## What a model proves

A model that is only checked says nothing about BeagleTerm: neither statewalk's search nor TLC starts it. So a model is one of two kinds:

- An **application model** describes what the product's code does, or the code of its scripts and test tools. It is driven against that code. This is what a model is unless it says
  otherwise, and it stays one when ordinary tests cover the same cases, since nothing compares those tests with the model.
- A **concept** (`model "lease-idea" kind="concept"`) thinks a design through that has no code to drive. It never counts as a test of the application.

An application model that nothing drives fails the `models` tier. The ones from before this rule are on the list at the end of `testwalk.kdl`
(`known-undriven`), which may only get shorter: testwalk compares it with the commit the change starts from, so CI needs the whole git history.
They live in `models/checked/` with the concepts. Each one's header has a line that begins `Checked only:` or `Check and TLC
only:`, so its page says it too, and names the ordinary tests of its cases if it has any; a concept says there what it is for. To give one its driver: write the driver, move the model to `models/` (or
`models/window/`), and take out its header line and its line on the list; then `tman state-docs`.

`testwalk.kdl` names each directory once, with a glob
(`statewalk "run" "tests/Statewalk/models/*.kdl" ...`): a model added to a directory is checked, and run or not, with no
edit to it, so two branches that each add a model touch no line in common. Moving a model between the two directories
is what starts or stops its run. `TestwalkFileTests` (fast gate) holds the file to globs, `models/checked/` to the list and the concepts, and each
directory's models to their headers.

At its end a model declares variants: itself without a protection, as the few edits that take it out, and the rule that must then break
(`variant "unprotected" expect="..." { remove "Machine.action" "requires"; }`). It is evidence that the rule needs the protection.
`statewalk check <model> --variants` fails when a variant does not break the rule it names, and every command fails when an edit no longer
fits the model. `statewalk expand <model> --variant <name>` prints one as a whole model. How to write one:
[statewalk's README](https://github.com/standardbeagle/statewalk#variants).

## State spaces

Each model is one state space, kept small enough to go through completely: every transition, every pair of them and every refusal. Counted on
2026-12-30, with states as `statewalk check` reaches them and requests as the steps of the scenarios `statewalk gen` writes:

| Models | Spaces | States | Requests of a full run |
|---|---|---|---|
| driven against the daemon | 143 | 8,323 | 127,574 |
| driven against the window | 14 | 1,331 | 8,658 |
| not driven | 196 | 34,920 | 1,061,281 |

A page under `docs/states` gives its own space's size. Half the spaces have at most 17 states, and all but nine at most 1,000. A driver of a space up to about 3,000
states runs all of it: the largest that is driven, `follow-resumed-agent`, has 2,700 states and 52,006 requests.

Two are too large for that, and hold most of the requests of what is not driven: `backlog-ready` (11,740 states, 536,771 requests) and `backlog-rehost`
(6,356 and 201,294). They follow two items or two hosts at once. Until they are split where the parts are independent, statewalk's search and TLC prove the
design, which says nothing about the code; the runs that drive the code are the ordinary tests their headers name. These pick orders by hand, so the other orders of a plan, a start and a landing are not covered.

A space that cannot be made small gets the evidence that fits, and says here which and what it leaves open: a part of the scenarios, random walks with a seed that repeats
them, or a proof of the design. Neither a proof nor a concept is a test of the application, so the runs that drive the code are named beside it.

## The window driver

`src/BeagleTerm.Frontend/scripts/statewalk-driver.mjs` speaks the same protocol on node. Vite loads the window's modules
with its server build (`$state` is a plain variable and effects do not run, so no component is driven), happy-dom stands in for the page, and the real message bus talks to the scenario, which plays the
backend. Timers are node's mock timers, so a deadline passes at once. The scenarios are in
`src/BeagleTerm.Frontend/src/test-setup/statewalk/`, one file per fixture, found by its `export const fixture`; what it plays is in its header. The type check covers them. It
draws nothing: what is on screen, focus and typing stay with the mounted tests.

A recording of a real program is held to a model by an ordinary frontend test: it turns the messages into steps and takes them with
`startWalk` (`src/test-setup/statewalk-walk.ts`), which throws where the model has no such step.

## The browser driver

`tests/playwright/statewalk/driver.mjs` drives the real `/claude` and `/acp` panels in Chromium, over a backend, a session server and a Vite
of its own (`stack.mjs`, with the environment the Playwright specs' stack has), in the tier `models-browser`. A model in `models/browser/` runs twice, with
`--adapter claude` and `--adapter acp`; one in `models/browser/acp/` is of a single tool and runs with `acp` alone. What the chats share is one model, and a move only one of them has says so with `surface="claude"`. The scenarios are in
`tests/playwright/statewalk/scenarios/`, one file per fixture, found by its `export const fixture`. They act only by keyboard and mouse and
read only what is on the page; what a chat's panel offers and shows is in `chats.mjs`. The agent is the specs' stand-in, led by the
scenario over a socket (`agents.mjs`): it makes a move when the model does, and says what it was told, so an answer is held to what
reached the agent and not to what the page says it sent.

A scenario's `start` gets the chat, the agents and `elsewhere` (a second window on the same app), and opens what its fixture says. The moves
an agent can make stand beside each other in `mock-claude.js` and `mock-acp.js`: say, use a tool, ask, finish,
fail, exit; `/claude`'s can take a question back. A Stop ends the turn; `/acp`'s goes on if the scenario said `holdCancel` before. After each step the page has five seconds to show the new state, and
to show again what the step left as it was. With `BEAGLE_STATEWALK_FRAMES=1` the driver prints what the page and the backend say to each other.

The tier takes each step once, by the shortest way to it, so a step proves itself: after a reload, a lost link or a crashed server the agent
in a turn says something, and the page must show it. What still takes two steps to show is for `models-browser-pairs`; run it for the model
you change.

One page and one session server serve all scenarios of a model. Before each one the driver ends the last chat and proves that no
panel and no agent is left. It prints its scenarios per second at the end.

## The driver

`BeagleTerm.Statewalk.Driver` speaks statewalk's driver protocol v1 itself (no Statewalk.DriverKit, so the repo
needs nothing from outside nuget.org). It is a **test host**: it runs the daemon's own handlers in its own
process and sends them the JSON-RPC requests `bctl` and the MCP tools send. That is what makes the clock
movable: a lease's 2-minute TTL, the over-use check's 60-second debounce and 5-minute escalation, and a status
record's 12-hour age bound run on a `FakeTimeProvider`, and a run's thousands of scenarios take seconds. A
daemon process has no test clock a client can move. The model's `fixture` picks the driver.

A driver is a class in `Driver/` that implements `IScenarioDriver` and names its model's fixture in `public const string Fixture`;
`Fixtures` finds it by that. What it hosts, what each action sends, what is observed and which pause points it uses are in
its summary: `git grep -n '"<fixture>"' tests/Statewalk` finds the model and its driver. Nothing lists models or drivers, here or in the
code, since one list is what every branch that adds a model would edit.

To add a model, add these files and edit no list:

1. the model in `models/`, `models/window/` `models/browser/` or `models/browser/acp/` (a concept goes in `models/checked/`, with its `Checked only:` line);
2. in it, a `variant` without the protection;
3. for a driven model, its driver (for one in `models/window/`, its scenario in `src/test-setup/statewalk/`; for one in `models/browser/` or below it, in `tests/playwright/statewalk/scenarios/`);
4. its page, by `tman state-docs`.

`StatewalkModelsTests` (fast gate) fails when a driven model has no driver, a driver no model, a model no variant, or a folder
of models no tier. Pause points are found in the daemon's source.

A model may have a second driver that goes in below the handlers, against the type that holds the rule. It names the model's fixture and its way
in, `public const string Layer = "domain"`, and `binders/<model>.kdl` says what each way performs and sees. `statewalk place` then shows which
of them checks each rule, and what neither does. The handlers keep their whole run in `models`. The tier `models-domain` serves the lease model
alone, since such a tier takes one model: another one needs its own tier in `testwalk.kdl`, named in `models.yml` and `.tman.kdl` too.
`StatewalkModelsTests` fails when a driver with a `Layer` has no binder or no tier serves it.

Common to all:

- Isolation: every reset is a fresh handler, table, clock and temp directory; the process sets
  `BEAGLETERM_INSTANCE=statewalk`, its own `BEAGLE_SERVER_LOG`, and a `BEAGLE_PATHS_FILE` that does not
  exist. It opens no socket (the drivers in `Driver/Upgrade/` that hand over between real session servers open their own, `mosh-terminal` one for UDP on 127.0.0.1, `one-chat-in-the-host` the servers' and a PTY host's), so it cannot reach a running daemon, the user's desktops or any machine. A terminal
  is a `FeedPty` (there: a real `cat`, and for `one-chat-in-the-host` a bash program in a real PTY host process): no program, no OS process; what its program prints is fed, what the daemon types is kept.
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
timer firing), and each safety property an invariant. The protection is in the guards: removing it (a
`variant`: drop the guard or the blocked state the model names in its header) makes `statewalk check --variants`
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
