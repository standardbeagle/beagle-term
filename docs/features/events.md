# Events: what happens on a host, as it happens

Each session-server daemon reports what happens on its host as **events**. A terminal starts,
changes state, ends a turn, raises a notification or exits. A message arrives, an operation finishes,
a desktop changes, a pane opens or closes. A process can also raise a custom event. Agents and scripts
subscribe to these instead of polling `term list` / `activity list`. This is P3 of
`docs/design/process-model/DESIGN.md` (§4.1, §4.2, §4.8).

Scope: the events of **one daemon** (one host). Use `--host` to watch another host. Fan-out across
hosts (`--all-hosts`) and connectors, which act on an event (§4.3), are not built yet.

## Where it lives

| Piece | File |
|---|---|
| Records, types, filter, bus (ring, subscriptions, watchers) | `src/BeagleTerm.SessionServer/Events/EventBus.cs` |
| `events.*` RPCs | `src/BeagleTerm.SessionServer/Events/EventRpcHandler.cs` |
| Bounded on-disk log | `src/BeagleTerm.SessionServer/Events/EventLog.cs` |
| Wiring (log, desktop lookup, producers' `Bus`) | `SessionServer.WireEvents()` |
| Tags (`process.tag`) | `src/BeagleTerm.SessionServer/ProcessRpcHandler.Tags.cs` |
| Schema, held by C# and Go | `tests/fixtures/event-schema.v1.json` |
| CLI and MCP tools | `tools/bctl/events.go`, `tools/bctl/tag.go` |

Producers emit where the fact is already known; none of them polls for it:

| Type | Emitted by | `data` |
|---|---|---|
| `process.started` | `ProcessRpcHandler.WireIndexed` | `command` (the program, never its arguments), `args` (how many it got), `name`, `kind` |
| `process.state` | `ActivityPublisher.EmitChanges`, on a change of verdict | `from`, `to` (`needs-input`/`working`/`idle`/`unknown`), `evidence` |
| `process.turnEnded` | `ActivityPublisher`, when an agent's turn ends | `said` (bounded) |
| `process.notify` | the activity tick; `RetireExited` for a program's last words | `title`, `body` |
| `process.badgeClicked` | `ProcessRpcHandler.HandlePressBadge`, when the user's window presses one of the terminal's status badges that carries an action (`process.pressBadge`; badges are set with `process.reportActivity {badges}`, `bctl activity report --badge`) | `key`, `action`, `value` (the badge as shown) |
| `process.programStatus` | the activity tick (`ActivityPublisher.EmitProgramStatus`), when a terminal's program-status record (OSC 7501 or an alias — [program-status.md](program-status.md)) is new or changed since the last tick, or gone (`state: "clear"`). Rate-limited with the tick, at most 16 records per terminal per tick | `id` (null = root record), `state` (`idle`/`working`/`done`/`blocked`/`error`/`clear`), `kind`, `progress`, `app` (inherited), `title`, `msg` (untrusted text, never markup), `source` |
| `process.exited` | `ProcessRpcHandler.OnProcessExited` | `exitCode` (null when nobody knows it), `endedWithParent` (only when the daemon ended it with its parent), `outcome` (`cause: "never-ran"`: its program did not start within 30 seconds and the daemon ended it; Linux) |
| `message.received` | `MessageRpcHandler.HandleSend`, about the recipient | `messageId`, `thread`, `from`, `mode`, never the text |
| `message.typed` | `MessageRpcHandler`, once for every `--when-ready` typed message, when its outcome is known; about the recipient | `messageId`, `from`, `outcome` (`typed`, `not-submitted`, `timed-out`, `exited`, `draft-present`, `held`, `user-held`, `user-declined`, `user-no-answer`, `user-no-window`, `user-not-asked`, `no-terminal`, `queue-full`, `failed`), `state`, `queued` (the sender was answered "queued" first), `waitedMs`, `enterPresses`, `submitted` — never the text |
| `message.read` | `MessageRpcHandler`, when a recipient acks mail (`msg.ack`, or the plugin's hooks after handing it to the agent); about the recipient | `address`, `ids` (at most 32), `all`, `acked`, `via` (`ack`, `recv`, `hook`, `socket`) — never the text |
| `operation.finished` | `OperationRpcHandler.PushFinished` | `operationId`, `state` (`cut-off`: the session server stopped while it ran and it was not run again), `exitCode` (null when nobody knows it), `outcome` (its `reason` then says why) |
| `desktop.changed` | `DesktopChangeFeed.Publish` | `op`, `rev` |
| `pane.opened` / `pane.closed` | `PaneRegistry.Changed` | `window`, `title` |
| `fleet.queued` / `fleet.leased` / `fleet.released` | `FleetRpcHandler.Announce`, on the daemon that owns the lease table ([fleet-leases.md](fleet-leases.md)) | `leaseId`, `resource`, `kind`, `target`, `state`, `holderHost`, `holderProcessId`, `holderName`, `holderProgram` (the program that runs in the holder's terminal, its name only; null for a holder on another host or one that is gone), `reason` (bounded), `why` (`released`, `released-by-user`, `expired`, `holder-exited`, `displaced`: it waited in a session server that lost its socket path) |
| `fleet.activity` | the same, when the command holding a lease has done nothing for 10 minutes, works again, or is first measured; never once per renewal ([fleet-leases.md](fleet-leases.md#a-lease-that-looks-stuck)) | as above; `why` is `quiet` or `active` |
| `check.started` / `check.updated` / `check.finished` | `CheckRpcHandler.OnChanged`, for every change the check store makes ([checks.md](checks.md)); `updated` is throttled | `checkId`, `kind` (`build`/`test`/`lint`), `tool`, `state`, `repoRoot`, `errors`, `warnings`, `passed`, `failed`, `skipped`, `durationMs` — never the command line |
| `fleet.waiting` / `fleet.admitted` / `fleet.ended` | `FleetRpcHandler.AnnounceHold`, on the daemon that supervises the hold — an agent slot, a subagent or a reservation in a host's tman ([fleet-allocation.md](fleet-allocation.md)) | `allocationId`, `machine`, `kind`, `state` (`waiting`, `held`, `ended`), `queue`, `program` (the name only, never its arguments), `holderHost`, `holderProcessId`, `position`, `why` |
| `fleet.cancelled` | `FleetRpcHandler.AnnounceCancel`, when `fleet.cancel` ends an allocation | `allocationId`, `machine`, `source` (`tman`, `lease`, `beagleterm`), `by` (`user`, `agent`), `kind` |
| `fleet.overuse` | `FleetOveruse`, on the aggregating daemon, at each step of an over-use episode ([fleet-allocation.md](fleet-allocation.md#over-use)); the subject is the owner terminal when there is one | `state` (`started`, `told`, `nudged`, `replied`, `asked`, `withdrawn`, `left`, `watching`, `raised`, `raise-failed`, `cancelled`, `cancel-failed`, `ended`; and `long-run-told` / `long-run-untold`, with `machine`, `runId`, `name`, `ranSeconds`, `predictedSeconds` and `keptOut` only), `stage`, `incident`, `machine`, `runId` (null for load nobody booked), `need` (`waiting`, `slowed`, `oom-risk`; null while it harms nothing) and `needText` (that with its numbers), `name`, `booked`, `measured`, `threshold`, `bookedMemMb`, `memMb`, `reasons` (`cores`, `memory`), `severe`, `since`, `owner`, `ownerAddress` (`<hostKey>/<processId>` for an agent on another host), `ownerHow` (`btproc`, `owner`, `session`, `name`, `provenance:<method>`, `none`), `reply`, `escalated`, `auto` (nobody was messaged: it harms nothing), `questionId`, `detail`. Other `state` values carry different fields: `service-flagged` (`kind`, `machine`, `runId`, `name`, `lifeSeconds`, `cpuSeconds`, `owner`, `ownerHow`, `told`); booking records `released`, `resized`, `forgotten` (`incident`, `machine`, `runId`, `holdId`, `cores`, `memMb`, `why`); `swept` (`incident`, `machine`, `holdId`) |
| `server.shutdownPending` / `server.shutdownCancelled` / `server.shutdownProceeding` | `ShutdownPlanner`, when the session server is announced as about to stop or be replaced ([shutdown-alerts.md](shutdown-alerts.md)); no subject | `id`, `action` (`stop`, `replace`), `reason`, plus: Pending `requestedBy`, `deadline` (unix ms), `graceSeconds`, `whenIdle`, `working`, `terminals[]` (`processId`, `paneId`, `name`, `state`); Cancelled `by`; Proceeding `trigger` (`deadline`, `idle`, `immediately`, `nothing-running`) |
| `custom` | `events.emit` | `name`, `payload` |

**A very short state change can make no event.** `process.state`, `process.turnEnded` and
`process.programStatus` come from the activity tick, which looks at every terminal once a second
(`ActivityPublisher.PollInterval`), and sooner after some changes (`Nudge`). The tick compares what it
sees with what it saw last. A state that comes and goes between two looks is therefore never
reported, and no `events.gap` says so. `bctl term wait <id> --until idle --after-change` does count
work that starts and ends between two looks, but only from the moment the wait began (`ActivityWait`).

**Events never carry terminal output, message text or command arguments.** They are written to a log,
so carrying those would make the log a second transcript, and a command line can hold a token. Free
text that is carried (`evidence`, `said`, `title`, `body`) is reduced to one line and bounded
(`EventTypes.Bound`). Subscribers get that text, and so does `events.query` for the events still in
memory. The log on disk keeps only its length (`"(42 chars)"`), as it does for `msg`, `value` and the
names in `terminals[]`, which a program can set as its terminal's title. For the same reason it keeps only
the length of a lease's `holderName` and `reason` (`holderProgram` says what held it) and of the `reason` in
`server.shutdown*`. A
`custom` event is logged as it was sent, so don't put a secret in its `payload`.

## The event (schema v1)

```json
{ "v": 1, "id": "e-3f2a9c01-41", "at": 1764400000000,
  "source": { "daemonInstanceId": "3f2a9c01-…", "machine": "buildhost3" },
  "type": "process.exited",
  "subject": { "processId": "p-7", "paneId": "%3", "sessionManagerId": "sm-1", "desktopId": null,
               "tags": ["team:refactor"] },
  "data": { "exitCode": 0 },
  "cause": null }
```

- `id` is `e-<first 8 hex of the daemon instance>-<seq>`. The sequence restarts with the daemon, and
  the prefix tells two daemons' ids apart.
- `at` is unix milliseconds.
- `subject.desktopId` is filled in only when a subscriber asks by desktop. The lookup reads the
  desktop rows, so it is done lazily and never once per event regardless.
- `subject.tags` is the process's tags as they stood when the event happened.
- `cause` is reserved for connectors (§4.6); its `ruleId` will hold the connector's id.

`tests/fixtures/event-schema.v1.json` is the contract. `EventSchemaTests` validates what the real
producers emit against it. `events_schema_test.go` validates its examples and checks that the CLI
reads them. Both implement only the JSON Schema subset its `$comment` lists. A new event type is
additive and stays in v1 (the `fleet.*` types
were added this way); add it to the fixture, both validators and this table together. A change to
an existing type — a new required field, a renamed or retyped one — is a version bump.

## Wire methods (daemon JSON-RPC, `events.*`)

All four are `Unordered` in `DispatchOrdering`. None owns a stream, so none may queue behind a
process's input chain.

### `events.subscribe {selectors?, types?, sinceId?, subscriptionId?}` → `{subscriptionId, gap, daemonInstanceId}`

- **Selectors** (any may match; none means all): `*`, `process:<id>`, `pane:%N`, `sm:<id>`,
  `desktop:<id>`, `tag:<tag>`. `role:`, `address:` and `host:` are refused as *not supported by this
  daemon yet*.
- **Types** (any may match): an exact type, a prefix such as `process.*`, or `*`. There are at most
  32 terms on each axis, and a bad filter is refused with `reason: bad-filter`.
- `sinceId` replays every held event after that id, in order, before live ones. If the ring no longer
  holds it, or it is another daemon instance's id, the reply says `gap: true` and an `events.gap
  {reason: "evicted-or-restarted"}` notification is sent first.
- Limits: 32 subscriptions per client and 512 per daemon (`reason: limit`).

A subscription's events arrive as `events.event {subscriptionId, event}` notifications. They can
arrive before the subscribe reply, because the replay is written as soon as the subscription exists.
A client must therefore hold notifications while it waits for the reply; bctl's `Client` does.

### `events.unsubscribe {subscriptionId}` → `{unsubscribed}`

A client's subscriptions also end when it disconnects (`CleanupClient`).

### `events.emit {name, payload?}` → `{id, emitted}`

Raises a `custom` event.

- `name`: 1–64 of `[A-Za-z0-9._:-]`, starting with a letter or digit.
- `payload`: a JSON object of at most 4096 bytes.
- **The subject is never a claim.** It is the caller's own process, proven by its token
  (`CallerIdentity`, `callerToken` on every `events.*` call bctl makes). Only a live process is
  named; anyone else's custom event has no subject.

### `events.query {selectors?, types?, since?, until?, limit?}` → `{events, fromLog, daemonInstanceId}`

`since` and `until` are unix milliseconds. The query reads the ring first. A `since` older than the
ring's oldest event also reads the log, and `fromLog` says the log contributed. The latest `limit`
events are returned (default 200, at most 1000), oldest first.

## Delivery and bounds

- **Order.** Sequence number, ring, log hand-off and fan-out happen in one critical section, so every
  subscriber and the log see events in sequence order. A client resuming from the last id it saw
  cannot skip one that overtook it.
- **The ring** holds the last 4096 events per daemon, in memory.
- **A slow subscriber never slows the daemon.** Each subscription has a queue of 1024 events. An event
  it cannot take is lost and counted, and so is every later one until the subscriber has been told.
  Once the queued events are written, the subscriber gets `events.gap {reason: "overflow", fromId,
  lost}` where the hole is, and may re-query or resubscribe with `sinceId`. A replay (`sinceId`) longer
  than the queue ends the same way.
- **`Emit` never throws and never blocks** on I/O. A failing log sink is logged and skipped.
- `health` reports `events {subscriptions, droppedDeliveries, log, droppedLogWrites}`.

## The log (incidental data)

`<data dir>/events/<yyyy-MM-dd>.jsonl` holds one file per UTC day. It is written by one task through
a bounded channel (4096 entries), and a full channel drops the append and counts it.

| Setting | Default |
|---|---|
| `BEAGLE_EVENT_LOG=off` | disables the log (the ring and subscriptions still work) |
| `BEAGLE_EVENT_LOG_DAYS` | 7. Whole days older than this are removed |
| `BEAGLE_EVENT_LOG_BYTES` | 64 MB (64 KB minimum). The oldest days are removed while over it, then appends are dropped |

Today's file is never removed, and neither is anything in the directory that is not a day file. An
append below the `DiskSpaceGuard` free-space floor is dropped and counted rather than written. Unlike
a transcript, the log is incidental: limits apply to it, and losing it loses no user data.

## Tags

Tags are labels on a process, such as `team:refactor` or `role:tester`. The daemon holds the live set
in memory and forgets it when the process exits. It also records the set on the desktop row the process
is bound to (`desktop_processes.tags_json`, migration 15), so a restart keeps it.

- **Set them** with `process.tag {processId | target: "%N", add?, remove?, clear?}`, which returns
  `{processId, tags}`. Removals and `clear` apply before additions, so `clear` + `add` replaces the
  set. They can also be set at spawn with `tags` on `process.spawn` (`op start --tag`,
  `run_command {tags}`), which happens before `process.started`, so that event carries them.
- **Bounds:** at most 16 tags per process, each 1–64 of `[A-Za-z0-9._:-]` (`reason: bad-tags` /
  `too-many`).
- Every event about the process carries its tags, including its exit. `process.listActivity` rows
  (`term list`) show them.
- **A tag is a label, never an authorization.** Nothing reads one to decide who may do what, which is
  why any client may tag any live process.

**Across a restart** (`ProcessRpcHandler.MirrorTagsOnto`, wired in `WireEvents`):

- Every change is written to the rows bound to the process (`LayoutService.SetTagsForDaemonProcess`).
- A row bound to a daemon process it was not bound to before raises `LayoutService.RowBound`. That
  happens when a spawn is recorded, or when the Restart button relaunches the tile. The row's recorded
  tags are then added to that process's live set, at most 16, and the union is written back. Tags given
  at spawn reach the row by the same path.
- Restored tags arrive after `process.started`, which carries only the spawn's own tags. Later events
  carry all of them.
- A re-add from the window (a rename, a move) carries no tags and keeps the row's. Only the daemon
  writes them.
- A cross-host move does not take tags along: they belong to the host's daemon.

## `term wait` on the bus

`process.waitActivity` (bctl `term wait`, MCP `terminal_wait`) subscribes an in-daemon watcher
(`EventBus.Watch`) for its process. Any event about that process wakes the wait at once, for example
a state change or an exit. The poll (`ActivityWaitPoll`) stays as the fallback for a verdict that
changes between activity ticks. The wait is still decided by the daemon and the CLI does not poll.

With `afterChange` the state counts only once it has changed since the wait began. The terminal counts its
changes itself, at the moment a hook, a status (OSC 7501) or a report is made, and the wait compares two
counts. A turn that is over before the wait looks again therefore ends it
([activity-wait](../states/activity-wait.md)). A program that says nothing and only shows its state on
the screen is known only when somebody reads that screen: work shorter than the poll can still be missed there.
A change from before the wait began does not count.

## The window's Unplaced list on the bus

The GUI backend subscribes every bridge it reaches (`DaemonDesktopBackend.SubscribeUnplacedAsync`,
next to `desktop.subscribe`) to `process.started`, `process.exited` and `desktop.changed` under the id
`window-unplaced`. An event or a gap becomes one `process:unplacedChanged {host}` per host per 250 ms
burst. On it the dock's Unplaced store asks `process.unplaced` again, so the daemon still makes the
decision. A change that lands during a refresh runs one more refresh, never a joined one. The 15 s poll
stays as the fallback, and it is all an older daemon (which refuses `events.subscribe`) gets.

## CLI and MCP

```
bctl events watch [--select S]... [--type T]... [--since <id>] [--count N] [--timeout <s>] [--json] [--host H]
bctl events query [--since 10m|2h|3d|<RFC 3339>|<unix ms>] [--until …] [--limit N] [--select S]... [--type T]...
bctl events emit <name> [--payload '{…}']
bctl tag <id|%N|self> [tag ...] [--remove <tag>]... [--clear]
bctl op start --tag team:x -- <cmd>
```

`watch` exits 0 after `--count` events and 124 on `--timeout`, and reports a gap on stderr.

MCP:

- `events_watch {selectors, types, since_id, wait_seconds (≤300), max_events (≤500)}` long-polls. It
  returns as soon as events arrive (after a 250 ms settle, so a burst comes back together), or
  `timedOut` after `wait_seconds`. Pass its `lastId` back as `since_id` and no event is missed between
  calls. `gaps` says when one was.
- `events_emit {name, payload}`.

## Tests

| What | Where |
|---|---|
| Filters, order, `sinceId`, gaps, limits, emit, query, producers | `tests/BeagleTerm.Tests/Events/EventBusTests.cs` |
| Log days, retention, size bound, low disk | `tests/BeagleTerm.Tests/Events/EventLogTests.cs` |
| Schema (real producers) | `tests/BeagleTerm.Tests/Events/EventSchemaTests.cs` |
| Tags, bus-woken waits | `tests/BeagleTerm.Tests/SessionServer/ProcessSurfaceRpcTests.cs` |
| CLI, MCP long-poll, held notifications, schema examples | `tools/bctl/events_test.go`, `events_schema_test.go`, `tag_test.go` |
| End to end, against a real daemon | `tests/playwright/tests/events.spec.ts` |
