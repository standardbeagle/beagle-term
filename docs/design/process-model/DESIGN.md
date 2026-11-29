# Process model, desktops from the CLI, and events between processes

Status: proposal (2026-11-28). Nothing here is built yet.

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
  (`src/BeagleTerm.SessionServer/SessionServer.cs:197`). AGENTS.md still describes desktop rows as
  living in the GUI's `sessions.db`. That text is out of date for production. `LocalDesktopBackend`
  over the GUI store now exists only for unit tests (`src/BeagleTerm/App/Handlers/DesktopBackend.cs:52-53`).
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
- **No one hears about changes made by another client.** The daemon's desktop mutations reply to
  their caller and nothing else. `DesktopRpcHandler` sends no notification, and none of the daemon's
  notification methods is a `desktop.*` one (the full set is `process.*`, `sm.*`, `session.*`,
  `operation.finished`, `job.*`, `server.*`, `secret.*`, `filetree.event`, `ai.*`, `ps.*`). On the GUI
  side `desktop:requestLayout` and the `desktop:layout` broadcast are gone: "every layout mutation is
  optimistic-local plus a granular command" (`src/BeagleTerm/App/Handlers/LayoutHandler.cs:72-76`).
  The one exception that replies with full contents is `desktop:reattached` (`LayoutHandler.cs:290-293`).
  The dispatcher already runs every desktop write on one chain, `"desktop:layout"`
  (`src/BeagleTerm.SessionServer/DispatchOrdering.cs:228-232`), so the daemon has a total order to
  number. It just never publishes it.
- **The CLI cannot reach desktops.** `beaglectl` has `open exec var list status widget report send
  wait hooks skill plugin agents activity op term browser mcp tmux msg secret paths surface docs top`
  (`tools/beaglectl/main.go:38-91`), and no `desktop`. `term list|read|send|key|wait|kill` talk to a
  daemon, locally or with `--host` through the `--attach` relay (`tools/beaglectl/term.go:13-16`,
  `operations.go:192-197`, `remote.go:12-15`). `term rename` and `term split` instead send
  `window:command` to the **GUI control socket** (`term.go:33-36, 332-334, 362-376`). That socket is
  found through `BEAGLE_CONTROL_SOCKET` or `~/.local/state/beagle-term/control.json`
  (`tools/beaglectl/control.go:19-45`), which exist only on the GUI's machine, so these verbs fail
  from a WSL or SSH terminal. The window applies them as GUI-local state
  (`src/BeagleTerm.Frontend/src/lib/stores/window-commands.ts:1-5`).
- **Dock membership is GUI-local.** It is persisted through `ui:pref` and is deliberately not a
  desktop attachment (`src/BeagleTerm.Frontend/src/lib/stores/dock.svelte.ts:20-25`). That means no
  daemon, and so no CLI, can dock or undock anything.
- **tmux.** `split-window` and `new-window` are the same verb (`tools/beaglectl/tmux.go:203-204`).
  `pane.split` starts a terminal and tells the window holding the source pane with
  `process.paneOpened` (`src/BeagleTerm.SessionServer/ProcessRpcHandler.Panes.cs:11-16, 191-196`).
  With no window attached it runs headless. `TellWindow` writes only to the holder
  (`ProcessRpcHandler.Panes.cs:126-130`).

**Gap (ask 1):** the CLI has no `desktop` verb. The window verbs are tied to the GUI's machine.
Dock state cannot be reached from a daemon. A window that did not make a change never sees it.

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
- **Messaging is per daemon.** `msg.send|recv|ack|signal|waitFor|lock|unlock`
  (`MessageRpcHandler.cs:50-57`) uses in-memory mailboxes that refuse a message when full and never
  drop one (`ProcessMailboxes.cs:7-12, 21-25`). An address is a pane id or a process id resolved on
  that daemon (`MessageRpcHandler.cs:76-82`). A process on host A cannot message a process on host B.
  Exit reports to a parent go through the same channel (`MessageRpcHandler.cs:49, 407`).
- **Activity.** `ActivityPublisher` polls every 1 s, nudges early on output after needs-input, and
  pushes `process.activity` **only to the process's owner**, skipping the push when there is none
  (`src/BeagleTerm.SessionServer/ActivityPublisher.cs:5-25, 199-218`). It also keeps unread turn
  outcomes for the Inbox's To review row (`ActivityPublisher.cs:53-60`). Hooks and programs report
  state through `process.reportActivity` (`ProcessRpcHandler.cs:173`).

**Gap (ask 2):** each host has a complete model of its own processes, but nothing joins them. There
is no address that names "that process on buildhost2" from anywhere. An ended process exists only as a
desktop record and an interruption, with no single list showing live and ended processes together.

### 1.3 Events today

| Event | Producer | Who receives it |
|---|---|---|
| `process.exited` | `ProcessRpcHandler.cs:1300-1338` | the current owner only (`:138, 1269`), plus the parent's mailbox through ExitReported |
| `process.activity` | `ActivityPublisher.cs:200` | the owner only |
| `process.notify`, `process.turn` | `ActivityPublisher`, turn tracker | the owner only |
| `process.message` | `msg.send` | the holder of the recipient |
| `process.pane*` | `pane.*` | the window holding that tmux window |
| `operation.finished` | `OperationStore.Finished` | any client that called `operation.subscribe` (`OperationRpcHandler.cs:24-41`) |
| desktop changes | (none) | (nobody) |

Every push except `operation.*` goes to "the owner", and the owner is always a GUI. A CLI or second
client learns state by asking: `term wait` (and the MCP `terminal_wait`) sends one
`process.waitActivity`, which the daemon answers when the state is reached (`ActivityWait` owns the
rule; it polls its own records, bounded at an hour, under the `$/progress` heartbeat). `operation.subscribe` is the one fan-out subscription that already exists,
and it is bounded per client (`MaxSubscriptionsPerClient = 256`).

**Gap (ask 3):** there is no event stream a non-owner can subscribe to, no event that carries host
identity, and no rules. You can script one reaction with `term wait && term send`, but nothing
survives the script dying.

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
  rules) with a Go mirror in `tools/beaglectl/address.go`, both held to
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

| Event | Live processes | Records and transcripts | Desktops | Rules (§4) | Event log (§4) |
|---|---|---|---|---|---|
| GUI reload, crash or update | kept (daemon) | kept | kept (daemon `desktops.db`) | kept (daemon) | kept (daemon) |
| VPN drop or host unreachable | kept on host; row shown `stale` | kept | kept on host | host rules keep running | kept |
| Daemon restart or replace | **end** | kept, transcripts uncapped | kept | kept (persisted) | kept up to its cap |
| User ends process | ends | transcript deleted per existing rules; record removed | row removed | rule targets go `dangling` | kept up to its cap |

**How an ended process is shown.** It stays wherever it was (pane or drawer) as a **tombstone**:
the activity ring shows `disconnected` (daemon gone) or a terminal `exited <code>` state, and the
last screen comes from the transcript. It offers **Restart** (the reporter's existing `restart(sessionId)`, or resume for agents)
and **Dismiss**. Restart spawns on the same host under the same desktop slot and gets a **new**
address. The registry links the new address to the old one
(`previous: bt://…/old`), so rules that targeted the old address by *role* (§4.2) follow, while
rules that pinned the exact old address are reported as dangling.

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
beaglectl desktop list [--host H] [--all-hosts]          # desktops with processes and placement
beaglectl desktop new [<name>] [--host H]                # owner = H's daemon (default: the daemon you're on)
beaglectl desktop rename <desktop> <name>
beaglectl desktop close <desktop>                        # detach (keeps work)
beaglectl desktop shutdown <desktop> --yes               # ends work, then forgets rows (see 3.4)
beaglectl desktop attach <desktop>                       # = reattach; brings a detached desktop back as a tab
beaglectl desktop move <proc> <desktop> [--drawer]       # move a process reference between desktops
beaglectl desktop focus <desktop|proc>                   # ask windows to show it
beaglectl desktop split <proc> [--beside <proc>] [--dir right|down]
beaglectl desktop dock <proc>   /  undock <proc>         # placement = drawer | pane
beaglectl desktop pin <proc> --size 40%  /  unpin <proc> # pinned pane size (live-panes redesign)
```

`<desktop>` is an id, a unique id prefix, or a unique name on the target daemon. `<proc>` is any
Process Address form (§2.2). Output is JSON. The exit status carries the outcome, as `term` already
does. MCP tools mirror these verbs (`desktop_list`, `desktop_new`, `desktop_move`, `desktop_focus`,
`desktop_dock`, and so on) in `tools/beaglectl/mcp.go`. Skills are edited only in
`tools/beaglectl/agent-plugin/` (AGENTS.md says skills have one source).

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
`desktop.shutdown` keeps meaning "forget rows" (unchanged). The new `beaglectl desktop shutdown`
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
  "cause": {"ruleId": "r12", "eventId": "e-…", "hop": 1}   // present when a rule produced it
}
```

**Types** (closed set, extended only by version bump):

| type | data | produced by |
|---|---|---|
| `process.started` | command, kind, parent? | `ProcessRpcHandler` spawn paths |
| `process.state` | from, to (`needs-input` / `working` / `idle` / `stalled`), evidence | `ActivityPublisher` (already computes every transition; today it sends them to the owner only) |
| `process.exited` | exitCode, signal? | `ProcessRpcHandler` exit path (`:1300`) |
| `process.turnEnded` | said? (outcome) | `ActivityPublisher.TrackTurn` |
| `process.output.match` | matcherId, line (≤ 512 chars, scrubbed) | output matchers (§4.3), only for registered patterns |
| `process.notify` | title, body | existing OSC 9/777 path |
| `message.received` | messageId, from, thread | `MessageRpcHandler.HandleSend` |
| `operation.finished` | operationId, state, exitCode | `OperationStore.Finished` |
| `desktop.changed` | op (§3.3) | `DesktopRpcHandler` |
| `pane.opened` / `pane.closed` | paneId, windowId | `pane.*` |
| `timer.fired` | timerId | rule engine timers |
| `custom` | name (≤ 64), payload (≤ 4 KB object) | `beaglectl events emit` |
| `host.connected` / `host.disconnected` | connectionKey | **GUI backend only** (a daemon cannot report its own unreachability) |

`process.state` reuses the activity vocabulary (`lib/utils/activity-state.ts`, AGENTS.md "Activity
state is one vocabulary"). `disconnected` is never emitted by a daemon about itself. The GUI backend
derives it from `host.disconnected`.

**Output is not an event.** Raw output never enters the event stream. Only lines that match a
pattern someone registered do. Without that rule the log becomes a second transcript.

### 4.2 Addressing (selectors)

A selector picks subjects for subscriptions and rule triggers and targets:

```
address:bt://local/3f2a…      exact process (pins an incarnation)
pane:%3                       a pane on the evaluating daemon
desktop:<id>                  every process on a desktop
host:<connectionKey>          every process on a host
tag:team:refactor             processes carrying a tag
role:tester@desktop:<id>      a ROLE slot on a desktop: survives restart (new address, same role)
*                             everything the evaluator can see
```

**Tags** are set by `beaglectl tag <proc> team:x role:y`, by `--tag` on `op start` / `term spawn`, or
by the tmux team spawner. They are stored on the daemon (in memory for the live process, mirrored
into the desktop row's payload so restart carries them). A tag is a label, never an authorization.

### 4.3 Rules: "when X then Y"

```yaml
id: r12
name: "tester asks → ping lead"
when:  {type: process.state, subject: "role:tester@desktop:D1", to: needs-input}
if:    {for: 10s}                         # optional: condition must hold (debounce), or "unless" selector
then:
  - {do: message.send, to: "role:lead@desktop:D1", text: "tester is waiting: {{subject.name}}"}
  - {do: ui.raise, target: subject}       # grow/pulse pane, ring + Inbox
limits: {perMinute: 6, cooldown: 30s}
enabled: true
scope: daemon                              # where it runs (see 4.4)
```

**Actions**, a closed set. Each maps to an existing RPC, so a rule can never do anything a client
could not already do:

| action | existing mechanism |
|---|---|
| `message.send` (mailbox or typed) | `msg.send` (typed refused unless idle or needs-input, as today) |
| `keys.send` | `process.input`. **Opt-in per rule** (`allowKeys: true`), and only to a process whose state is `idle` or `needs-input` |
| `op.start` | `process.run` / `op start` (command line stored in the rule) |
| `process.restart` | the reporter's restart (§2.4) |
| `process.kill` | `process.kill` (opt-in `allowKill: true`) |
| `signal` | `msg.signal` (tmux wait-for channel) |
| `notify` | toast + OS notification through the existing attention path |
| `ui.raise` / `ui.focus` / `ui.drawer` / `ui.pane` | `desktop.focus` / `desktop.setPlacement` |
| `emit` | `custom` event (for chaining rules) |
| `webhook` | **not in v1** (outbound network from the daemon is a new capability; decision 5) |

**Output matchers.** A rule whose trigger is `process.output.match` registers a matcher (a regex
with a timeout, `RegexOptions.NonBacktracking`, ≤ 32 per process, ≤ 256 per daemon) on the target
process's output pump. The pump runs it on decoded lines **after** the screen is fed, off the PTY
read path, through a bounded channel. A full channel drops matches and counts the drops, following
the TranscriptStore append pattern.

### 4.4 Where rules run (decision)

**Rules run on the daemon that owns the trigger's subject.** A rule whose trigger and actions are
all on one host survives GUI death, VPN drops and laptop sleep. This covers most of what the user
asked for: agents and teammates on one host coordinating.

**Cross-host rules** (trigger on host A, action on host B) run in the **GUI backend** (`scope: gui`)
and are marked as such in every UI and CLI listing ("runs while BeagleTerm is open"). The
alternatives were:

- *Daemon-to-daemon forwarding.* Rejected. Daemons have no trust relationship with each other today,
  and creating one (keys, routes, NAT) turns a single-user tool into a mesh with a much larger threat
  model.
- *Forward through the GUI but persist on the source daemon.* This is what is proposed, refined:
  the **trigger half** is installed on A's daemon as a daemon rule whose action is
  `emit {name: "xhost:r12"}`, so the detection itself survives GUI death and is logged on A. The
  GUI backend subscribes to `custom` events named `xhost:*` and performs the B-side action. If the
  GUI was closed, A's event log holds the missed `xhost:` events. On reconnect, the GUI backend
  replays unhandled ones younger than the rule's `catchUp` window (default: none, so a stale "tester
  waiting" ping from yesterday is not delivered). Missed deliveries are shown, not silently
  replayed.

Trade-off, stated plainly: cross-host automation needs the GUI open (or caught up on reopen), and
same-host automation does not. A future step could run a headless GUI-backend host, but that is out
of scope.

### 4.5 Persistence of rules

- Daemon rules: `<data dir>/rules.json` on the owning daemon, written atomically (temp + fsync +
  rename), bounded at 256 rules, 16 KB each. Rules are user configuration, so this is core data with
  no retention. The bounds are framing bounds, refused when exceeded, never evicted.
- GUI-scope rules: the GUI's settings store, the same place as other user configuration.
- A rule records `createdBy` (`cli@host`, `ui`, `mcp`) and `createdAt`.
- **Instance isolation holds.** Rules live under the instance's data directory, so an E2E instance
  never fires a developer's rules.

### 4.6 Loop and storm protection

1. **Hop limit.** An event produced by a rule action carries `cause.hop = parent.hop + 1`. Rules do
   not fire on events with `hop ≥ 4`, and the refusal is logged as `rule.suppressed {reason:"hops"}`.
2. **Per-rule rate limit.** A token bucket (`perMinute`, default 6, max 60) plus `cooldown`. When a
   rule exceeds it for three windows in a row, it **auto-disables** and raises a needs-input Inbox
   item ("rule r12 disabled: firing 60×/min"). No automation can quietly spin.
3. **Dedupe.** The same `(ruleId, subject, type, data.to)` within the cooldown fires once.
4. **Self-trigger guard.** A rule's own action does not re-trigger the same rule on the same subject
   (`cause.ruleId == rule.id` is skipped), for example a `message.send` to the trigger's own subject
   that would emit `message.received`.
5. **Global budget.** ≤ 600 actions/min per daemon. Beyond that, actions are refused and counted.
   The budget is reported in `health` next to `sessionManagers`.
6. **Engine isolation.** Actions run on their own bounded queue with a per-action timeout. They never
   run on a PTY read loop or the activity poll, and they get no ordering key that could stall a
   stream (DispatchOrdering rule: a stateless action takes no key, a keyed action takes the target's
   key like any client request).

### 4.7 Security

The threat model is AGENTS.md's: **an authenticated client is the threat**, and the daemon runs as
the user.

- Rules execute **as the user, through the same RPC surface a client has**. They gain no capability
  a client lacks. `op.start` from a rule is exactly as powerful as `beaglectl op start`. That is the
  baseline.
- **What is new is persistence:** a malicious local process could plant a rule that runs later,
  after the process is gone. Mitigations:
  - Creating or enabling a rule with `op.start`, `keys.send`, `process.kill` or `allowKeys` **from a
    non-GUI client** puts it in `pending-approval`. It shows in the Inbox ("New automation from
    buildhost2 CLI wants to run `make deploy` when …") and does nothing until approved in the UI. Rules
    whose actions are message, notify, ui or emit become active at once, since those are within
    what any client can already do in one call.
  - A rule created on host B can only act on host B (§4.4). The GUI backend refuses to perform a
    cross-host action for a rule that was not approved in the UI. **A remote host can never make
    the GUI machine run something.** Rules arriving over an SSH-forwarded socket get no reach back
    into Windows.
  - Error replies use `RpcErrorScrub` and allowlisted text. The event log stores scrubbed `data`
    (bounded strings, no environment, no secrets). `secret.*` values never enter events. An
    `op.start` action may name secrets by key only, through the existing `--secret` path, which is
    subject to the host's secret allowlist.
  - `custom` event payloads are bounded (4 KB) and validated as objects before storing, following
    the `desktop.recordAttachment` payload rule (`DesktopRpcHandler.cs:280-287`).
- Typed delivery keeps today's guard: refused unless the target is idle or needs-input. `keys.send`
  inherits the same guard and adds the opt-in.

### 4.8 Observability: the event log

- Each daemon appends every event, plus `rule.fired`, `rule.suppressed` and `rule.failed`, to
  `<data dir>/events/<yyyy-mm-dd>.jsonl` through one bounded writer (the TranscriptStore channel
  pattern, appends droppable and counted).
- **This is incidental data,** so it gets retention and size limits, per the storage rule: keep 7
  days **and** ≤ 64 MB total (`BEAGLE_EVENT_LOG_DAYS`, `BEAGLE_EVENT_LOG_BYTES`), whichever bound
  hits first, pruning oldest whole files. Before rotating, the writer checks free space and skips
  (and counts) appends below a floor. `BEAGLE_EVENT_LOG=off` disables it. Records and transcripts
  are never subject to these limits, and the event log never deletes a transcript.
- A rule's last 50 firings are kept in memory for the UI. History beyond that comes from the log.

### 4.9 Code surface

**RPCs (daemon):** `events.subscribe {selectors[], types[], sinceId?}` (a fan-out subscription
modeled on `operation.subscribe`: bounded per client, cleaned up on disconnect, a gap reported as
`events.gap {fromId}` when `sinceId` is older than the in-memory ring), `events.unsubscribe`,
`events.emit {name, payload, subject?}`, `events.query {selectors, types, since, until, limit}` (from
the log), `rules.list|add|update|remove|enable|disable|test {ruleId, event}` (`test` dry-runs a rule
against a synthetic event and returns the actions it **would** take). New handlers go in
`SessionServer/Events/` (`EventBus`, `EventLog`, `RuleEngine`, `EventRpcHandler`, `RuleRpcHandler`),
not in `SessionServer.cs` (god-objects rule).

**CLI:**

```
beaglectl events watch [--host H|--all-hosts] [--type process.state] [--subject desktop:D1] [--json]
beaglectl events emit <name> [--json-payload '{…}'] [--subject <proc>]
beaglectl events query --since 1h [--type …]
beaglectl rule add -f rule.yaml | rule add --when 'role:tester needs-input' --then 'msg role:lead "…"'
beaglectl rule list | show <id> | rm <id> | enable <id> | disable <id> | test <id> --event e.json
beaglectl tag <proc> team:x role:y
beaglectl term wait …   # rewritten on events.subscribe; keeps the 500 ms poll as fallback for older daemons
```

`--all-hosts` from the GUI machine fans out through the relay to every host in the GUI's connection
list (read from the daemon's known hosts, not from GUI state). From inside a remote terminal it
means "this host".

**MCP:** `events_watch` (long-poll with `wait_seconds`, like `message_read`), `events_emit`,
`rule_list`, `rule_add`, `rule_set_enabled`, `rule_remove`. Rules added over MCP follow the CLI's
approval rule (§4.7).

The **schema** lives in `docs/features/events.md` as the contract, plus a JSON Schema file
`tests/fixtures/event-schema.v1.json` that both the C# and Go tests validate against.

### 4.10 UI surface

- **Automations panel** (left rail lens, next to Inbox): the list of rules with on/off toggles, where
  each runs (host chip; "runs while open" badge for GUI scope), last fired, fire count, suppressed
  count, and pending-approval rules at the top. Editing uses a structured form (trigger, selector,
  condition, actions) with a YAML view for the same object. The form never produces something the
  CLI cannot express.
- **Live event stream** in the same panel: filterable by host, desktop, process and type, read
  through `fleet` from each daemon's `events.subscribe`, paused while scrolled up, capped at 2,000
  rows in memory.
- **Per-pane quick actions:** the pane header menu offers "When this… → needs input / finishes /
  prints… → then… notify me / message <pane> / run… / move to drawer / restart". This writes a
  normal rule with `subject: address:` (or `role:` when the pane has a role tag).
- **Rules on the things they affect:** a small automation glyph on a pane header and drawer item when
  a rule targets it as subject or action target. Hovering lists the rules, and clicking opens the
  panel filtered to them. A rule that just fired flashes the glyph once (no chime: attention is
  reserved for needs-input).
- **Inbox:** pending-approval rules, auto-disabled rules, and rule failures appear as needs-input or
  To review rows, through the same `buildInbox` sources.

---

## 5. Fit with the live-panes and drawer redesign

The redesign and this proposal share one input: **`process.state` from the fleet view**.

- **Pane sizing** is a pure function `sizeOf(pane) = f(focused, state, pinned, userSize)` over
  registry rows. Focused is large, needs-input grows and pulses, working is mid, idle or exited is a
  strip, and a pinned size wins. Because state comes from daemon events, a CLI `desktop pin` or a
  rule's `ui.raise` changes sizes in every open window the same way.
- **Small panes** render `process.preview` text (the daemon's screen snapshot, already serialized by
  `TerminalSerializer`) and upgrade to an xterm on focus. The registry tells the layout which panes
  are live, so the WebGL budget is spent on the focused and needs-input panes first.
- **Drawer rings** are registry rows with `placement = drawer`, plus the **Unplaced** group (§2.5).
  A collapsed drawer still renders one ring per row. Needs-input raises the ring and the Inbox item
  from the same event, and ending a process plus dismissing its record is the only removal.
- **`ui.*` rule actions and CLI verbs are layout writes** (`desktop.setPlacement`, `desktop.focus`),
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
  frontend gets `desktop-sync.ts` with the pending/echo logic. `beaglectl desktop
  list|new|rename|close|attach|move|focus|dock|undock` plus MCP mirrors and a skill. Dock membership
  moves to the daemon with a one-time `ui:pref` import. `term rename|split` are rerouted to the
  daemon, with the control socket kept as fallback.
- **Owners:** `SessionServer/DesktopRpcHandler.cs`, `App/Handlers/DesktopBackend.cs`, `LayoutHandler.cs`,
  `stores/desktop-sync.ts` (new), `stores/dock.svelte.ts`, `tools/beaglectl/desktop.go` (new).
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
  the Unplaced drawer group, and the "every live row is rendered" invariant test. CLI `beaglectl ps
  [--all-hosts]` (name open; `term list --all-hosts` is the alternative).
- **Tests:** address vectors in three suites, registry seeding and reconnect (stale rows kept),
  ended-process rows retained until dismissal, the invariant property test.
- **Risks:** `ActivityPublisher` pushes only to owners today, so the registry needs `events.subscribe`
  (P3) to see non-owned processes. In P2 the registry polls `process.listActivity` on a 2 s interval
  per host, bounded and only while connected, and P3 replaces the poll. Migration risk on
  `desktops.db`: additive columns only, per the "migrations must not remove" lesson.

### P3: Event bus, stream, and watch

- **Build:** `EventBus` (in-memory ring of 4,096 events per daemon), producers wired at the existing
  sites (activity transitions, exit, turn end, message, operation, desktop, pane), `events.subscribe
  |unsubscribe|emit|query`, the bounded `EventLog` with 7-day / 64 MB retention, `beaglectl events
  watch|emit|query`, MCP `events_watch|events_emit`, `term wait` on subscribe, and the registry
  switching from poll to subscribe. Tags (`beaglectl tag`).
- **Tests:** a subscription receives events for non-owned processes. The gap marker appears when
  `sinceId` has been evicted. Log retention prunes by age and by size, and skips appends below the
  free-space floor. Schema validation in C# and Go. test-hygiene R4: every awaited subscription read
  is bounded.
- **Risks:** emitting from `ActivityPublisher` must not change who gets `process.activity` (owners
  keep their push, and the bus is additive). Output must stay out of the log (only matcher hits, P4).

### P4: Rules engine and Automations UI

- **Build:** `RuleEngine` (daemon scope), `rules.json` persistence, the action executors over existing
  RPCs, the protections in §4.6, approval gating in §4.7, output matchers on `PtyOutputPump`,
  GUI-scope cross-host rules with the `xhost:` emit split, CLI `rule …`, MCP mirrors, the Automations
  panel, per-pane quick actions, rule glyphs, and Inbox rows.
- **Tests:** loop (A→B→A) stops at the hop limit. The rate limit auto-disables and raises the Inbox.
  A rule from the CLI with `op.start` stays pending until UI approval. A cross-host action is refused
  without UI approval. A daemon rule fires with no GUI attached (in-process daemon test). The matcher
  channel drops under flood without blocking the PTY read (an R3-safe lower-bound assertion). E2E
  `automations.spec.ts`: quick action "when needs input → notify" fires on the fake prompt fixture.
- **Risks:** this is the security-sensitive phase. Run `/security-review` and the
  `ce-security-lens-reviewer` on the PR. Regex DoS is handled with NonBacktracking plus a timeout.
  User confusion over where a rule runs is handled by making scope visible everywhere.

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

**Order rationale.** P1 answers ask 1 outright and builds the change channel that P4's `ui.*`
actions and P5's layout need. P2 answers ask 2. P3 alone gives scripts `events watch`, which is
valuable before any rules exist. P4 needs all of P1 through P3. P5 can start in parallel with P3
once P1 lands. It depends on P2's registry for rings, and on P3 only for push latency, since it can
run on P2's poll.

---

## 7. Decisions

Settled with the user before P1 was built.

1. **tmux `new-window` opens a new desktop; `split-window` opens a pane.** A tmux window is a
   desktop. (The recommendation was a pane; overruled.) See 3.6.
2. **A CLI edit of a desktop another host owns goes through the open window**, automatically. With
   no window attached it fails with a clear message naming the owning host. No daemon-to-daemon
   links.
3. **Cross-host rules run only while BeagleTerm is open** (P4). The trigger half still runs and logs
   on the source daemon; missed cross-host actions are shown on reopen, not replayed. Same-host rules
   run with the GUI closed.
4. **A CLI or rule switches the active tab only when the window already has focus.** Otherwise it
   lights the tab and ring and never steals focus. This also covers a desktop another client
   creates: it opens as a tab without being activated.
5. **No webhooks in v1.** The closed action set over existing RPCs; a rule can `op.start` a script
   that calls out, after UI approval.
