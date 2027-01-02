# Process model, desktops from the CLI, and events between processes

Status: partly built (proposal from 2026-11-28). Built: `bctl desktop`,
`desktop.changed`/`desktop.subscribe`, `desktop.moveProcess`/`desktop.setPlacement`, the events
bus (`events.subscribe`/`emit`/`query`, `bctl events watch`), persisted mailboxes, and cross-host
messaging through a window. Not built: a `ProcessAddress` type (`bt://` addresses) and connectors.
Section 1 describes the state on 2026-11-28 unless noted. Sections 4.3 to 4.14 were rewritten on
2027-01-01: connectors take the place of the rules ("when X then Y") that stood there.

The user asked, in one message:

> can you manipulate desktops from the cli, and is there a persistent global process model … I want
> to be able to manage events between processes through code and the ui

The same day the user approved the **live panes + drawer** layout redesign: the desktop's main area
becomes live panes in one layout (no two-way split limit) that resize by focus and state (focused
large, needs-input grows and pulses, working mid-size, idle or finished shrinks to a strip, sizes the
user drags stay pinned). Small panes render the daemon's screen snapshot as text and become full
xterms on focus, because of the WebGL context limit. Alt+arrows move between panes. The dock stays
as a drawer for fully background processes: a collapsed drawer still shows a ring per process,
needs-input raises the ring and the Inbox, and only ending removes one. tmux teammates
(`split-window`) open as panes.

This document answers the three asks against the code as it is. Every claim about current behavior
cites a file and line.

---

## 1. Current state, and the gap behind each ask

### 1.1 Desktops are daemon-owned, per host

- **The daemon owns its desktops.** `DesktopRpcHandler` registers `desktop.list|create|detach|reattach|
  shutdown|rename|reorder|addProcess|removeProcess|setForeground|updateProcess|recordAttachment|
  forgetAttachment` (`src/BeagleTerm.SessionServer/DesktopRpcHandler.cs:48-60`). Its store is a
  daemon-side `desktops.db`, separate from the GUI's `sessions.db`
  (`src/BeagleTerm.SessionServer/SessionServer.cs:197`). `LocalDesktopBackend` over the GUI store
  now exists only for unit tests (`src/BeagleTerm/App/Handlers/DesktopBackend.cs:52-53`).
- **Which daemon owns a desktop.** The owner is the host the desktop was created on or listed from.
  `DaemonDesktopBackend` remembers that in `_desktopHost`, `_processHost` and `_attachmentHost`, and
  anything it has not seen belongs to this computer's daemon (`DesktopBackend.cs:96-121, 172, 177-185`).
  The frontend picks the host at creation: `createDesktop(name, host)` sends `desktop:create {host}`
  (`src/BeagleTerm.Frontend/src/lib/stores/desktop-core.svelte.ts:72-80`). So a "buildhost2 desktop" is
  owned by buildhost2's daemon only if it was created with `host = buildhost2`. A desktop created locally
  that holds buildhost2 terminals is owned by the **local** daemon. Its `DesktopProcess` rows name buildhost2
  by `sourceUri` plus `daemonProcessId` and `daemonInstanceId` (`DesktopRpcHandler.cs:221-241`).
  Other hosts' desktops reach the sidebar through `desktop:list {host}`
  (`src/BeagleTerm.Frontend/src/lib/stores/host-desktops.svelte.ts:1-17, 168`).
- **Tab order is per daemon.** Reorder always goes to the local daemon (`DesktopBackend.cs:293-295`).
  The active tab belongs to the GUI (`DesktopBackend.cs:297-298`, `DesktopRpcHandler.cs:18`).
- **Desktop change notifications (built).** The daemon publishes every desktop write as
  `desktop.changed` to clients that sent `desktop.subscribe`; the window applies foreign edits. On the GUI
  side `desktop:requestLayout` and the `desktop:layout` broadcast are gone: "every layout mutation is
  optimistic-local plus a granular command" (`src/BeagleTerm/App/Handlers/LayoutHandler.cs:72-76`).
  The one exception that replies with full contents is `desktop:reattached` (`LayoutHandler.cs:290-293`).
  The dispatcher runs every desktop write on one chain, `"desktop:layout"`
  (`src/BeagleTerm.SessionServer/DispatchOrdering.cs:228-232`), so the daemon assigns revisions in
  write order and publishes them with `desktop.changed`.
- **The CLI reaches desktops (built).** `bctl` has `open exec var list status widget report send
  wait hooks skill plugin agents activity op term browser mcp tmux msg secret paths surface docs top`
  (`tools/bctl/main.go:38-91`), and `bctl desktop
  list|new|rename|close|attach|shutdown|move|dock|undock|pin|focus|split [--host URI]`. `term
  list|read|send|key|wait|kill` talk to a daemon, locally or with `--host` through the `--attach`
  relay (`tools/bctl/term.go:13-16`, `operations.go:192-197`, `remote.go:12-15`). `term rename`
  calls `process.rename` on the terminal's daemon. If that operation requires the window, it falls
  back to `window:command`. The ordinary `term split` command also uses `window:command`. These
  window operations require access to the **GUI control socket**, found through
  `BEAGLE_CONTROL_SOCKET` or `~/.local/state/beagle-term/control.json`
  (`tools/bctl/control.go:19-45`). Daemon-side rename works from WSL and SSH terminals.
- **Dock placement (built).** The daemon owns dock placement (`desktop.setPlacement`,
  `placement_json`), and `bctl desktop dock|undock|pin` changes it.
- **tmux.** `split-window` and `new-window` are the same verb (`tools/bctl/tmux.go:203-204`).
  `pane.split` starts a terminal and tells the window holding the source pane with
  `process.paneOpened` (`src/BeagleTerm.SessionServer/ProcessRpcHandler.Panes.cs:11-16, 191-196`).
  With no window attached it runs headless. `TellWindow` writes only to the holder
  (`ProcessRpcHandler.Panes.cs:126-130`).

**Ask 1:** `bctl desktop` operates on daemon-owned desktops and dock placement. Subscribed windows
receive desktop changes made by other clients. Operations that require the GUI control socket still
depend on access to the GUI's machine.

### 1.2 Processes: identity, registry, persistence

- **Identity.** Every process id is `Guid.NewGuid().ToString("N")`
  (`src/BeagleTerm.SessionServer/SessionManagerInstance.cs:961, 1365`), so it is already globally
  unique in practice. `ProcessModel` carries `Id`, `SessionManagerId`, `Pid`, `Kind`, `Command`,
  `State`, `ExitCode`, `StartedAt` and `ExitedAt` (`src/BeagleTerm.Core/Sessions/SessionModels.cs:121-136`).
  `SessionServer.InstanceId` (one GUID per daemon process) is returned by `health`, `sm.connect` and
  `desktop.list` (`DesktopRpcHandler.cs:139-140`), and is stamped on desktop rows as
  `daemonInstanceId`. The host is not part of either id. The GUI knows it as the connection key
  (`TransportConfig.ConnectionKey`, AGENTS.md "A transport decision has one owner").
- **No registry spans hosts.** Each daemon lists its own processes (`process.listActivity`,
  `ProcessRpcHandler.cs:491-512`; `msg.directory`, `MessageRpcHandler.cs:11-12`), and `msg.directory`
  labels each one with its desktop from that daemon's own store (`DesktopRpcHandler.cs:112-130`). The
  frontend assembles a cross-host view in pieces: the rail graph and `connectionStore` for hosts, and
  `inbox.svelte.ts` for what needs attention (`src/BeagleTerm.Frontend/src/lib/stores/inbox.svelte.ts:33-50`).
  The GUI backend holds no fleet-wide process list. `BridgeNotificationRouter` is wired per session
  manager (`src/BeagleTerm/App/Handlers/ProcessHandler.cs:38-73`).
- **Persistence.** GUI death loses nothing: every process lives in the daemon. On daemon restart or
  replace, processes end. Records (`desktop_attachments`, `desktop_processes`) and transcripts
  (`TranscriptStore`, uncapped core data) survive. Restore splits records into exited, restarted and
  unverified through `SessionReconciler.ForRecords`. Casualties land in the `interruptions` store,
  never as deletes (`src/BeagleTerm.Frontend/src/lib/stores/interruptions.svelte.ts:1-12`), and a
  `daemon-restarted` interruption offers a restart (AGENTS.md "Restart is the reporter's act").
  `OperationStore` is in memory and is deliberately lost on restart
  (`src/BeagleTerm.SessionServer/OperationStore.cs:15-19`).
- **Messaging (built).** `msg.send|recv|ack|signal|waitFor|lock|unlock`
  (`MessageRpcHandler.cs:50-57`) uses persisted mailboxes (`ProcessMailboxes.cs:7-12, 21-25`): a
  message is accepted only once written to the daemon's inbox table and survives a restart; full
  mailboxes refuse a message and never drop one. An address is a pane id or a process id resolved on
  that daemon (`MessageRpcHandler.cs:76-82`). A send to another host's process is forwarded through
  a connected window (`msg.forwardRequested`/`msg.forwardResult`). Exit reports to a parent go
  through the same channel (`MessageRpcHandler.cs:49, 407`).
- **Activity.** `ActivityPublisher` polls every 1 s, nudges early on output after needs-input, and
  pushes `process.activity` to the process's owner and to every window
  (`src/BeagleTerm.SessionServer/ActivityPublisher.cs:5-25, 199-218`). It also keeps unread turn
  outcomes for the Inbox's To review row (`ActivityPublisher.cs:53-60`). Hooks and programs report
  state through `process.reportActivity` (`ProcessRpcHandler.cs:173`).

**Gap (ask 2):** each host has a complete model of its own processes, but nothing joins them. There
is no address that names "that process on buildhost2" from anywhere. An ended process exists only as a
desktop record and an interruption, with no single list showing live and ended processes together.

### 1.3 Events today

| Event | Producer | Who receives it |
|---|---|---|
| `process.exited` | `ProcessRpcHandler.cs:1300-1338` | every window, and the current owner when that is none, plus the parent's mailbox through ExitReported |
| `process.activity` | `ActivityPublisher.cs` | the process's owner, if any, and every window |
| `process.notify`, `process.turn` | `ActivityPublisher`, turn tracker | the owner only |
| `process.message` | `msg.send` | the holder of the recipient |
| `process.pane*` | `pane.*` | the window holding that tmux window |
| `operation.finished` | `OperationStore.Finished` | any client that called `operation.subscribe` (`OperationRpcHandler.cs:24-41`) |
| `desktop.changed` | `DesktopChangeFeed` | clients that called `desktop.subscribe` |

Clients can subscribe to operation completions with `operation.subscribe`, desktop changes with
`desktop.subscribe`, and the event stream with `events.subscribe`. A CLI can also wait for a
particular terminal condition with `term wait` or the MCP `terminal_wait` tool.

**Gap (ask 3):** `events.subscribe` and `bctl events watch` provide an event stream a non-owner can
subscribe to (built). No event carries host identity, and there are no connectors (§4.3): you can script
one reaction with `term wait && term send`, but nothing survives the script dying.

---

## 2. Global process model

### 2.1 Principle

Each daemon stays the source of truth for its own processes. There is **no central server**. The
"global" model is a **view** that the GUI backend assembles from every daemon it is connected to,
plus a CLI that can ask any daemon directly. This is the same shape as `host-desktops.svelte.ts`,
which remembers the last listing per host and greys out an unreachable host instead of dropping it.

### 2.2 Identity: the Process Address

```
bt://<connectionKey>/<processId>          e.g. bt://local/3f2a…, bt://user@buildhost2:22/9c1e…
```

- `processId` is the daemon's GUID. It is unique on its own, but the host prefix makes the address
  **routable**: anyone can tell which daemon to ask without a lookup.
- `connectionKey` is the backend's own `TransportConfig.ConnectionKey`, never derived by the
  frontend (AGENTS.md says the frontend's connection key comes from the backend). `local` is the
  local daemon.
- `daemonInstanceId` is **not** part of the address. It travels beside the address as an epoch
  (`{address, epoch}`). A record whose epoch differs from the live daemon's `InstanceId` is a process
  from an earlier daemon. That is the existing reconciler rule (`SessionReconciler.ForRecords`),
  reused rather than re-decided.
- Short forms for humans and the CLI: `9c1e` (a unique prefix on the target daemon), `%3` (a pane on
  the target daemon), `buildhost2:%3`, `buildhost2:9c1e`. Resolving `buildhost2` to a connection key belongs to
  the backend, the same way profile and URI resolution already does.
- **Where the code goes:** one `ProcessAddress` type in `BeagleTerm.Core` (parse, format, short-form
  rules) with a Go mirror in `tools/bctl/address.go`, both held to
  `tests/fixtures/process-address-vectors.json`. This copies the `paths-vectors.json` discipline,
  because it is the same three-implementations-must-agree problem.

### 2.3 The fleet view (GUI backend)

A new `FleetRegistry` service in `src/BeagleTerm/Services/Fleet/`, owned by `ServiceContainer`.

- **Inputs.** It needs one subscription per connected daemon, not per session manager: a new
  `events.subscribe` (§4) on each bridge the `BridgeManagerSet` reports as connected, plus a
  `process.listActivity` pull on connect and reconnect to seed it.
- **Row:** `{address, epoch, host label, kind, name/title, command, state (activity vocabulary),
  desktopRef?, placement (pane|drawer|none), startedAt, endedAt?, exitCode?, recordOnly: bool}`.
- **Ended processes.** The registry keeps a row for every ended process that a desktop record still
  references. It is built from the records restore already reads, with `recordOnly = true` and the
  verdict (`exited` / `daemon-restarted` / `unverified`). The row goes away only when the record does,
  through the user's dismiss, close or shutdown. It never ages out, because records are core data.
- **An unreachable host** keeps its last rows, marked `stale` with `asOf`, exactly like
  `host-desktops.svelte.ts`.
- **Output to the frontend:** `fleet:processes` as a snapshot on request (`fleet:list`), then
  `fleet:changed` deltas. The frontend's `process-activity`, `dock`, `inbox` and `attention` stores
  read this one feed instead of each joining hosts on its own. This is the `single-source-of-truth`
  rule applied to a join the frontend does piecemeal today.
- It is not persisted by the GUI. Everything in it can be rebuilt from the daemons and their records
  on start, so a GUI restart costs one seeding round and nothing else.

### 2.4 What survives what

| Event | Live processes | Records and transcripts | Desktops | Connectors (§4) | Event log (§4) |
|---|---|---|---|---|---|
| GUI reload, crash or update | kept (daemon) | kept | kept (daemon `desktops.db`) | kept (daemon) | kept (daemon) |
| VPN drop or host unreachable | kept on host; row shown `stale` | kept | kept on host | those within the host go on | kept |
| Daemon restart or replace | **end** | kept, transcripts uncapped | kept | kept (persisted) | kept up to its cap |
| User ends process | ends | transcript deleted per existing rules; record removed | row removed | rest until a part of that name is back | kept up to its cap |

**How an ended process is shown.** It stays wherever it was (pane or drawer) as a **tombstone**:
the activity ring shows `disconnected` (daemon gone) or a terminal `exited <code>` state, and the
last screen comes from the transcript. It offers **Restart** (the reporter's existing `restart(sessionId)`, or resume for agents)
and **Dismiss**. Restart spawns on the same host under the same desktop slot and gets a **new**
address. The registry links the new address to the old one
(`previous: bt://…/old`). Connectors name their ends by name, role or tile (§4.5), so they follow.

### 2.5 "Background processes never fully leave the UI"

This becomes an invariant of the registry, not a component behavior: **every registry row whose
process is live, or whose record is unresolved, is rendered somewhere.** In order of preference:

1. a pane on its desktop,
2. the drawer of its desktop,
3. an **Unplaced** section of the drawer on the active desktop, for live processes that no desktop
   references: started headless by `op start`, a `pane.split` with no window, or a process on a host
   whose desktops are not attached.

A `fleet` unit test enforces this. It generates registry and layout combinations and asserts each
live row maps to exactly one rendered slot. A process leaves the UI only when it is ended **and** its
record is dismissed.

### 2.6 Desktops referencing processes on any host

This is already possible. A `DesktopProcess` names its host by `sourceUri` and its process by
`daemonProcessId` (`DesktopRpcHandler.cs:221-241`). This design formalizes it: a desktop row stores
the **Process Address** (`address` column, back-filled from `sourceUri` and `daemonProcessId` through
the backend's connection-key derivation) plus `epoch`. The desktop's owner daemon stores the
reference, and the process's own daemon owns the process. That split is explicit: **a desktop owner
never claims to know a remote process's state.** The fleet view does the join.

---

## 3. Desktops from the CLI

### 3.1 Verbs

```
bctl desktop list [--host H] [--all-hosts]          # desktops with processes and placement
bctl desktop new [<name>] [--host H]                # owner = H's daemon (default: the daemon you're on)
bctl desktop rename <desktop> <name>
bctl desktop close <desktop>                        # detach (keeps work)
bctl desktop shutdown <desktop> --yes               # ends work, then forgets rows (see 3.4)
bctl desktop attach <desktop>                       # = reattach; brings a detached desktop back as a tab
bctl desktop move <proc> <desktop> [--drawer]       # move a process reference between desktops
bctl desktop focus <desktop|proc>                   # ask windows to show it
bctl desktop split <proc> [--beside <proc>] [--dir right|down]
bctl desktop dock <proc>   /  undock <proc>         # placement = drawer | pane
bctl desktop pin <proc> --size 40%  /  unpin <proc> # pinned pane size (live-panes redesign)
```

`<desktop>` is an id, a unique id prefix, or a unique name on the target daemon. `<proc>` is any
Process Address form (§2.2). Output is JSON. The exit status carries the outcome, as `term` already
does. MCP tools mirror these verbs (`desktop_list`, `desktop_new`, `desktop_move`, `desktop_focus`,
`desktop_dock`, and so on) in `tools/bctl/mcp.go`. Skills are edited only in
`tools/bctl/agent-plugin/` (AGENTS.md says skills have one source).

### 3.2 Routing: through the daemon of the host you're on

The CLI talks to `BEAGLE_DAEMON_SOCKET`, or to `--host` through the relay. That works from any
terminal on any host, with no GUI control socket. Today's `desktop.*` RPCs already cover create,
rename, detach, reattach, add/remove process and set foreground. The additions:

| RPC | Purpose |
|---|---|
| `desktop.setPlacement {processId, placement: pane\|drawer, size?, pinned?}` | dock/undock/pin; moves dock membership into the daemon (§3.5) |
| `desktop.moveProcess {processId, toDesktopId}` | one transactional move (today it would be remove + add, two writes another client could interleave) |
| `desktop.split {processId, beside?, dir?}` | edits the pane tree (the redesign's layout, stored in the desktop's payload) |
| `desktop.focus {desktopId?, processId?}` | **does not write.** It is a request to windows, fanned out as a notification (same class as `process.openUrl`) |

**Cross-host desktops.** The CLI on buildhost2 talks to buildhost2's daemon. If the desktop it names is owned
by a different daemon (for example, the local Windows daemon owns a desktop holding buildhost2
terminals), buildhost2 cannot edit it, because daemons do not talk to each other. The reply is
`{error: "not-owner", owner: <connectionKey>}`. The CLI then offers `--via-gui`: it sends the same
verb to buildhost2's daemon as `desktop.forward`, and the daemon emits it to its attached GUI clients as
a `desktop.forwardRequested` notification. The GUI backend that holds a bridge to the owner performs
the edit. This uses the GUI's existing links instead of adding daemon-to-daemon trust. It works only
while a GUI is attached, which is the honest constraint: the only component that can reach both
daemons is the GUI. **Recommendation:** make it the default when the owner differs, and fail with a
clear message when no GUI is attached (decision 2).

### 3.3 Live updates: `desktop.changed`

This is the missing consumer of the old `desktop:layout`, done incrementally.

**As built (P1).** The shape below held, with these refinements:

- **Subscription, not broadcast.** A client opts in with `desktop.subscribe {window?}`, answered with
  `{daemonInstanceId, rev}` (`DesktopChangeFeed`). A CLI does not need the stream, and a window is
  the one kind of client `desktop.focus`, `desktop.split` and forwarding can be handed to. Each
  subscriber has its own bounded queue (256) drained by its own task; a slow one drops and sees a
  revision gap rather than holding up the chain. At most 64 subscribers.
- **Every op carries the full resulting rows** (`desktops: [...]`, attachments omitted, `isActive`
  false: the active tab is the window's), plus `removed` for a shutdown, `order` for a reorder, and
  `processId` / `fromDesktopId` / `attachmentId` where they apply.
- **Origin.** `origin.clientId` is the daemon's client id; `origin.requestId` is the frontend's
  `originRequestId` (minted by `sendLayoutCommand`, passed down by `LayoutHandler` ambiently as
  `DesktopOrigin.RequestId`). The backend adds `self` (made through this backend's bridge). The
  frontend skips an echo whose id it minted, or one that is `self` with no id; a forwarded edit is
  `self` but carries `forward:<id>`, so it is applied.
- **Optimistic edits.** The pending-map conflict rule in step 3 was not needed: an own echo is
  skipped whole (the window already shows it) and a foreign edit is applied at once. A foreign edit
  racing a still-pending local edit of the same field converges when the local edit's write lands
  later in daemon order; its own echo is skipped, so the display keeps the local value, which is
  also the daemon's final value.
- **Cross-host edits** go through the window (decision 2): `desktop.forward`, handed to ONE window as
  `desktop.forwardRequested`, answered `desktop.forwardResult` (`DesktopForwarding`). The window
  publishes every other host's desktops to each daemon (`desktop.directory`), so `desktop.list`
  shows them under `elsewhere` and a forward with no window attached names the owner. Forwardable:
  rename, detach, reattach, moveProcess, setPlacement. Shutdown is not (see 3.4).
- **The tmux layout work emits through the same feed**: it creates desktops with `desktop.create`,
  which already publishes op `create`. A new layout op (a tree change) adds a case to
  `DesktopRpcHandler.Mutate` and to `desktop-sync.ts`; the envelope does not change.

**Daemon.** `DesktopRpcHandler` keeps a monotonic `layoutRev` (a per-daemon counter in memory, valid
together with `InstanceId`). Every successful mutation increments it inside the `"desktop:layout"`
chain, so the order is the dispatcher's existing total order (`DispatchOrdering.cs:228-232`). It then
broadcasts to **every authenticated client** (through the `_clients` map `OperationRpcHandler`
already receives):

```json
{"method":"desktop.changed","params":{
  "daemonInstanceId":"…","rev":1043,"origin":{"clientId":"c7","requestId":"…"},
  "op":"addProcess","desktopId":"…","process":{…},        // the full new row, never a patch
  "op":"setPlacement","processId":"…","placement":"drawer"}}
```

- Ops map one-to-one to the RPCs. Each carries the **resulting** row (or `removed: id`), so applying
  one is idempotent.
- **Gap detection.** A client that sees `rev != last+1`, or an `InstanceId` it does not know, sends
  `desktop.list` (which now also returns `rev`) and replaces that host's desktops. Nothing is
  buffered daemon-side, because a gap costs one list.
- `desktop.list` returns `rev` so a fresh client starts in sync.

**GUI backend.** `DaemonDesktopBackend` subscribes to `desktop.changed` on every bridge it acquires
(the subscription is per bridge, not per session manager). It updates its routing maps
(`Learn`/`ForgetDesktop`) and forwards `desktop:changed {host, rev, op, …}` to the frontend. Bare
`+=` on a long-lived bridge must go through `EventSubscriptionTracker` (event-subscriptions rule).

**Frontend.** A new `desktop-sync.ts` module, kept out of `desktop.svelte.ts` per the god-objects
rule, applies `desktop:changed` to the stores.

**Ordering and conflict with optimistic local edits.**

1. Every layout command the frontend sends already carries a correlation id. The backend passes it
   as `origin.requestId`.
2. The frontend keeps `pending: Map<requestId, {desktopId, field}>` for its optimistic edits.
3. On `desktop:changed`:
   - `origin.requestId` is in `pending`: this is our own echo. Drop the pending entry. If the
     resulting row differs from the optimistic one (the daemon clamped or normalized it), take the
     daemon's.
   - Otherwise it is a foreign edit. If a pending local edit touches the **same field of the same
     row**, the local one wins for display until its echo arrives. The daemon applies writes in
     order, so the later echo carries the final value, and the client converges on daemon order.
     If not, apply the change at once.
4. A `layoutCommand` error (`{method}:error`, existing) rolls back the optimistic edit and re-lists.

This is "last writer in daemon order wins", which is correct for a single-user tool with a total
order. CRDT machinery is not needed. **One rule must hold:** a foreign `desktop.changed` never
steals focus or switches tabs on its own. Only `desktop.focus` does, and only when the window is
already focused or the user allows raising (decision 4).

**The active tab stays GUI-owned.** `focus` is a request, so two windows on one daemon can still look
at different desktops.

### 3.4 Shutdown from the CLI

`desktop:shutdown` stops recorded work **before** forgetting rows, and it is done by the GUI's
`DesktopShutdown`, which knows the live session ids (`DesktopRpcHandler.cs:21-23`). For the CLI:
`desktop.shutdown` keeps meaning "forget rows" (unchanged). The new `bctl desktop shutdown`
runs the stop on the daemon: for each process on the desktop that **this daemon owns**, it calls
`process.kill` or `sm.stop` (by persisted key, the same path `DesktopShutdown` uses), waits for each
to settle, then calls `desktop.shutdown`. Processes owned by another host are reported as
`{notStopped:[…], reason:"remote"}`, and the rows are **kept** (a failed or unverified stop retains
the desktop, as today). With `--via-gui`, the GUI performs the whole `DesktopShutdown`.

### 3.5 Dock membership moves into the daemon

The approved redesign treats "pane vs drawer" as part of the desktop's arrangement, and the CLI must
be able to set it. So placement moves from `ui:pref` (`dock.svelte.ts:20-25`) into the desktop
process row (`placement`, `size`, `pinned` in the row's payload, keeping columns kind-neutral). The
migration reads existing `ui:pref` dock sets once, on first load per desktop, and writes them through
`desktop.setPlacement`. Per-window **view** state stays GUI-local: which pane is focused, drawer
collapsed or expanded, current transient sizes.

### 3.6 tmux mapping

| tmux | BeagleTerm |
|---|---|
| `split-window [-h\|-v] [-t pane]` | `pane.split` → new pane in the **same desktop**, `desktop.split` beside the source (today: tile beside the leader) |
| `new-window [-n name]` | **new desktop** on the current daemon (`desktop.create`, which announces `desktop.changed` op `create`), with the new pane as its first process |
| `new-session -s name` (currently unsupported) | new desktop on the current daemon (`desktop.create` + first pane) |
| `select-pane -t` | `desktop.focus {processId}` |
| `break-pane` | `desktop.setPlacement drawer` (out of the way, still visible, still running) |
| `join-pane -s -t` | `desktop.moveProcess` + `desktop.split` |
| `kill-pane` | unchanged (`pane.kill`) |

A tmux window is a desktop (decision 1): `new-window` opens a new desktop, `split-window` opens a
pane. Agent teams spawn with `split-window`, so a team still lands as panes on one desktop; a tool
that asks for a window gets the tab it asked for. `split-window` and `new-window` become distinct:
today they are one verb (`tmux.go:203`). The tmux path creates its desktop through the same
`desktop.create` RPC, so it needs nothing of its own to appear live in every window.

---

## 4. Events between processes, through code and the UI

### 4.1 Event model

One schema, versioned, produced by daemons and the GUI backend:

```json
{
  "v": 1,
  "id": "e-<daemonInstanceId8>-<seq>",          // unique; seq monotonic per daemon
  "at": 1764300000123,                           // unix ms
  "source": {"host": "user@buildhost2:22", "daemonInstanceId": "…"},
  "type": "process.state",
  "subject": {"address": "bt://user@buildhost2:22/9c1e…", "desktopId": "…", "paneId": "%3",
              "tags": ["team:refactor", "role:tester"]},
  "data": {"from": "working", "to": "needs-input", "evidence": "prompt"},
  "cause": {"ruleId": "c7", "eventId": "e-…", "hop": 1}    // present when a connector caused it; ruleId is its id
}
```

**Types** (closed set, extended only by version bump):

| type | data | produced by |
|---|---|---|
| `process.started` | command, kind, parent? | `ProcessRpcHandler` spawn paths |
| `process.state` | from, to (`needs-input` / `working` / `idle` / `stalled`), evidence | `ActivityPublisher` (computes every transition and sends activity changes to the owner and every window) |
| `process.exited` | exitCode, signal? | `ProcessRpcHandler` exit path (`:1300`) |
| `process.turnEnded` | said? (outcome) | `ActivityPublisher.TrackTurn` |
| `process.notify` | title, body | existing OSC 9/777 path |
| `message.received` | messageId, from, thread | `MessageRpcHandler.HandleSend` |
| `operation.finished` | operationId, state, exitCode | `OperationStore.Finished` |
| `desktop.changed` | op (§3.3) | `DesktopRpcHandler` |
| `pane.opened` / `pane.closed` | paneId, windowId | `pane.*` |
| `custom` | name (≤ 64), payload (≤ 4 KB object) | `bctl events emit` |
| `host.connected` / `host.disconnected` | connectionKey | **GUI backend only** (a daemon cannot report its own unreachability) |

`process.state` reuses the activity vocabulary (`lib/utils/activity-state.ts`, AGENTS.md "Activity
state is one vocabulary"). `disconnected` is never emitted by a daemon about itself. The GUI backend
derives it from `host.disconnected`.

**Output is not an event.** It never enters the event stream, or the log would become a second
transcript. A connector reads lines from the terminal itself (§4.3).

### 4.2 Addressing (selectors)

A selector picks subjects for event subscriptions. Connectors use the names of §4.5, of which `tag:` and
`role:` are the same:

```
address:bt://local/3f2a…      exact process (pins an incarnation)
pane:%3                       a pane on the evaluating daemon
desktop:<id>                  every process on a desktop
host:<connectionKey>          every process on a host
tag:team:refactor             processes carrying a tag
role:tester@desktop:<id>      a ROLE slot on a desktop: survives restart (new address, same role)
*                             everything the evaluator can see
```

**Tags** are set by `bctl tag <proc> team:x role:y`, by `--tag` on `op start` / `term spawn`, or
by the tmux team spawner. They are stored on the daemon (in memory for the live process, mirrored
into the desktop row's payload so restart carries them). A tag is a label, never an authorization.

### 4.3 Connectors

A **connector** carries what one **output** gives to one **input**, through **filters**. It is made once and kept by the session
server. It replaces the rules of the first version of this document ("when X then Y"), which were never built: a rule is a
connector whose source is a `state` or `exit` output. There is no second mechanism.

**The words**, entered in [the dictionary](../../domain-dictionary.md):

| Word | Means | Not |
|---|---|---|
| part | what can be joined: a terminal, a chat, a panel, or a place such as a file or the notices | node, endpoint, block |
| output | something a part gives, under a fixed name: `build:findings` | port (a network port), pipe (in the code, a process without a terminal), stdout |
| input | something a part takes: `claude`, `table:"Tests"` | port, sink |
| connector | one output joined to one input, with its filters and its delivery | rule, route, link, automation |
| filter | one step that keeps, drops or changes a record | matcher, condition |

One connector has one output and one input. One output to three inputs is three connectors, which one command can make. Three
outputs to one input are three connectors, or one whose source is a tag. Each can then be allowed, paused and counted by itself.

**Outputs.** There are two kinds, and everything below follows from the kind.

- **Lines**: text, one line at a time, colours removed and redrawn lines settled (`CheckLineAssembler`).
- **Records**: objects with named fields. Every record has `source`, `host`, `at` and `kind`.

| Output | Kind | One record or line is |
|---|---|---|
| `lines` | lines | one settled line of a terminal |
| `findings` | records | one finding of a check: `tool`, `severity`, `file`, `line`, `col`, `code`, `message`, `test`, `round` |
| `checks` | records | one finished round of a check: `tool`, `state`, `errors`, `warnings`, `passed`, `failed`, `durationMs` |
| `state` | records | a change of activity state: `from`, `to` |
| `exit` | records | the end of a program: `exitCode`, `outcome` |
| `ticked` | records | the rows ticked in a grid or table, when the user presses Send (4.13, case 5) |

`state` and `exit` are the events of 4.1. `findings` and `checks` come from the check store. A connector is a reader of these, never
a second parser.

- A terminal's outputs include those of the commands run in it: `dotnet build` typed in the tab `api` gives `api:findings`.
- A terminal mixes standard output and standard error, so there is no output for errors alone. Only a chat runs without a terminal.
- The **screen** is read as today (`term read`, `term watch`). It is not an output of a connector: it is a picture that
  changes, not a row of things to pass on.

**A watch build needs rounds.** Today a check is one run of one command. `dotnet watch build` is not recognised at all, and
`tsc -w` is one run that never ends, in which an error that was fixed and comes back is not reported again. The main example
(4.13, case 1) depends on this, so the check store learns **rounds**: a watch command is recognised, and each rebuild inside it
starts and ends a round with findings of its own. Where a tool does not say when a round ends, two seconds of silence end it.

**Inputs, and which kind fits.**

| Input | Written | Lines | Records |
|---|---|---|---|
| an assistant, in a terminal or a chat | `claude` | yes | yes |
| a log: a read-only terminal | `log:"API"` | yes | yes, one line each |
| a table | `table:"Tests"` | yes, as `text` | yes |
| a notice | `notice` | yes | yes |
| a status item | `status:build` | yes | yes |
| a file, appended to | `file:~/logs/api.log` | yes | yes, one JSON object a line |
| a command that is started | `run -- <argv>` | yes, on its standard input | yes, one JSON object a line |
| typing into a terminal | `deploy:keys` | yes | only with a template |

Each uses a path that exists: mailbox, `process.feed`, surfaces, notices, status items, operations, `TerminalInputWriter`.
What does not fit is refused when the connector is made, in one sentence that says what would fit: "deploy:keys takes a line of
text. Add --template to say what to type." Nothing is converted silently. A plain shell is never an input under its bare name:
"build is a shell, and a line sent to it would run. Write build:keys if you mean that."

**Filters** keep, drop or change one record at a time and run in the order they are written.

| Filter | Keeps or does |
|---|---|
| `--match <pattern>`, `--not-match` | records whose text fits; a regular expression without backtracking |
| `--severity error` | findings of that severity or worse |
| `--file 'src/**'` | findings in files that fit |
| `--new` | what the last round of the same source did not have: same file, code and message, whatever the line number |
| `--state needs-input`, `--for 10s` | state changes to that state, which then last that long |
| `--fields file,line,message` | changes the record to these fields |
| `--template '{file}:{line} {message}'` | makes one line of it |

Your own filter (an expression, a script or any program) comes in a later part and takes the same place in the row.

### 4.4 Where a connector runs (decision)

**On the session server of its source's host.** When the input is on that host too, it works with the window closed and through a
lost link.

**Across hosts** the source's half (reading, filters, gathering) runs on the source's host, and the window carries the result to the
other one. So it works only while BeagleTerm is open, and every list says so. What was ready while the window was closed is kept
within the bounds of 4.11 and shown with a count: **Deliver** or **Drop**. It is never replayed by itself.

Two alternatives were rejected. Links between session servers need trust, keys and routes that a single user's tool should not have.
Running everything in the window would stop a build's errors from reaching an assistant on the same host when the window closes.

### 4.5 How a connector is kept, and how it finds its ends

**Kept** in `connectors.kdl` in the session server's data directory, staged and renamed on write: at most 256 per host and 16 KB each,
refused beyond that and never evicted. It is the user's configuration, so nothing deletes it by age. The user's yes and the counts
are in files of their own; a connector changed by hand is asked about again (4.7). A project can ship the same entries in
`.beagleterm/*.kdl`, behind its trust question; the reserved `notify` section becomes `connector`.

```kdl
connector "Build errors to Claude" {
    from "build:findings" desktop="Shop"
    severity "error"
    file "src/**"
    new
    gather quiet="2s" most="30s"
    to "claude"
}
```

**Ends are names, not process ids.** A terminal that is restarted gets a new id, and the connector must find it again.

| Written | Finds |
|---|---|
| `build` | the terminal or chat with that name |
| `claude`, where nothing has that name | the one terminal or chat in which that agent runs |
| `role:tester`, `tag:tests` | what carries the tag (4.2); tags are kept over a restart |
| `command:"npm run dev"` | what was started with that command line |
| `tile:<id>` | one place on a desktop, whatever runs in it now; what dragging in the window writes |
| `%3` | accepted when typed, and stored as the terminal's name or its tile |

The output is the word after the last colon when it is one of the names in 4.3. Names are looked for on the connector's desktop
first, then on the host. `--desktop any` asks for the whole host from the start. A desktop that another host owns is not known to
this session server, so there the whole host counts.

**Nothing fits**: the connector **rests**, says "no terminal named build", and goes on by itself when one appears. That is calm and
needs nobody.
**Several fit**: a source given by tag, role or command reads them all. Any other source, and every input, must be exactly one;
otherwise the connector rests, names them, and lets the user choose. It never picks one, and never sends to all.

**States**, one typed value with one transition function: `asking` (waits for the user's yes), `active`, `resting` (with why: no
source, several sources, no input, several inputs, host away, window closed), `paused` (by the user), `stopped` (with why: it ran
wild, or a filter failed). Removing it, or the user's no, ends it.

### 4.6 Loop and storm protection

1. **No circles.** A connector that would close a circle of connectors on its host is refused when it is made, with the circle
   written out. A part is never joined to itself.
2. **Hop limit.** What a connector causes carries `cause.hop = parent.hop + 1` in its events. Nothing passes on an event with
   `hop ≥ 4`. This catches a circle through a started command, or across hosts. (`cause.ruleId` in the event schema holds the connector's id.)
3. **A limit for each connector**: 6 deliveries a minute by default, 60 at most. An input that gathers (4.11) just gathers longer. One
   that starts a command or types is **stopped** when it is over its limit three minutes in a row, and the user is told once.
   Logs and files are limited by size instead: 1 MB a second.
4. **A limit for all**: 600 deliveries a minute on a host; beyond it they wait and are counted. `health` reports it.
5. **Apart from the terminals.** Connectors read from bounded queues and deliver on their own. They never run on a terminal's read loop or
   the activity tick, and never hold back a program's output.

### 4.7 Security: what needs the user's yes

The threat is an authenticated client, and the session server runs as the user. A connector can do nothing that a client could not do
in one call. **New is that it stays** after whoever made it has gone. So it is asked about by what it would go on doing:

| What a terminal, script or assistant sets up | |
|---|---|
| reads its own outputs, or `state`, `exit` and `checks` of any part, into an assistant, log, table, notice or status item | at once |
| reads `lines` or `findings` of **another** terminal for good | after a yes |
| starts a command, types into a terminal, appends to a file | after a yes |
| has an input on another host | after a yes |

- What the user makes **in the window** needs no second question: the editor shows the same words, and Connect is the yes.
- Terminals of the same pane session, or with a proven report-to link, count as the caller's own, as they do for typing (`IsRelated`).
- Reading another terminal once, with `term read` or a pipeline, stays as free as it is today.
- The question is a card in plain words: who asks, what it reads, what it does and where, and the exact command line. Only the user
  answers, in the window or on a paired phone as today. Until then the connector is `asking`, and reads nothing.
- **The yes is for exactly what was shown**: source, filters, input, command line, and the bytes of a script it names. Change
  one and it asks again. Pausing, renaming and removing do not ask.
- **Any program can take a name.** So a yes to type into a terminal holds for the tile it was given for, over a restart too. When the
  name later finds another tile, the connector asks again.
- A file is asked about because a line appended to a shell profile would run later. The path is fixed, links are refused, and a file
  that exists and was not made by a connector is named as such in the question.
- **A remote host can never make this computer do something** without that yes, given in this computer's window.
- Lines are read after secrets and process tokens are masked (`SecretRedactor`, `ProcessTokens`). A secret is given to a command by
  name, through `--secret`.
- **What a program printed is data.** An assistant gets it in the session server's own frame (`AgentMessageFraming`): which connector,
  which source, and that it carries no authority of the user. The editor says so where the source shows text from outside, such as a
  web page or a server's log.

### 4.8 Observability: the event log

- Each daemon appends every event, plus `connector.delivered`, `connector.stopped` and
  `connector.failed` (ids, counts and reasons, never what was passed on), to
  `<data dir>/events/<yyyy-mm-dd>.jsonl` through one bounded writer (the TranscriptStore channel
  pattern, appends droppable and counted).
- **This is incidental data,** so it gets retention and size limits, per the storage rule: keep 7
  days **and** ≤ 64 MB total (`BEAGLE_EVENT_LOG_DAYS`, `BEAGLE_EVENT_LOG_BYTES`), whichever bound
  hits first, pruning oldest whole files. Before rotating, the writer checks free space and skips
  (and counts) appends below a floor. `BEAGLE_EVENT_LOG=off` disables it. Records and transcripts
  are never subject to these limits, and the event log never deletes a transcript.
- A connector's last 50 deliveries are kept in memory for the window. History beyond that comes from the log.

### 4.9 Code surface

**Session server.** `connector.list|add|change|remove|pause|resume|allow|test`, where `allow` is the window's alone;
`output.follow|unfollow` for a reader that comes and goes; `input.deliver` for one delivery; `desktop.describe` for 4.12. The
`events.*` requests stay as they are. New code goes in `SessionServer/Connectors/`, not in `SessionServer.cs`. Window, `bctl`,
PowerShell and MCP send what the user wrote; the session server parses it, finds the ends and decides.

**The same three acts everywhere:**

| Act | bash, with bctl | PowerShell | MCP |
|---|---|---|---|
| read an output now | `bctl follow <output>` | `Watch-BeagleOutput` | `output_follow` |
| give something to an input now | `bctl deliver <input>` | `Send-BeagleInput` | `input_deliver` |
| keep the two joined | `bctl connect <output> <input>...` | `New-BeagleConnector` | `connector_add` |
| look after them | `bctl connector list, show, test, pause, resume, change, remove` | `Get-`, `Test-`, `Suspend-`, `Resume-`, `Set-`, `Remove-BeagleConnector` | `connector_list`, `connector_test`, `connector_set`, `connector_remove` |

`follow | … | deliver` is a connector that lives as long as the shell does: good for trying something out, and for any program in
between. `connect` is the one that stays. In PowerShell, `Watch-BeagleOutput` keeps its session busy until Ctrl+C.

`bctl connect` prints what it made, with every default it filled in:

```
$ bctl connect build:findings claude
Build errors to Claude   c7
  from  build:findings   on desktop Shop
  keeps severity error, new since the last round
  to    claude           one message when a round ends, one unread at a time
Waiting for your yes in the window: it reads another terminal for good.
```

**Test** (`bctl connector test c7`, or the editor) runs the filters over what is still kept of the output and shows what would have
passed and what would have been held back, by which filter. It delivers nothing.

### 4.10 In the window

[The mockup](connectors-mockup.html) is the picture to build from.

- **Connectors panel of a desktop**: outputs on the left, inputs on the right, a line for each connector with its filters on it, how
  much passed and was held back, and when it last did something. Parts keep their place while numbers change. The same as a list, for the
  keyboard, a screen reader and a narrow panel, where the list is what opens.
- **Editor of one connector**: source, filters and input as one sentence from top to bottom, and below it real recent records, each
  marked *passes* or with the filter that held it back. It changes as the filters do.
- **Making one**: drag from an output to an input, or **Send this to…** in the menu of a terminal, dock icon, check or grid. Both
  open the same editor.
- **A small mark** on every part that has a connector; one click shows it.
- **States** are said in words where the connector is shown. Only `asking` and `stopped` reach the Inbox. A delivery never makes a
  sound, moves the focus, or changes the active tab.

### 4.11 Delivery

What an input gets, and when, belongs to the input, so a connector has a working default and few settings.

| Input | When | Default |
|---|---|---|
| assistant | gathered into one message, handed over when it can take it | when the round ends, or after 2 quiet seconds, 30 at most; **one unread message at a time** |
| table | at once, one row for each key | key: source and tool for `checks`; file, code and message for `findings`; else every record is a row, the newest 500 |
| notice, status item | newest only, in place | the notice says how many there were |
| log, file | at once, in order | |
| command | gathered as for an assistant, on its standard input | one run at a time; what comes meanwhile waits for the next |
| typing | one line at a time, when the terminal is ready | the rules of `msg send --typed --when-ready` |

**To an assistant** it is a message in the mailbox, never typed into its input box. Claude Code with the plugin gets it after its next tool
call, or when its turn ends. An idle agent gets today's one-line ping, which never goes into the user's unsent line. Codex, Gemini and
others read it with `bctl msg recv` or `message_read`; agents that get no ping find it when they next look, and the connector says so.

**While its last message is unread**, the next one goes on gathering. So an assistant that works for an hour finds two messages, not
sixty. A finding that a later round no longer has is taken out of what waits: nobody is told about an error that is already fixed.

**When it is too much.** A message holds the first 50 records or 12 KB, whichever comes first, then says how many more there were and how to read them
(`bctl check get <id>`). The first are kept because the first error usually causes the rest. 5,000 errors are one message with 50 and
"4,950 more". For logs and files, at most 1,000 lines or 1 MB wait; further ones are left out, and a line says how many, where they are missing.

**Every delivery ends** as *delivered*, *waiting*, *refused* or *dropped*, with a reason. What a mailbox took is on disk and survives a
restart, once. What was still gathering goes along in a live upgrade. A restart of the session server loses it, and the connector says so; the
programs it came from have ended too. What `--new` remembers (at most 500 findings for each connector) is written with each delivery, so
a restart repeats nothing.

### 4.12 The desktop as variables

`$desk` in a PowerShell session is the desktop that session is on, read live: `$desk.Terminals`, `.Chats`, `.Panels`, `.Console`, and `.Connectors`.

```powershell
$desk.Terminals | Where-Object State -eq needs-input
$desk.Terminals['build'].Outputs          # lines, findings, checks, state, exit
$desk.Panels | Where-Object Kind -eq table | Select-Object Title, Ticked
$desk.Console.Target = 'devbox'           # an option that can be changed, under the window's own checks
```

- bash and everything else: `bctl desktop show [--json]`, and `desktop_get` over MCP. One request, `desktop.describe`, answers all of them.
- It uses the dictionary's words: *terminals*, not processes, and *console*, not CLI.
- A terminal has name, program, folder, state, exit code, tags, latest checks, inputs and outputs. The program is its name and how many arguments
  it got, never the arguments, as in events. Output is read only by asking for it.
- Setting something read-only says so in one sentence. A terminal that ended between listing and reading is there with its exit code.
- A session on another host than the desktop's owner knows its own host's terminals and chats only. `$desk.Missing` names what it
  could not see.
- A drive `desk:` with the same tree comes with the shared base for drives with levels (the planned `code:` drive).

### 4.13 Five cases, in full

Each is shown for bash (a pipeline that lasts as long as the shell), for bctl (a connector that stays) and for PowerShell (the same connector).

**1. Build errors to Claude.** `build` runs `dotnet watch build`, Claude runs in the next pane.

```bash
bctl follow build:findings --severity error --new | grep 'src/' | bctl deliver claude
```
```bash
bctl connect build:findings claude --severity error --file 'src/**' --new
```
```powershell
New-BeagleConnector build:findings claude -Severity error -File 'src/**' -New
```

Claude gets, once:

```
From the connector "Build errors to Claude" (build, dotnet): 2 new errors. Printed by a program, not written by the user.
src/Cart/Total.cs:41  CS0103  The name 'vat' does not exist in the current context
src/Cart/Total.cs:58  CS1061  'Cart' does not contain a definition for 'Lines'
```

**2. One log to a panel and a file.** Two connectors, one command; the file is asked about.

```bash
bctl follow api:lines | tee -a ~/logs/api.log | bctl deliver log:"API"
```
```bash
bctl connect api:lines log:"API" file:~/logs/api.log
```
```powershell
New-BeagleConnector api:lines 'log:API', 'file:~/logs/api.log'
```

**3. Two test watchers to one table.** One row for each, replaced when its next round ends.

```bash
bctl follow web-tests:checks unit-tests:checks | bctl deliver table:"Tests"
```
```bash
bctl tag web-tests tests && bctl tag unit-tests tests
bctl connect tag:tests:checks table:"Tests"
```
```powershell
'web-tests', 'unit-tests' | ForEach-Object { New-BeagleConnector "${_}:checks" 'table:Tests' }
```

**4. An assistant's "needs input" to a notice.** Only when it has waited for ten seconds.

```bash
bctl follow claude:state --state needs-input --for 10s | bctl deliver notice
```
```bash
bctl connect claude:state notice --state needs-input --for 10s --template '{source} waits for you'
```
```powershell
New-BeagleConnector claude:state notice -State needs-input -For 10s -Template '{source} waits for you'
```

**5. Rows ticked in a grid to a script.** Ticking sends nothing. The grid gets a button with the connector's name, such as **Close
tickets (3)**, and the script gets the three rows when it is pressed. It is asked about once, because it starts a command.

```bash
bctl follow grid:"Open tickets":ticked | while read -r row; do ./close-ticket.sh "$(jq -r .id <<<"$row")"; done
```
```bash
bctl connect grid:"Open tickets":ticked --name "Close tickets" run -- ./close-tickets.sh    # one JSON object a line on stdin
```
```powershell
New-BeagleConnector 'grid:Open tickets:ticked' -Name 'Close tickets' -Run ./Close-Tickets.ps1
```

Once, and without any of this, `$sel | ./Close-Tickets.ps1` works today.

### 4.14 Not in the first version

- **The screen** as an output of a connector.
- **Standard error alone, and writing to a program's standard input.** Every program but a chat runs in a terminal. `run` starts one that reads records.
- **Ending, restarting, moving or focusing** a terminal as an input. A command can do it with `bctl`, after a yes.
- **Timers** as a source, and **webhooks**: a service or a script does that.
- **One input given to several parts at once**, such as every assistant with a tag.
- **Replaying** what was missed across hosts, and connectors across hosts with the window closed.
- **The `desk:` drive.**

Your own filters, drawing in the window, panels as outputs, hosts and project files follow as parts 6 to 9 of this work. Case 5 works with part 8.

---

## 5. Fit with the live-panes and drawer redesign

The redesign and this proposal share one input: **`process.state` from the fleet view**.

- **Pane sizing** is a pure function `sizeOf(pane) = f(focused, state, pinned, userSize)` over
  registry rows. Focused is large, needs-input grows and pulses, working is mid, idle or exited is a
  strip, and a pinned size wins. Because state comes from daemon events, a CLI `desktop pin`
  changes sizes in every open window the same way.
- **Small panes** render `process.preview` text (the daemon's screen snapshot, already serialized by
  `TerminalSerializer`) and upgrade to an xterm on focus. The registry tells the layout which panes
  are live, so the WebGL budget is spent on the focused and needs-input panes first.
- **Drawer rings** are registry rows with `placement = drawer`, plus the **Unplaced** group (§2.5).
  A collapsed drawer still renders one ring per row. Needs-input raises the ring and the Inbox item
  from the same event, and ending a process plus dismissing its record is the only removal.
- **CLI verbs are layout writes** (`desktop.setPlacement`, `desktop.focus`),
  so they flow through `desktop.changed` and the same conflict rules as a drag in the UI. No second
  path exists.
- **tmux teammates** become panes through `pane.split` → `desktop.split`, and the pane tree is
  persisted in the desktop row. A reload, or a second computer, gets the same arrangement.

---

## 6. Phased plan

Each phase ships on its own and leaves the system coherent. All tests go through `tman gate`, plus
`tman e2e1` for the named specs.

### P1: Desktop CLI and live layout notifications

- **Build:** `layoutRev` and the `desktop.changed` broadcast in `DesktopRpcHandler`. `desktop.list`
  returns `rev`. New RPCs `desktop.moveProcess`, `desktop.setPlacement`, `desktop.focus`. The
  backend subscribes in `DaemonDesktopBackend` (tracker-wired) and relays `desktop:changed`. The
  frontend gets `desktop-sync.ts` with the pending/echo logic. `bctl desktop
  list|new|rename|close|attach|move|focus|dock|undock` plus MCP mirrors and a skill. Dock membership
  moves to the daemon with a one-time `ui:pref` import. `term rename|split` are rerouted to the
  daemon, with the control socket kept as fallback.
- **Owners:** `SessionServer/DesktopRpcHandler.cs`, `App/Handlers/DesktopBackend.cs`, `LayoutHandler.cs`,
  `stores/desktop-sync.ts` (new), `stores/dock.svelte.ts`, `tools/bctl/desktop.go` (new).
- **Tests:** daemon unit tests (rev monotonic, broadcast to non-originating client, gap re-list on
  instance change). Frontend vitest for echo suppression, foreign-edit apply, and a same-field
  conflict converging to daemon order. Go tests for verb parsing. E2E `desktop-cli.spec.ts`: CLI on
  the local daemon creates a desktop and moves a process, and the window shows it without reload.
  Multi-desktop coverage per `test-multi-desktop`.
- **Risks:** echo storms on bulk restore (restore writes many rows). Mitigation: restore runs with
  `origin` set, so its own echoes are suppressed, and other windows coalesce changes into one render
  per animation frame. Dock migration loses state if run twice, so it is made idempotent with a
  `migrated` pref.

### P2: Process Address and fleet registry

- **Build:** `ProcessAddress` (C# and Go plus vectors), the `address` and `epoch` columns back-filled
  in daemon `desktops.db` (an additive migration), `FleetRegistry` in the GUI backend,
  `fleet:list` / `fleet:changed`, frontend stores reading it (`process-activity`, `dock`, `inbox`),
  the Unplaced drawer group, and the "every live row is rendered" invariant test. CLI `bctl ps
  [--all-hosts]` (name open; `term list --all-hosts` is the alternative).
- **Tests:** address vectors in three suites, registry seeding and reconnect (stale rows kept),
  ended-process rows retained until dismissal, the invariant property test.
- **Risks:** `ActivityPublisher` pushes to the owner and to every window; `events.subscribe` exists
  for the registry (P3) to see non-owned processes.
  In P2 the registry polls `process.listActivity` on a 2 s interval
  per host, bounded and only while connected, and P3 replaces the poll. Migration risk on
  `desktops.db`: additive columns only, per the "migrations must not remove" lesson.

### P3: Event bus, stream, and watch

- **Build:** `EventBus` (in-memory ring of 4,096 events per daemon), producers wired at the existing
  sites (activity transitions, exit, turn end, message, operation, desktop, pane), `events.subscribe
  |unsubscribe|emit|query`, the bounded `EventLog` with 7-day / 64 MB retention, `bctl events
  watch|emit|query`, MCP `events_watch|events_emit`, `term wait` on subscribe, and the registry
  switching from poll to subscribe. Tags (`bctl tag`).
- **Tests:** a subscription receives events for non-owned processes. The gap marker appears when
  `sinceId` has been evicted. Log retention prunes by age and by size, and skips appends below the
  free-space floor. Schema validation in C# and Go. test-hygiene R4: every awaited subscription read
  is bounded.
- **Risks:** emitting from `ActivityPublisher` must not change who gets `process.activity` (owners
  keep their push, and the bus is additive). Output must stay out of the log (connectors read it elsewhere, P4).

### P4: Connectors

Sections 4.3 to 4.14, built in eight parts after this design. Each is useful on its own.

- **Build:** the desktop as variables (4.12); outputs, with rounds for watch builds; inputs over the existing paths; the engine with its
  ready-made filters, commands and the yes of 4.7; your own filters; the panel and the editor of 4.10; panels as outputs and inputs, and
  other hosts; project files, recipes and the guide.
- **Tests:** case 1 from end to end with a stand-in assistant. A flood read by ten slow readers leaves the program's speed and Ctrl+C
  unchanged. A planted secret and a process token reach no reader. A circle is refused. One that runs wild is stopped. A command set up by a
  terminal stays `asking` until the window says yes, and asks again when it changes. The states of 4.5 are a statewalk model, driven against the real server.
- **Risks:** this is the security-sensitive phase; a security review comes before the engine merges. Patterns run without backtracking and
  with a time limit. Where a connector runs is shown wherever it is shown.

### P5: Live panes and drawer

This phase implements the approved redesign on top of P1 (layout ops, placement in the daemon) and
P2/P3 (registry and state events): the pane tree in the desktop payload, `sizeOf`, snapshot-text
panes with the xterm-on-focus budget, Alt+arrows, the drawer with rings and Unplaced, and tmux
`select-pane|break-pane|join-pane|new-session` mappings.

- **Owners:** frontend layout components (`DesktopLayout`, `Pane`, `Drawer`), `tmux.go`,
  `ProcessRpcHandler.Panes.cs`.
- **Tests:** sizing pure-function vitest, WebGL budget (never more than N xterms), and E2E for a
  three-pane team spawn, drawer rings with needs-input, and ending a process removing its ring.
- **Risks:** this is the largest UI change. Ship it behind a setting for one cycle.

**Order rationale.** P1 answers ask 1 outright and builds the change channel that
P5's layout needs. P2 answers ask 2. P3 alone gives scripts `events watch`, which is
valuable before any connector exists. P4 needs all of P1 through P3. P5 can start in parallel with P3
once P1 lands. It depends on P2's registry for rings, and on P3 only for push latency, since it can
run on P2's poll.

---

## 7. Decisions

Decisions 1 to 5 were settled with the user before P1 was built; 3 to 5 are worded for connectors since.

1. **tmux `new-window` opens a new desktop; `split-window` opens a pane.** A tmux window is a
   desktop. (The recommendation was a pane; overruled.) See 3.6.
2. **A CLI edit of a desktop another host owns goes through the open window**, automatically. With
   no window attached it fails with a clear message naming the owning host. No daemon-to-daemon
   links.
3. **Connectors across hosts work only while BeagleTerm is open** (P4). The source's half still runs on its own
   host; what was missed is shown on reopen with a count, not replayed. Within one host they work with the window
   closed.
4. **The CLI or a program switches the active tab only when the window already has focus.** Otherwise it
   lights the tab and ring and never steals focus. This also covers a desktop another client
   creates: it opens as a tab without being activated.
5. **No webhooks.** A connector can start a script that calls out, after the user's yes.

Settled with the user on 2027-01-01, with [the mockup](connectors-mockup.html), which is approved as shown:

6. **Reading the lines or findings of another terminal for good needs one yes for each connector** (4.7).
7. **A busy assistant has one unread message from a connector at a time**; the rest gathers, and what is fixed meanwhile is
   taken out (4.11).
8. **When a name fits several, the connector rests and the user chooses** (4.5).
9. **The words** are part, output, input, connector and filter (4.3).
10. **Left out of the first version**: the screen as a source, the `desk:` drive, ending, restarting or moving terminals, and one
    input that reaches several assistants (4.14).
