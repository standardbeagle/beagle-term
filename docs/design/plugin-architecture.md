# Plugin architecture, and fleet as the first plugin

Status: proposal. Docs only; nothing here is built yet.

The user's brief: *"none of the fleet setup should be built in, this is a general purpose terminal
that is going to need to support other setups. ideally the entire fleet management setup should be
buildable as a plugin, I want maximum extensibility."*

This document has five parts:

1. An inventory of every fleet touchpoint on `main` (at `412060dd`) and in the open PRs.
2. The extension points that already exist.
3. Each touchpoint classified.
4. A plugin architecture that covers every layer fleet touches.
5. A phased plan that ends with fleet built and shipped separately. Every phase ships with every
   fleet feature still working.

The open decisions are at the end.

The design follows rules this repository already enforces:

- **The core decides from facts; wrappers pass facts.**
- **Ownership is not lifetime.**
- **The bridge is the lifetime boundary.**
- **A caller is who its token proves.**
- **Public errors are allowlisted.**
- **Every location has one owner (`BeagleTermPaths`).**

A plugin system that let a plugin skip any of these would bring back defects this codebase has
already paid to remove. Where the design looks strict, that is usually the reason.

---

## 1. Inventory: where fleet lives today

`git grep -il fleet origin/main -- src tools` matches 78 files. Seventeen of them only use the
*word*: a desktop named "fleet" in a test, an incident described in a comment, an SSH config file
called `fleet.conf`. Those are marked *incidental* below and need no change.

### 1.1 Session server (daemon), about 3,900 lines

| File | What it is | Lines |
|---|---|---|
| `SessionServer/Fleet/FleetLeaseTable.cs` | FIFO lease table: resources by name or kind, capacity, TTL, queued and held | 383 |
| `SessionServer/Fleet/FleetResourceFile.cs` | The lease resources on disk (`fleet-resources.json`), written atomically | 73 |
| `SessionServer/Fleet/FleetRpcHandler.cs` | `fleet.lease/renew/release/status/resources/addResource/removeResource/forwardResult`. Two modes: owner of the table (local daemon) or forwarder through the window (WSL/SSH daemon). Caller identity, `onBehalfOf`, `OnProcessGone` | 472 |
| `SessionServer/Fleet/FleetRpcHandler.Allocation.cs` | `fleet.allocation/subscribe/unsubscribe/reserve/unreserve/cancel`, with the same identity rules | 277 |
| `SessionServer/Fleet/FleetAllocations.cs` | Per-daemon owner. Runs the host's tman poller, holds, the agent-slot gate and the launcher wrap. On the aggregating daemon it also builds the snapshot and pushes `fleet.allocationChanged` | 425 |
| `SessionServer/Fleet/FleetHolds.cs` | The tman holds BeagleTerm supervises: reservations and agent slots. Child processes, bind and release | 499 |
| `SessionServer/Fleet/FleetAggregator.cs` | Builds the `FleetSnapshot` as a pure function, plus its wire records | 273 |
| `SessionServer/Fleet/FleetInventory.cs` | Parses `machines.kdl` (with a private KDL reader) and `FleetLocality` ("is this entry me?", decided by address) | 446 |
| `SessionServer/Fleet/FleetMachinePoller.cs` | Polls one machine, wakes on `tman watch` | 202 |
| `SessionServer/Fleet/FleetUsage.cs` | Recent use per machine and host (the dock's sparklines) | 233 |
| `SessionServer/Fleet/TmanExec.cs` | Runs tman locally, over `ssh` or through `wsl.exe`, with bounds | 243 |
| `SessionServer/Fleet/TmanJson.cs` | tman's JSON (queue, ls, hold lines, watch) | 231 |
| `SessionServer/ProcessRpcHandler.Fleet.cs` | **The spawn seam.** `AdmitThroughFleetAsync`: an agent program waits for an agent slot (`process.slotWaiting`). A launcher-started command is wrapped in `tman run`. Also `FleetAgentFacts` for the agents tree | 143 |
| `SessionServer/ProcessRpcHandler.cs` L449-513 | Calls the seam from `process.spawn`, and puts `fleet = admission.Wire` in the spawn reply | — |
| `SessionServer/SessionServer.cs` L95, L130, L257, L345, L483, L507-555, L1309 | `WireFleet()` builds the table, the resource file, the allocations and the inventory seeding. Also calls `OnProcessGone` and cleanup | — |
| `SessionServer/DispatchOrdering.cs` L233-239 | 14 `fleet.*` methods listed as `Unordered` | — |
| `SessionServer/Events/EventBus.cs` L62-82 | 7 `fleet.*` event type constants | — |
| `SessionServer/SessionManagerInstance.cs` L1069 | *incidental* (a comment) | — |

### 1.2 GUI backend

| File | What it is |
|---|---|
| `App/Handlers/FleetMessageHandler.cs` (118) | `fleet:status/release/allocation/cancel/reserve/unreserve`. Relays to the local daemon as the window, adds `force:"user"`, keeps an allowlist of user-facing reasons, and routes `cancel` by session manager |
| `App/Handlers/DaemonDesktopBackend.Fleet.cs` (163) | Performs a remote daemon's `fleet.forwardRequested` on the local daemon with `onBehalfOf`. Subscribes to fleet events and allocation pushes, then relays `fleet:changed` / `fleet:allocationChanged` |
| `App/Handlers/DaemonDesktopBackend.Live.cs` L107, L178-186 | Dispatches the notifications above, hard-coded by name |
| `App/Handlers/ProcessHandler.cs` L43, L256-260 | Maps `process.slotWaiting` to `process:slotWaiting`. Passes `correlationId`, `launch` and `kind` to the daemon's fleet decision |
| `App/Handlers/BridgeRequestPipeline.cs` L201 | `SlotCancelledCode = "slot-cancelled"` |
| `App/MessageRouter.cs` L229 | Registers `FleetMessageHandler` |
| `BeagleTerm.Core/Utilities/BeagleTermPaths.cs` L94-121 | `FleetResourcesPath` and `FleetMachinesPath`. The second is `~/.config/fleet/machines.kdl`, dev-setup's file, and is not per instance |
| `Pty/Transport/SshConfigPreprocessor.cs` | *incidental* |

### 1.3 Frontend, about 4,700 lines

| File | What it is |
|---|---|
| `components/fleet/` `FleetPanel`, `FleetHostCard`, `FleetAllocations`, `FleetAgentTree`, `FleetBudgetBar`, `FleetSparkline`, `FleetDockLines`, `fleet-fixtures.ts` + 2 mounted tests | The Fleet panel and the dock's per-host lines |
| `stores/fleet-allocation.svelte.ts`, `stores/fleet-leases.svelte.ts` (+ tests) | Snapshot and lease stores, and the panel's open state |
| `types/fleet.ts`, `utils/fleet-view.ts`, `utils/fleet-dock-lines.ts` (+ tests) | Wire types and view derivations |
| `utils/fleet-search-source.ts` | "Fleet" in the go-to overlay |
| `utils/code-search-source.ts` L14, L186 | Registers that source among the core ones |
| `App.svelte` L28, L59-61, L184-192, L564-565, L737, L1087-1088 | Mounts `FleetPanel`, `focusFleetAgent`, starts `slotWaitStore` |
| `components/DockSidebar.svelte` L44-47, L103-120, L190 | Lease cards, `FleetDockLines`, and leases counted in `contentCount` |
| `stores/slot-waits.svelte.ts`, `components/SlotWaitStrip.svelte` (+ test) | The "waiting for an agent slot" strip on a block, with Cancel |
| `components/InlinePtyTerminal.svelte` L54-55, L191-197, L1406-1407 | Mounts the strip |
| `stores/desktop.svelte.ts` L1281 | `SLOT_CANCELLED` ends the inline spawn |
| `stores/desktop-sync.ts`, `stores/tmux-panes.test.ts`, `utils/pane-layout.test.ts`, `stores/desktop-sync.test.ts` | *incidental* |

### 1.4 beaglectl and agent plugin

| File | What it is |
|---|---|
| `tools/beaglectl/fleet.go` (600), `fleet_alloc.go` (473), `fleet_mcp.go` (278) + tests | `beaglectl fleet lease/renew/release/status/resources/top/reserve/unreserve/cancel/hook`, and 8 MCP tools |
| `main.go` L109, L220-222 | Verb dispatch and usage text |
| `mcp.go` L277 | `fleetMCPTools()` in the tool list |
| `client.go` L76-81 | `"fleet."` in `callerTokenMethods` (methods that carry the terminal's token) |
| `secret.go` L324 | `"fleet"` in `knownCommands` |
| `op_start.go` L163 | `launch: "operation"`, a fact for the fleet decision. Already generic |
| `agent-plugin/beagleterm/skills/beagleterm-fleet/` | The fleet skill |
| `agent-plugin/beagleterm/hooks/hooks.json` | `beaglectl fleet hook pre-agent` and `subagent-stop` |
| `agent-plugin/.../beaglectl`, `beagleterm-agent-teams`, `beagleterm-desktops` SKILL.md | Cross-references |
| `agent_plugin_test.go` | Drift test that ties skills to `main.go`'s verbs |
| `tmux_layout.go`, `desktop_test.go`, `tmux_test.go` | *incidental* |
| `tools/lint/event-subscription-allowlist.txt` | 5 entries for `FleetHolds` / `FleetMachinePoller` |

### 1.5 Tests, fixtures, docs

- `tests/BeagleTerm.Tests/Fleet/` (6 files, 1,666 lines).
- `DaemonDesktopLiveTests.cs` (fleet forwarding).
- `EventSchemaTests` with `tests/fixtures/event-schema.v1.json` (fleet event types).
- `tests/fixtures/fleet-snapshot.v1.json` and `fleet-machines.kdl`.
- `tests/playwright/fixtures/fake-tman/` and `tests/fleet-allocation.spec.ts`.
- `docs/features/fleet-allocation.md`, `fleet-leases.md`, the fleet rows of `events.md`, and `docs/fleet/prompts`.

### 1.6 Open PRs that add fleet code

| PR | Scope | Core seams it adds |
|---|---|---|
| #32 | Report an unreachable machine by its last lines (+28/-4) | None (`FleetMachinePoller.cs`) |
| #33 | A stale slot wait continues by itself; Retry now / Start again (+1531/-81) | New `Fleet/RefusedSpawns.cs`, `Fleet/SlotRetake.cs`. Also **core frontend**: `ExecutionBlock`, `SlotStartAgain`, `output-groups.ts`, `execution-actions`, `process.svelte.ts`, `types/terminal.ts`, and more `ProcessRpcHandler` / `BridgeRequestPipeline` |
| #35 | Over-use check: tell the agent, then ask the user (+1384/-12) | New `MessageRpcHandler.SendFromDaemonAsync` (the daemon messaging a terminal). `SurfaceRpcHandler.DaemonQuestionAnswer`, which checks `Fleet.FleetOveruse.QuestionIdPrefix` by name. `inbox-open.ts` |
| #34 | Dock sparklines | Already merged (`4faeb0f2`) |

---

## 2. What already exists for extension

### 2.1 The frontend plugin system

- **Where from.** `PluginService` (GUI, `src/BeagleTerm/Plugins/`) scans
  `BeagleTermPaths.PluginsDirectory` (the `plugins` path setting, `BEAGLE_PLUGINS_DIR`, else
  `~/.beagleterm/plugins`). It loads each `<dir>/manifest.kdl` (`KdlManifestParser`: name, version,
  author, description, license, `widgets`, `beagleterm { min-version }`). The disabled list is kept in
  `plugins.kdl`. Assets are served at `/plugins/<name>/<path>` by `DevServer` and
  `PackagedResourceServer`, with a traversal check in `GetPluginAsset`.
- **How loaded.** `plugins:list` → `pluginRegistry` (`stores/plugins.svelte.ts`). A widget's
  component is loaded with `import()` the first time it renders (`PluginWidgetWrapper`).
- **What it can contribute** (`plugins/types.ts`, `plugins/api.ts`): widget kinds, and through the
  `api` prop handed to a widget, `send` / `on` namespaced as `plugin:<name>:<type>`,
  `showNotification`, `codeIntel`, `registerSearchSource` (go-to overlay) and `registerPanelKind`
  (widget panels that persist and refill). Each registration is tracked and undone on disable
  (`disposePluginResources`).
- **Backend half.** `PluginsHandler.HandlePluginMessage` turns `plugin:<name>:<type>` into a
  PowerShell event (`BeaglePluginMessage`) in **one GUI-side runspace**. Replies go out through
  `Send-BeaglePluginMessage`. See `examples/plugins/docker-widget`.
- **Trust model: none.** Installing means copying a directory. There is no consent, no permission
  list and no integrity check. Plugin JS runs in the page's origin with everything the window can
  do. The `plugin:` prefix prevents name *collisions*; it is not a boundary.

Gaps that matter for fleet:

1. **No entry point.** Code runs only when one of the plugin's widgets renders, so a plugin cannot
   register a command or a dock section at startup.
2. **No contribution points** for overlays or sidebar panels, dock sections, status items, block
   decorations or commands.
3. **The backend half is GUI-side.** It is a GUI runspace, so it dies with the GUI. The bridge is
   the lifetime boundary, and this is the wrong side of it: anything stateful has to live in a
   daemon.
4. **Bundles carry their own Svelte** (`external: []` in the example's `vite.config.ts`), so two
   Svelte runtimes share one page. A host component cannot safely render a plugin's Svelte
   component without a pinned, shared runtime.
5. **No remote reach.** Nothing reaches a WSL or SSH daemon.

### 2.2 Daemon APIs that external processes already use

beaglectl, agents and scripts drive these over the daemon socket. They are extension points in
practice already, and a daemon-side plugin should be one more client of them:

| API | What it gives an extension | Where |
|---|---|---|
| Caller identity | `BEAGLE_PROCESS_TOKEN` → `callerToken` → a proven process id (`CallerIdentity.Self`) | security requirement 6 |
| `events.*` | A typed, bounded, logged event stream with filters. `events.emit` for `custom` events | `Events/EventBus.cs`, `docs/features/events.md` |
| `surface.*` | Pinned notes, tables, charts, forms and sandboxed HTML (`SurfaceFrame`, `sandbox="allow-scripts"`), with actions answered back | `docs/features/surfaces.md` |
| `msg.*` | Mailboxes between processes | `MessageRpcHandler` |
| `operation.*` / `op start` | Commands that outlive the caller, carrying `launch` facts | `OperationRpcHandler` |
| `check.*` | Build/test/lint results | `docs/features/checks.md` |
| `process.listActivity`, lineage, tags | Live processes and their activity states, never their output | `ProcessRpcHandler.*` |
| `window.call` | Ask ONE attached window to open or drive overlays | `WindowCallRpcHandler`, `WindowRequests` |
| `desktop.forward` / `fleet.forwardRequested` | Have the window perform a request on another daemon | `DesktopForwarding`, `WindowRequests` |
| The `$/progress` heartbeat, `$/cancelRequest`, `DispatchOrdering` | Deadlines on silence, cancellation, per-stream ordering — for every method | `RequestProgress`, `ClientRequestCancellations` |
| The agent plugin | Skills, hooks, `beaglectl mcp`, `CLAUDE_CODE_PLUGIN_DIRS` per terminal | `tools/beaglectl/agent-plugin`, `AgentPluginEnvironment` |

**The main finding:** fleet's hardest requirement is *one table every host's agents see, while
daemons never talk to each other*. It is already met by a mechanism that has nothing to do with
fleet: proven caller, then `WindowRequests`, then the window performs the request on the local
daemon with `onBehalfOf`. `desktop.forward`, `window.call` and `fleet.forwardRequested` are three
copies of it. Making that a *generic, declarable routing rule* is most of what a daemon-side
plugin needs.

---

## 3. Classification

**K** = generic primitive the core keeps (or gains), usable by any plugin.
**M** = fleet-specific, moves to the plugin.
**S** = hard-coded seam that needs a new extension point.

| Touchpoint | Class | Becomes |
|---|---|---|
| `FleetLeaseTable`, `FleetResourceFile`, lease RPCs | **M** | Plugin daemon process, on the home daemon (see §4.3). See the note below on why the table itself is not a core primitive |
| `FleetAllocations`, `FleetHolds`, `FleetAggregator`, `FleetInventory`, `FleetLocality`, `FleetMachinePoller`, `FleetUsage`, `TmanExec`, `TmanJson` | **M** | Plugin daemon process. The per-host part runs on every daemon; the aggregator runs on home |
| Window forwarding in `FleetRpcHandler` and `DaemonDesktopBackend.Fleet` (`fleet.forwardRequested`, `onBehalfOf`, the reason allowlist) | **S → K** | **Home routing**: a method declared `route "home"` is forwarded by the core (§4.3). One copy instead of three |
| Caller proof in `FleetRpcHandler` (token → process, window check, `force:"user"`) | **K** | The core proves the caller and hands the plugin a `caller` record. The plugin never sees a token |
| `OnProcessGone` calls from `SessionServer` | **S → K** | Plugins subscribe to `process.exited` (already an event). The core also sends `plugin.processGone` for processes the plugin has *bound* (below) |
| `AdmitThroughFleetAsync`, `FleetAdmission`, `process.slotWaiting`, `slot-cancelled`, `fleet` in the spawn reply | **S** | **Spawn admission hook** (§4.4). The core keeps the mechanism (wait, notify, cancel, bind, abandon). The plugin keeps the decision. `process.slotWaiting` becomes `process.admissionWaiting` |
| `ActivityClassifier.IsAgentProgram`, the `launch` / `kind` facts, `correlationId` on spawn | **K** | Facts the core already decides; they go to the hook unchanged |
| `FleetAgentFacts` (agent terminals, report-to parent, pane leader, activity) | **K** | A core read, `process.listActivity {include:["agent","parent","paneLeader"]}`. Facts any agent-orchestration plugin wants |
| `DispatchOrdering` fleet entries | **S** | Generated from the manifest's method declarations (§4.2) |
| `EventBus` fleet constants, the fleet rows in `event-schema.v1.json` | **S** | Event types the plugin declares, namespaced, each with a schema fragment (§4.5) |
| `BeagleTermPaths.FleetResourcesPath` | **S** | `BeagleTermPaths.PluginDataDirectory(id)`, per instance (§4.6) |
| `BeagleTermPaths.FleetMachinesPath`, `FLEET_MACHINES_FILE` | **M** | A plugin setting (`inventory`), default `~/.config/fleet/machines.kdl` |
| `BEAGLE_FLEET=off` | **K** | Enable/disable a plugin (`plugins.kdl`, `BEAGLE_PLUGINS=off` for tests) |
| #35's `SendFromDaemonAsync`, `DaemonQuestionAnswer` | **K** (renamed) | A plugin as a **sender identity** for `msg.send`, and **plugin-owned surface questions** answered back to the plugin (§4.7) |
| `FleetMessageHandler` | **S** | A generic GUI relay `plugin:rpc` → daemon, limited to the plugin's declared methods (§4.8) |
| `DaemonDesktopBackend` fleet subscription and push relay | **S** | A generic push relay. The plugin declares `push "allocationChanged" from="home"` and the GUI subscribes once per bridge |
| `FleetPanel`, `FleetHostCard`, `FleetAllocations.svelte`, `FleetAgentTree`, `FleetBudgetBar`, `FleetSparkline`, `fleet-view`, `types/fleet`, stores | **M** | Plugin frontend bundle |
| `App.svelte` mount and `focusFleetAgent` | **S** | Overlay contribution, plus a core `api.window.focusProcess(processId)` |
| `DockSidebar` lease cards, `FleetDockLines`, `contentCount` | **S** | Dock-section contribution, whose count adds to `contentCount` |
| `fleet-search-source`, its registration in `code-search-source` | **S** | Command contribution (palette and go-to) |
| `slot-waits`, `SlotWaitStrip`, `InlinePtyTerminal` mount, `SLOT_CANCELLED` in `desktop.svelte.ts` | **K** (renamed) | A core **admission wait** strip, drawn from the hook's data (`text`, `position`, `activity`, actions). It needs no plugin UI, because the wait is a spawn's state and spawns are core |
| #33's Retry now / Start again | **K** | "Re-admit" and "start without admission" become admission actions the core draws and the plugin answers |
| `beaglectl fleet*.go` | **M** | Plugin CLI binary `beaglectl-fleet` (§4.10) |
| `main.go` dispatch, `secret.go` `knownCommands`, `mcp.go` list, `client.go` `"fleet."` | **S** | Verb discovery, tool discovery, and `caller-token` declared per method |
| `fleet_mcp.go` | **M** | MCP tools declared in the manifest. Most map one-to-one to an RPC |
| `beagleterm-fleet` skill, `hooks.json` fleet hooks, cross-references | **M** | The plugin's own `agent-plugin/` tree, added to `CLAUDE_CODE_PLUGIN_DIRS` |
| `PluginService`, `PluginsHandler`, `manifest.kdl`, `plugins.kdl` | **K** (extended) | The manifest grows, the GUI runspace backend is deprecated, and grants are recorded |

**Why the lease table, reservations and the usage feed are not core primitives.** All three look
reusable. But each is about 90% fleet policy: the lease table's name-or-kind matching, TTL and
seeding from `role "e2e"`; reservations, which are tman bookings; and usage, which is a series of
tman's figures. What *is* reusable is underneath them, and that moves into the core: proven
identity, home routing, process-gone notices, admission and per-plugin state. If a second plugin
later needs FIFO turn-taking, a small `BeagleTerm.Plugin.Sdk.Leases` library is the right home,
not a daemon RPC. Putting fleet's table into the core under a generic name would leave fleet's
logic in the core.

---

## 4. Design

### 4.1 Process model

| | In-process .NET assemblies in the daemon | Out-of-process plugins over JSON-RPC on the daemon socket |
|---|---|---|
| **Crash containment** | A plugin's unhandled exception, deadlock, thread-pool starvation or OOM takes down the daemon, **and every PTY session with it**. AGENTS.md already bounds frames (`MaxFrameChars`) so one client cannot do this. | The daemon outlives the plugin. A crash is a restart with backoff, shown in `health` |
| **Isolation** | None. A plugin can read the socket key, the secret vault and every terminal's token, and can call any internal API | Bounded by what the daemon will answer, which is the permission model below. Not an OS boundary: same uid (stated honestly in §4.12) |
| **Language** | C# only, pinned to the daemon's TFM | Any language. beaglectl already proves Go works as a client |
| **Version skew** | `AssemblyLoadContext` plus shared dependencies (System.Text.Json, the PowerShell SDK). A trimmed SC daemon may lack what a plugin needs. Every daemon build is an ABI break | A versioned wire contract with capability negotiation. Skew is a protocol question |
| **Remote hosts** | Must match the FD/SC flavor and RID of each host's daemon (see "FD and SC must not share bin/obj") | Ships per RID like any binary, next to the payload. Can be FD, SC or static (Go) independently of the daemon |
| **Startup cost** | Loads inside the daemon. Competes with PowerShell warmup (`PowerShellWarmup`, about 6.5s cold) | A separate process, started after the daemon listens, at low priority, or lazily on its activation event |
| **Latency** | A function call | One local socket round trip, about 0.1-1ms. Only the spawn hook is on a hot path, and the admission wait itself is human-scale |

**Recommendation: out-of-process, tiered.**

- **Tier 0: declarative.** Manifest only. Commands, settings schema, skills and hooks, MCP tools that
  map to RPCs, CLI verbs that map to binaries. No code runs in BeagleTerm.
- **Tier 1: UI.** An ES module loaded into the window (the existing system, extended in §4.8). It
  is trusted same-origin code, so it needs an explicit `ui` grant (§4.12). A sandboxed-iframe UI,
  the `SurfaceFrame` model, is a later option for untrusted UI.
- **Tier 2: daemon plugin process.** One process per (plugin, daemon), started and supervised by
  that daemon. It connects back over the daemon's own socket with a plugin token and speaks the
  daemon's JSON-RPC. It *serves* its declared namespaces and *calls* the core APIs it was granted.
- **No in-process tier for third parties.** First-party code that must be in-process is core code
  and is reviewed as core code. WASM, Zellij's model, is the natural future tier for sandboxed
  *logic* (§4.15). It does not fit fleet, which has to run `ssh` and `tman`.

Fleet uses all three tiers.

### 4.2 Contribution point: daemon RPC namespaces

A plugin declares every method it serves. The daemon registers each declared method as a proxy
entry in its dispatcher, so these all apply to plugin methods unchanged:

- ordering through `DispatchOrdering`;
- the `$/progress` heartbeat through `RequestProgress`;
- cancellation through `ClientRequestCancellations`;
- the auth-first rule;
- error scrubbing.

A plugin cannot serve a method it did not declare.

```kdl
rpc namespace="fleet" {
    // ordering: "none" | "plugin" (one chain for the whole plugin) | "param:<name>" (a chain per value,
    //           scoped "plugin:<id>:<name>:<value>") | "process" | "session-manager"
    method "lease"    ordering="none"           caller-token=#true route="home" long-poll=#true
    method "renew"    ordering="param:leaseId"  caller-token=#true route="home" long-poll=#true
    method "release"  ordering="param:leaseId"  caller-token=#true route="home"
    method "status"   ordering="none"                              route="home"
    method "reserve"  ordering="none"           caller-token=#true route="local-or-home" mutating=#true
    method "allocation" ordering="none"                            route="home"
    method "cancel"   ordering="param:allocationId" caller-token=#true route="home" cancellable=#false
    reasons {
        reason "not-yours"      "That allocation is held by another terminal."
        reason "force-required" "Releasing another terminal's lease needs force."
        reason "no-tman"        "tman is not installed on that machine."
        // ...
    }
}
```

Rules:

- **Namespaces are reserved.** The core reserves every namespace it serves (`process`, `sm`,
  `desktop`, `events`, and so on) and the `plugin.` prefix. A plugin's namespace is granted at install
  (`rpc:serve fleet`) and two plugins cannot hold one. Fleet keeps `fleet.*`, so every existing
  client — beaglectl, MCP tools, hooks, open PRs — keeps working through the move (open decision 3).
- **Ordering is the daemon's decision, from the declaration.** The rule that "a method with no
  policy fails `DispatchOrderingPolicyTests`" becomes "a manifest method with no `ordering` is
  refused at install". A plugin cannot declare an ordering key outside its own scope, so it cannot
  queue itself behind a core PTY's chain.
- **`cancellable=#true` is opt-in, as `DispatchOrdering.IsCancellable` is**, and the manifest
  validator refuses it on `mutating=#true` methods.
- **What the plugin receives** is the request plus a `caller` the daemon wrote:

  ```json
  {"jsonrpc":"2.0","id":17,"method":"fleet.lease","params":{"target":"win-e2e","reason":"e2e"},
   "caller":{"processId":"p-42","host":"local","clientId":"c-9","window":false,
             "onBehalfOf":null,"grants":["fleet.lease"]}}
  ```

  `processId` is what `callerToken` proved. A claimed `as`/`from` that does not match is refused
  by the core with `not-you` before the plugin sees the request. `window` is true only for the GUI's
  window connection. `onBehalfOf` is set only on a home-routed request performed by a window
  (§4.3), and its host is the bridge the window received the request on.
- **Errors are scrubbed by the core.** A plugin's error must carry `data.reason` from its declared
  set. The message the client sees is that reason's declared text, plus an optional `detail` of at
  most 256 printable characters for `invalid`/`failed`. Anything else becomes
  `{reason:"plugin-failed"}`. This is `WindowCallContract` applied to plugins: a plugin's free
  text never reaches a client.
- **Bounds.** The same frame cap as any client. Per-plugin pending caps (64 by default), a request
  and reply size cap (1 MB by default, raised per method in the manifest up to the frame cap), and
  a per-caller rate limit.

### 4.3 Placement and home routing

Fleet needs two placements at once. That is the general case, so it is declared:

```kdl
daemon {
    run "every-host"   // "home" | "every-host" | "on-demand"
    exec "bin/{rid}/fleet-daemon" args="--serve"
    activation "startup"   // "startup" | "rpc" (first call) | "hook" (before the first spawn it gates)
}
```

- **home** is the daemon beside the window (`--local`). Fleet's leases have always lived there.
- On every daemon the plugin process learns its role in `plugin.hello` (`home` or `host`) and
  decides what to run. Fleet runs the lease table and aggregator only on home, and the gate, holds
  and local poller everywhere.
- **`route="home"`.** On a non-home daemon the **core** forwards the method:
  1. It proves the caller.
  2. It hands the request to one window as `plugin.forwardRequested {plugin, method, params, caller}`
     through `WindowRequests`.
  3. The GUI's generic `PluginForwarding` performs it on the home daemon with `onBehalfOf {host:
     <the bridge it arrived on>, processId}`, checked against the plugin's declared methods. This is
     today's `DaemonDesktopBackend.Fleet` allowlist, generalized.
  4. The answer goes back through `plugin.forwardResult`, and only reasons from the plugin's declared
     set cross.

  The plugin on a non-home daemon never sees a home-routed request. The plugin on home cannot tell
  a forwarded request from a local one except through `caller.onBehalfOf`, which is the point.
  `route="local-or-home"` lets the plugin keep a request: `fleet.reserve` with no machine, or its
  own machine, is booked where it runs.
- **What it cannot do:** the limits fleet-leases.md already states. A remote request needs an
  attached window (`no-window`). Two windows on two computers are two homes. Home's events appear
  on home's stream.

### 4.4 Contribution point: spawn admission hook

This is the one seam where a plugin is in the critical path of a core act. The **mechanism is
core** and the **decision is the plugin's**, which is the core-decides-from-facts rule turned
around: here the core passes facts out and enforces whatever comes back.

```kdl
hooks {
    spawn-admission match="agent-program launcher" wrap-with="tman" first-answer-ms=2000 on-unavailable="start"
}
```

- **When.** `process.spawn` matches when `ActivityClassifier.IsAgentProgram(program)` is true
  (`agent-program`), or when `launch` ∈ {`operation`,`template`,`rerun`} (`launcher`). A command the
  user types is never matched, as today. `fleet:false` on the request becomes `admission:false`.
- **The call.** The core calls the plugin with facts only (the program *name*, never its arguments):

  ```text
  plugin.admitSpawn {admissionId, program, launch, kind, name, parent, spawner, sessionManagerId, correlationId}
    -> {decision:"start"}
     | {decision:"wrap", prefix:["tman","run","--queue","agents","--"], wire:{...}}
     | {decision:"refuse", reason}
     | {decision:"wait", text, position, queue}   // then plugin.admissionUpdate {...} as it changes,
                                                   // ending in start | wrap | refuse
  ```

- **While waiting**, the core sends the requesting client `process.admissionWaiting {correlationId,
  sessionManagerId, plugin, admissionId, text, position, actions:[...]}`. The core's admission strip
  draws it. Cancel is `$/cancelRequest` on the spawn, which the core turns into
  `plugin.admissionCancelled`. #33's Retry now and Start again become `actions` the plugin offers
  and the core relays back to it.
- **Binding.** On start the core sends `plugin.spawnBound {admissionId, processId}`, or
  `plugin.spawnAbandoned {admissionId}` if the spawn failed. This replaces `FleetAdmission.Bind` and
  `Abandon`. The spawn reply carries `admission: {plugin, ...wire}` in place of `fleet`.
- **Wrap is constrained.** A plugin cannot change a command, because that would let it run
  something other than what the block shows. The result must be `prefix + original argv`, the
  prefix's program must be the declared `wrap-with`, and the block shows the full command line.
  This needs the `spawn:wrap` grant.
- **Failure policy.** If the plugin is not running, crashes mid-wait, or misses `first-answer-ms`
  before its first answer, the core applies `on-unavailable`. The recommendation is `start`
  (fail-open) with a note on the block, because a broken plugin must not stop a user's terminals
  (open decision 8). Long waits are fine: the heartbeat keeps the client's deadline alive, and the
  deadline is on silence, not duration.
- **Ownership is not lifetime.** The core records `(processId → plugin, admissionId)`. When a
  plugin process restarts it receives `plugin.resync {bound:[{admissionId, processId, alive}]}`, so
  it can re-adopt slots instead of leaking or double-booking them. A plugin crash never ends a
  terminal.
- **Several plugins** that match the same spawn are asked in a fixed order (install order, which
  the user can change). A `refuse` stops the chain. Wraps compose outermost-last.

### 4.5 Contribution point: events

- **Publish.** `events.emit {type:"fleet.leased", data}` from a plugin token is accepted only for
  types the manifest declares (`events { type "fleet.leased" schema="events/fleet.leased.json" }`),
  and only under the plugin's namespace. The core validates the data against the schema and bounds
  free text (`EventTypes.Bound`). The existing rules hold: no terminal output, message text or
  command arguments, since events are written to a log.
- **Subscribe.** `events.subscribe` with the existing filters, under the `events:read` grant.
  Events already exclude secrets and output, so the grant is low-risk.
- **The schema fixture.** `event-schema.v1.json` keeps the core's types. Each plugin's schema
  fragments are validated by the same C# and Go readers. `EventSchemaTests` gains a test that loads
  a plugin fragment.

### 4.6 Persisted state and settings

- **Data:** `BeagleTermPaths.PluginDataDirectory(PathSettings, instance, pluginId)` returns
  `<data dir>/plugins/<id>/`, which is per instance like everything else under the data dir. It is
  passed as `BEAGLE_PLUGIN_DATA`. Fleet's `fleet-resources.json` moves there. The first start
  **copies** the old file once and never moves it, as the `dev` instance's `sessions.db` copy does.
- **Config:** `<config root>/plugins/<id>/settings.json`, as `BEAGLE_PLUGIN_CONFIG`, per host.
  `paths.conf` gains nothing, because the plugin directories are subfolders of existing settings,
  as `TemplatesDirectory` is.
- **Install location:** the existing `plugins` setting (`PluginsDirectory`), which is not per
  instance. A plugin is the user's software, like a template. Test and E2E instances get a
  controlled set through `BEAGLE_PLUGINS_DIR`, and the test assembly points it at an empty
  directory, as it does `BEAGLE_PATHS_FILE`.
- **Settings with a UI.** The manifest declares a schema subset: `string`, `number`, `bool`,
  `enum`, `path`, `list`, each with a label, a default and a description. The Settings screen
  renders a section per plugin. Changes are written by the core and pushed as
  `plugin.settingsChanged`. Fleet's settings: `inventory` (path), `poll-local-seconds`,
  `poll-remote-seconds`, `overuse-check` (bool), `agent-slot-gate` (bool).
- **Storage discipline.** Plugins write only inside their own directories. Each is bounded (a
  manifest-declared quota, enforced at `health` time and reported, not silently truncated).
  Uninstall asks whether to keep the data.

### 4.7 Messages, surfaces and the inbox from a plugin

#35 needed the daemon to tell an agent something and then ask the user. It got there by adding
fleet-named hooks to `MessageRpcHandler` and `SurfaceRpcHandler`. Generalized:

- `msg.send` from a plugin token has the sender identity `plugin:<id>` (display name from the
  manifest). `mode:"mailbox"` needs `terminal:message`. `mode:"typed"` needs `terminal:type`, which
  is high-risk and asked for separately. It keeps #35's rule: typed only while the terminal is
  `idle`, never at `needs-input`.
- `surface.post` from a plugin token is owned by the plugin (carrier `plugin`). Actions are
  answered to the plugin as `plugin.surfaceAction`. The id prefix is the plugin's own, so
  `SurfaceRpcHandler` stops checking `FleetOveruse.QuestionIdPrefix` by name.
- **Activity states.** A plugin reports items in the shared vocabulary (`disconnected` /
  `needs-input` / `stalled` / `working` / `ready`, `lib/utils/activity-state.ts`). Today those are
  the terminal's `process.reportActivity` and surfaces. The inbox and attention
  (`attention.svelte.ts`) escalate them as they do terminals and agents. A plugin cannot invent a
  sixth state.

### 4.8 Frontend contributions

The existing system gains an **entry module** and **contribution points**. Components are mounted
framework-agnostically, which settles the two-Svelte-runtimes problem without pinning plugins to
the host's Svelte version:

```ts
// plugin.kdl:  frontend { entry "frontend/dist/index.js" }
export function activate(api: PluginAPI): void | (() => void);

interface Mountable { mount(el: HTMLElement, props: Record<string, unknown>): { update(p: Record<string, unknown>): void; destroy(): void } }

interface PluginAPI /* v2, additions to today's */ {
  rpc: {
    /** The plugin's own namespaces (and granted core reads), through rpc.ts: correlation ids, deadlines on
     *  silence, rpc:progress, abort → rpc:cancel → $/cancelRequest, settle on disconnect. */
    request<T>(method: string, params?: unknown, opts?: { host?: string; signal?: AbortSignal; timeoutMs?: number }): Promise<T>;
    /** A declared push ("allocationChanged" from home). The GUI subscribes once per bridge, never per page. */
    onPush(name: string, handler: (payload: unknown) => void): () => void;
  };
  ui: {
    registerOverlay(def: { id: string; title: string; component: Mountable }): { open(): void; close(): void };
    registerSidebarPanel(def: { id: string; title: string; icon: string; component: Mountable }): () => void;
    registerDockSection(def: { id: string; title: string; order?: number; component: Mountable; count(): number }): () => void;
    registerStatusItem(def: { id: string; component: Mountable; priority?: number }): () => void;   // mini panels
    registerCommand(def: { id: string; title: string; keywords?: string; run(): void }): () => void; // palette + go-to
    registerSlashCommand(def: { name: string; describe: string; run(args: string): void }): () => void;
  };
  window: { focusProcess(processId: string): boolean; theme(): Record<string, string> };
  activity: { report(itemId: string, state: ActivityState, detail?: { title: string; onOpen?(): void }): () => void };
  // existing: send/on (deprecated for rpc), showNotification, codeIntel, registerSearchSource, registerPanelKind, widgets
}
```

- **GUI relay.** `plugin:rpc {plugin, method, params, host?}` goes to a generic
  `PluginRpcHandler`. It checks that `method` is in the plugin's declared namespaces (or a granted
  core read), sends it to the daemon (home by default, or the named host's) as the window, and
  replies with `RequestIds`. That replaces `FleetMessageHandler`. Its `force:"user"` becomes a param
  the plugin sends, and its meaning — "the window acts as the user" — is still enforced by the
  daemon's window check, never by the relay.
- **Single source of truth.** The frontend plugin renders. It does not decide anything the daemon
  plugin decides. The fleet snapshot is built by the daemon plugin as today.
- **Load.** Entry modules load at startup after core restore, so plugins never sit on the critical
  path of the first paint (`startup-bundle.test.ts` still guards the main bundle). Activation errors
  are shown in the Plugins panel and never break the window.

### 4.9 Background service lifecycle and health

- **Start.** The daemon starts the plugin per `activation`, after it is listening, at low
  priority. The child's environment is built fresh. It does **not** inherit the daemon's own, and
  never contains any terminal's `BEAGLE_PROCESS_TOKEN`. It contains `BEAGLE_PLUGIN_TOKEN` (minted
  per start and revoked on exit), `BEAGLE_SOCKET`, `BEAGLE_PLUGIN_DATA`, `BEAGLE_PLUGIN_CONFIG`,
  `BEAGLETERM_INSTANCE` and `BEAGLE_PLUGIN_ROLE`. The child is tied to the daemon: a process group
  and `PR_SET_PDEATHSIG` on Linux, a Job object on Windows.
- **Handshake.** `plugin.hello {token, apiVersion, wants:[capabilities]}` →
  `{role, host, instance, grants, capabilities, settings}`. A plugin that asks for an API major the
  core lacks, or a required capability it does not grant, is not started. The reason shows in
  `health` and the Plugins panel.
- **Supervision.** Restart with exponential backoff (1s up to 60s). After 5 crashes in 10 minutes
  it is `crash-looping` and not restarted until it is re-enabled or the daemon restarts.
  `plugin.stop` on daemon shutdown with a grace period, then kill.
- **Health.** `health.plugins: [{id, version, state:"running|starting|stopped|crash-looping|incompatible|disabled",
  pid, restarts, lastError (scrubbed), pending, apiVersion}]`, and per plugin a `plugin.health`
  the plugin may answer with its own `{status, checks:[...]}`, as Neovim's `:checkhealth` does.
  `beaglectl plugins status` prints both.

### 4.10 beaglectl verbs and MCP tools

- **Verbs: git-style discovery.** `beaglectl fleet …` with no built-in `fleet` runs
  `beaglectl-fleet …`, looked up first in enabled plugins' `bin/<rid>/` and then on `PATH`. It
  receives the caller's environment unchanged: `BEAGLE_PROCESS_TOKEN`, socket and `--host` are
  beaglectl's own conventions, so a plugin CLI is just another client. Built-in verbs always win,
  `knownCommands` is the built-ins plus discovered verbs, and `beaglectl help` lists the plugin verbs
  from their manifests. Using git's convention means a plugin CLI can be written in anything, and
  beaglectl never loads code.
- **Which methods carry the caller token.** `client.go`'s `callerTokenMethods` (a hard-coded prefix
  list including `"fleet."`) becomes the built-ins plus every manifest method with
  `caller-token=#true`. Tokens are still sent only to the daemon the terminal runs under.
- **MCP tools: declarative first.** `beaglectl mcp` lists each enabled plugin's tools:

  ```kdl
  mcp {
      tool "fleet_lease" rpc="fleet.lease" schema="mcp/fleet_lease.json" read-only=#false
          description="Wait for a shared machine and hold it while your terminal lives."
      tool "fleet_status" rpc="fleet.status" schema="mcp/fleet_status.json" read-only=#true
  }
  ```

  The input is validated against the schema and passed as params. The result is the RPC's result.
  All 8 fleet tools are of this form. For a tool that needs logic, `exec="bin/{rid}/fleet-mcp"`
  runs a stdio MCP server that `beaglectl mcp` proxies, namespaced as `<plugin>_<tool>`.
- **`agent_plugin_test.go`'s drift check** accepts plugin verbs from manifests, so a skill that
  names `beaglectl fleet` passes when the fleet plugin's manifest declares the verb.

### 4.11 Agent skills and hooks

A plugin ships `agent-plugin/` in Claude Code's plugin layout (skills, `hooks/hooks.json`).
`AgentPluginEnvironment` appends each enabled plugin's directory to `CLAUDE_CODE_PLUGIN_DIRS` after
the core one, under the same rules: session-only, writes no config, `BEAGLE_AGENT_PLUGIN=off`.
`beaglectl agents setup` installs them for the other agent CLIs as it does the core skills. Fleet's
`beagleterm-fleet` skill and its two hooks move there, and the core skills drop their fleet
cross-references (or point to the plugin, conditionally).

### 4.12 Trust model

Plugins run with the user's uid on hosts reachable over SSH-forwarded sockets. An authenticated
client is the threat model.

1. **Install is consent.** Installing (`beaglectl plugins install`, or the Plugins panel) shows the
   manifest's `permissions` in plain words and records a grant
   `{id, version, sha256 of the package, permissions}` in `plugins.kdl`. A plugin whose package hash
   or permission set changed is not started until the user consents again. An update that only
   changes version, with the same permissions and a new hash, still asks; the user can choose "trust
   updates from this source" (open decision 5).
2. **Permissions** (granular, in the spirit of Zellij's):

   | Permission | Grants | Risk shown to user |
   |---|---|---|
   | `rpc:serve <ns>` | Serve that namespace | low |
   | `events:read`, `events:emit <ns>` | The event stream, emitting its own types | low |
   | `processes:read` | `process.listActivity`, lineage, names, activity, never output | medium |
   | `spawn:admit`, `spawn:wrap <program>` | The admission hook, and a wrap with that program | high |
   | `terminal:message` | Mailbox messages to terminals | medium |
   | `terminal:type` | Typing a line into an idle terminal | high |
   | `terminal:read` | Screen contents | high |
   | `surface:post` | Plugin-owned surfaces and questions | low |
   | `route:home` | Home-routed methods (window forwarding) | medium |
   | `secrets:use <names>` | Starting a command with those secrets in its environment, never reading them | high |
   | `ui` | Trusted same-origin UI code: **anything the window can do** | high |

   Fleet asks for: `rpc:serve fleet`, `events:read`, `events:emit fleet`, `processes:read`,
   `spawn:admit`, `spawn:wrap tman`, `terminal:message`, `terminal:type` (over-use, #35),
   `surface:post`, `route:home` and `ui`.
3. **Identity is token-proven.** A plugin acts as `plugin:<id>`, proven by its token. It can never
   be a window: `window:true` is refused once a token was presented, as it is for terminals. It
   never receives another process's token. It learns *who called* from `caller`, which the core
   wrote.
4. **No access without a grant.** Every core method a plugin token calls is checked against its
   grants. Most methods, `process.input` and `secret.*` among them, are not grantable at all except
   through the explicit permissions above. The allowlist is the method table in §4.12.2, kept beside
   `DispatchOrdering` and covered by a test like `DispatchOrderingPolicyTests`.
5. **Errors are scrubbed** both ways: the plugin's to clients (§4.2), and the core's to the plugin
   (the existing `RpcErrorScrub`).
6. **Remote hosts run only what the window deployed.** A WSL/SSH daemon never scans user
   directories for plugins. It runs only `~/.beagle-term[-<instance>]/plugins/<id>/<version>/`,
   whose package hash and grants file were written by the deploy (§4.13). It checks the hash before
   every launch.
7. **Stated limits.** The plugin is an OS process of the same user, so it can do anything the user
   can (read files, run programs, read `/proc/<pid>/environ`). Permissions bound what it can do
   **through BeagleTerm** — the daemon's authority over terminals, identities and the window — not
   what it can do to the OS. The threat this closes is a plugin, or an agent talking to one, using
   BeagleTerm to act on terminals or as the user. It does not contain a hostile binary the user
   chose to install. This is the same honesty as security requirement 6.

### 4.13 Packaging, versioning, distribution

**Package** (`<id>-<version>.btplugin`, a zip):

```text
plugin.kdl                     # manifest (supersedes manifest.kdl; the old form still loads as widgets-only)
bin/linux-x64/fleet-daemon     bin/win-x64/fleet-daemon.exe   bin/osx-arm64/...   # per RID
bin/<rid>/beaglectl-fleet
frontend/dist/index.js         frontend/dist/*.js|css
agent-plugin/                  # skills, hooks
schemas/                       # events, mcp, settings
CHECKSUMS                      # sha256 of every file
```

**Manifest** (fleet, abridged):

```kdl
plugin "beagle.fleet" {
    version "2.0.0"
    api "^1.0"                          // semver range on the BeagleTerm PLUGIN API, not the app version
    requires "rpc.serve@1" "route.home@1" "hook.spawnAdmission@1" "events.emit@1"
    optional "ui.dockSection@1" "msg.typed@1"
    permissions "rpc:serve fleet" "events:read" "events:emit fleet" "processes:read" "spawn:admit" \
                "spawn:wrap tman" "terminal:message" "terminal:type" "surface:post" "route:home" "ui"
    daemon { run "every-host"; exec "bin/{rid}/fleet-daemon"; activation "startup" }
    rpc namespace="fleet" { /* §4.2 */ }
    hooks { spawn-admission match="agent-program launcher" wrap-with="tman" on-unavailable="start" }
    events { type "fleet.leased" schema="schemas/events/fleet.leased.json" /* ... */ }
    push "allocationChanged" from="home" method="fleet.subscribe"
    settings { setting "inventory" type="path" default="~/.config/fleet/machines.kdl" label="Machine inventory" }
    frontend { entry "frontend/dist/index.js" }
    cli { verb "fleet" exec="bin/{rid}/beaglectl-fleet" summary="Take turns on shared machines" }
    mcp { /* §4.10 */ }
    agent-plugin "agent-plugin"
}
```

**API compatibility.** The plugin API has its own semver: wire methods, the manifest schema, the
`caller` record and the frontend `PluginAPI`.

- A **minor** version adds things.
- A **major** version may remove things, after a deprecation release.

Capabilities are negotiated by name and version, so a plugin can use an optional capability when
it is there and degrade when it is not. The contract is pinned by fixtures every implementation
reads (`tests/fixtures/plugin-api.v1.json`), as `paths-vectors.json` and `event-schema.v1.json`
already are, by C#, Go and TS.

**Where plugins live and how they reach each host.**

- **Window host:** `PluginsDirectory/<id>/<version>/`, with the current version selected in
  `plugins.kdl`.
- **Remote host:** the connect path already compares a version hash and deploys
  `session-server/<rid>` under the deploy lock. Plugins whose `daemon.run` is `every-host` (or whose
  CLI or agent-plugin should be available there) ride the same deploy:
  - `RemoteHostLayout` publishes `PluginsDir`;
  - each plugin's `bin/<host rid>`, `agent-plugin/` and `plugin.kdl` are pushed with a combined hash
    in the version marker;
  - the grants file is written last.

  A redeploy keeps plugin data, which is under the daemon's data dir, not the install dir. An
  unchanged plugin set costs nothing (the hash matches). This keeps one decision point
  (`ServerDeployment`) rather than a second deployer.
- **Enable and disable** per plugin, globally, from the Plugins panel or `beaglectl plugins
  enable|disable`. A disabled plugin's daemon processes stop, its namespaces answer
  `MethodNotFound`, and its UI is disposed (`disposePluginResources`, as today).
- **Updates.** `beaglectl plugins update [id]` from the plugin's recorded source: a URL, a path, or
  a git repository with tags, as WezTerm's `wezterm.plugin.require` and `update_all` fetch plugins
  from git. Consent rules as in §4.12.1. A plugin update makes remote hosts redeploy the plugin on
  their next connect (hash change), not the session server.
- **CLI name.** `beaglectl plugin install` already exists and installs the *agent* plugin into
  Claude Code. BeagleTerm plugins therefore get `beaglectl plugins …` (plural, matching the GUI's
  `plugins:*` domain) — open decision 9.

### 4.14 What core keeps, stated once

The core has no notion of machines, tman, queues, slots or leases. It gains these, and each is
generic:

- **Plugin host:** manifest, consent, grants, supervision, health, data and config directories,
  settings UI, deploy.
- **Declared RPC namespaces** with ordering, cancellation, heartbeat, scrubbing and caller records.
- **Home routing**, which replaces three hand-written forwarding copies.
- **The spawn admission hook** and the admission strip.
- **Plugin-sender messages, plugin-owned surfaces, plugin activity items.**
- **Frontend contribution points**, `plugin:rpc` and the push relay.
- **beaglectl verb and MCP discovery**, plugin agent-plugin dirs.

### 4.15 Prior art, and what is borrowed

- **VS Code.** Taken:
  - a declarative `contributes` section in the manifest, separate from code (this document's
    manifest);
  - `activationEvents`, so a plugin starts only when needed (§4.3 `activation`);
  - extensions run in a separate **extension host process**, so an extension cannot crash the editor
    (§4.1);
  - `engines.vscode` as a semver range (`api "^1.0"`);
  - remote development's split of extensions into "UI" and "workspace" kinds (`extensionKind`), where
    workspace extensions are installed and run on the remote host. That is this design's
    frontend-versus-daemon split and its `every-host` placement.

  Not taken: VS Code's model of all extensions sharing one host process. Here it is one process per
  plugin, so one plugin's crash does not take another's state.
- **Zellij.** Plugins are WebAssembly modules that ask for permissions when they load (for example
  reading application state, running commands, writing to a pane's stdin). The user grants them in
  a prompt and the grant is cached. Taken: the permission granularity and the cached,
  re-asked-on-change consent (§4.12). WASM itself is the candidate future tier for untrusted logic.
  It is not used now because fleet must spawn `ssh` and `tman`, which a WASI sandbox would have to
  re-grant anyway.
- **WezTerm.** Extension is Lua running in-process (`wezterm.on` event callbacks), and plugins are
  fetched from a git URL (`wezterm.plugin.require`). Taken: install and update from a git source.
  Rejected: in-process scripting, because a terminal multiplexer's daemon holds every session and
  cannot afford a plugin's crash or stall.
- **Neovim.** Besides in-process Lua, "remote plugins" are separate processes in any language,
  speaking msgpack-RPC to the editor. `:checkhealth` lets each plugin report its own health. Taken:
  any-language host processes on the editor's own RPC (§4.1), and per-plugin health (§4.9).
- **git.** `git-<name>` on `PATH` becomes `git <name>`. Taken as-is for beaglectl verbs (§4.10).

---

## 5. Plan

Each phase is shippable on its own. Fleet keeps working at every step because its wire names
(`fleet.*`, `fleet:*` until phase 1 lands) do not change until the end. Each phase deletes lines from
the guard's allowlist.

### Phase 0: freeze the boundary (small)

- Land this document.
- Dispose of the open PRs (see below).
- Add **`CoreHasNoFleetInvariantTests`** (fast gate) and its Vitest and Go twins. They scan
  `src/**`, `tools/beaglectl/**` and the frontend for `fleet` in identifiers and string literals
  (comments stripped, like `TestHygieneInvariantTests`). They also check that no type lives in a
  `*.Fleet` namespace in core assemblies and that no frontend import resolves into
  `components/fleet` or `fleet-*`. An allowlist `tools/lint/core-fleet-allowlist.txt` is seeded with
  today's matches, keyed `path::normalized text`. It is **shrink-only**: an entry that no longer
  matches fails, so the list only goes down. New fleet code in core needs an allowlist line, which
  is visible in review.
- **Tests that prove it:** the guard itself, plus a test that fails when an allowlist entry is stale.

### Phase 1: the Fleet UI is a plugin (smallest real slice)

**Why this slice.** Every layer *below* the UI has a dependency running the wrong way for a first
cut. The allocation snapshot reads the lease table (`Leases = () => table?.Leases()`), and the
spawn gate shares `FleetAllocations` with the aggregator. So moving `fleet.*` RPCs alone would make
the core call into a plugin, or split the snapshot's merge rules across two owners. The UI has no
such tangle. It is the largest single block of fleet code (about 4,700 lines), and moving it
exercises the parts of the system a user sees: packaging, consent, an entry module, contribution
points and the generic GUI relay.

- **Build (core):**
  - plugin manifest v2 parsing (`plugin.kdl`; `manifest.kdl` still loads);
  - install consent and grants in `plugins.kdl`;
  - frontend `activate()`;
  - `ui.registerOverlay`, `registerDockSection`, `registerCommand`, `registerStatusItem`,
    `window.focusProcess`, the `Mountable` contract;
  - `rpc.request` / `rpc.onPush`;
  - the GUI's generic `PluginRpcHandler` (declared methods only, as the window) and push relay;
  - the Plugins panel showing permissions.
- **Moves to `plugins/fleet/frontend/`** (its own `package.json`, its own Svelte, its own Vite
  build): `components/fleet/*`, `stores/fleet-allocation`, `stores/fleet-leases`, `types/fleet`,
  `utils/fleet-view`, `utils/fleet-dock-lines`, `utils/fleet-search-source`, and their tests.
- **Core loses:** the `FleetPanel` mount and `focusFleetAgent` in `App.svelte`; the lease cards and
  `FleetDockLines` in `DockSidebar` (`contentCount` now sums contributed counts);
  `createFleetCommandSource` in `code-search-source`; `FleetMessageHandler` and its registration;
  the allocation subscription and relay in `DaemonDesktopBackend.Fleet` (its forwarding stays until
  phase 3).
- **Core keeps for now:** the daemon's fleet code, the slot-wait strip (it becomes the generic
  admission strip in phase 4), and `fleet.forwardRequested`.
- **Shipping.** The fleet plugin is built by the repo's build as a separate artifact and installed
  pre-granted in dev builds. Whether the installed app bundles it is open decision 6.
- **Tests:**
  - the existing `FleetPanel.mounted.test.ts`, `fleet-contract.mounted.test.ts`,
    `fleet-view.test.ts` and `fleet-dock-lines.test.ts`, run in the plugin's package;
  - new core tests for the contribution registry (register, dispose on disable, the dock count
    sum);
  - `PluginRpcHandler` refusing an undeclared method and a core method;
  - consent: a changed hash is not loaded;
  - `fleet-allocation.spec.ts` (E2E) unchanged and green with the plugin installed;
  - a new E2E check that the dock and palette show no Fleet entry with the plugin disabled;
  - guard: all frontend and GUI-relay allowlist lines deleted.
- **Risks:**
  - The `Mountable` contract may be clumsy for Svelte-to-Svelte use. Mitigation: a tiny
    `@beagleterm/plugin-svelte` helper that wraps a Svelte component as a `Mountable`.
  - Startup ordering: the dock section appears a moment after first paint. That is accepted, and
    the entry loads after restore.
  - The CSS theme contract: plugins use the CSS variables, which `getTheme` already exposes.

### Phase 2: the agent-facing side is a plugin

Independent of the daemon, because beaglectl talks to RPC names that do not change.

- **Build (core):** `beaglectl-<verb>` discovery (plugin `bin/` and `PATH`), declarative MCP
  tools from manifests, `exec` MCP proxying, `caller-token` from manifests, plugin `agent-plugin/`
  dirs in `CLAUDE_CODE_PLUGIN_DIRS` and `agents setup`, and `beaglectl plugins
  list|install|enable|disable|status`.
- **Moves to `plugins/fleet/cli/`** (a Go module importing a small `beaglectl/sdk` client package
  split out of `client.go`): `fleet.go`, `fleet_alloc.go` and their tests, building
  `beaglectl-fleet`. `fleet_mcp.go` becomes manifest entries. The `beagleterm-fleet` skill and the
  hooks move to `plugins/fleet/agent-plugin/`.
- **Core loses:** `"fleet"` in `main.go`, `knownCommands`, `mcp.go`, `callerTokenMethods`; the fleet
  skill; the hooks; the skill cross-references.
- **Tests:**
  - `fleet_test.go` and `fleet_alloc_test.go` in the plugin;
  - core `main_test` for discovery (a built-in shadows a plugin verb, a missing verb's error, the
    environment is passed through);
  - `mcp_test` for declarative tools (schema validation, error passthrough);
  - `agent_plugin_test.go` accepting manifest verbs;
  - `beaglectl-operations.spec.ts` and a run of `beaglectl fleet lease` in E2E through discovery;
  - guard: Go allowlist lines deleted.
- **Risks:**
  - An agent's environment without the plugin gets `unknown command "fleet"`. That is the intended
    behavior, and the skill is absent too.
  - Hooks with a 900s timeout move unchanged. Make sure `pre-agent` still finds `beaglectl-fleet`
    on remote hosts, which is phase 3's deploy. Until then the phase-2 binary is also shipped beside
    `beaglectl` in the session-server payload.

### Phase 3: the daemon plugin host and the generic primitives (no fleet moved)

- **Build (core):**
  - plugin process supervision and `plugin.hello` (§4.9);
  - declared namespaces with ordering, cancel, heartbeat, scrubbing and the `caller` record (§4.2);
  - `route="home"` and `plugin.forwardRequested` through a generic GUI `PluginForwarding`;
    `fleet.forwardRequested` and `desktop.forward` are reimplemented on it;
  - events emit and subscribe with schemas (§4.5);
  - `PluginDataDirectory` and the settings store and UI (§4.6);
  - plugin sender and plugin-owned surfaces (§4.7);
  - `health.plugins`;
  - remote deploy of plugins through `RemoteHostLayout` and `ServerDeployment` (§4.13);
  - `process.listActivity {include:[agent,parent,paneLeader]}`;
  - the **admission hook** with `process.admissionWaiting` (§4.4), with `process.slotWaiting` kept
    as an alias for one release.
- **Proven with** an in-repo test plugin, `tests/plugins/sample-daemon` (C#), that serves a
  namespace, a home-routed method, an event type, a setting, a surface question and an admission
  hook that waits, starts or refuses. It runs in the fast gate's integration tests and in one E2E
  spec over WSL (so routing and deploy are covered).
- **Tests:**
  - `PluginDispatchPolicyTests` (every declared method has ordering, and `cancellable` is refused
    on `mutating`);
  - `PluginGrantTests` (each permission's methods, `window:true` refused for a plugin token, no
    process token in the plugin's environment);
  - `PluginErrorScrubTests` (undeclared reason → `plugin-failed`, detail bounds);
  - `PluginSupervisorTests` (restart, crash loop, incompatible API) on `FakeTimeProvider`;
  - `HomeRoutingTests`, which port the fleet forwarding cases from `DaemonDesktopLiveTests`;
  - `AdmissionHookTests` (fail-open on timeout and crash, cancel, `spawnBound`/`spawnAbandoned`,
    `resync` after a restart, wrap prefix validation);
  - `RemoteHostLayoutWslTests` for the plugins dir and hash;
  - test hygiene: no plugin test touches real directories (`BEAGLE_PLUGINS_DIR` points at a temp
    dir, R7's spirit).
- **Risks:**
  - This is the largest phase. Split the PRs by bullet, each behind the test plugin.
  - The deploy has to stay one deployer. Do not write a second.
  - Spawn latency: measure `process.spawn` p50/p99 with a no-op hook on the gate's timing
    collection, and fail if a no-op hook adds more than 5ms.

### Phase 4: the fleet daemon code is a plugin

- **Moves to `plugins/fleet/daemon/`** (a .NET console app over `BeagleTerm.Plugin.Sdk`, published
  per RID; see open decision 2): every file in `SessionServer/Fleet/`, the lease and allocation RPC
  bodies, `FleetAgentFacts` as a call to `process.listActivity`, `AdmitThroughFleetAsync`'s
  *decision* as an `admitSpawn` handler, #35's over-use check on the generic message and surface
  primitives, and the 5 event-subscription allowlist entries.
- **Core loses:** `ProcessRpcHandler.Fleet.cs`, `WireFleet`, the `_fleetHandler` calls, the
  `DispatchOrdering` fleet entries, the `EventBus` fleet constants, the fleet rows in
  `event-schema.v1.json` (moved to the plugin's schema), `FleetResourcesPath` and
  `FleetMachinesPath`, `BEAGLE_FLEET`, the `fleet` spawn-reply field, `SlotCancelledCode` (renamed
  `admission-cancelled`), the remaining `DaemonDesktopBackend.Fleet` code, and `slot-waits`, which
  becomes `admission-waits`.
- **Data:** the first start of the plugin copies `<data dir>/fleet-resources.json` into
  `plugins/beagle.fleet/` (a copy, never a move).
- **Tests:**
  - all of `tests/BeagleTerm.Tests/Fleet/` moves into the plugin's test project, unchanged in
    substance;
  - `fleet-snapshot.v1.json` and the fake tman move with it;
  - `fleet-allocation.spec.ts` runs against core plus the plugin;
  - **the guard's allowlist is empty for `src/`**;
  - the core gate runs with `BEAGLE_PLUGINS_DIR` empty and shows no fleet behavior: an agent spawn
    is never gated, and `fleet.status` is `MethodNotFound`.
- **Risks:**
  - `FleetHolds` children (tman hold processes) now belong to the plugin process. A plugin crash
    ends them and frees the slots, which is what a daemon crash does today. `resync` re-adopts
    bound slots.
  - The window's `fleet.*` event subscription now depends on the plugin's emit grant.
  - The remote gate depends on the phase-3 deploy. Roll out behind `on-unavailable="start"`.

### Phase 5: built separately

- `plugins/fleet/` leaves the core solution and workspace. Either it moves to its own repository,
  or it stays in-tree with its own build, CI and version (open decision 7). It builds against a
  *published* `BeagleTerm.Plugin.Sdk` (NuGet), `@beagleterm/plugin-api` (npm) and the beaglectl Go
  SDK, pinned to a plugin-API range.
- The core CI runs the plugin API contract tests (`plugin-api.v1.json`) and the sample plugin, but
  no fleet code. The fleet repo's CI runs its own unit tests, plus its E2E against the latest
  released core.
- `docs/features/fleet-*.md` move to the plugin. `docs/plugins/` documents the v1 API.
- **Tests:** the guard with no allowlist at all. A core release built and E2E-tested with no
  plugins installed.

### What to do with the open fleet PRs

**Merge, then move, for all three.** The plan moves files mechanically. Rewriting in-flight
features against an API that does not exist yet would hold valuable behavior hostage to phase 3.

- **#32:** merge as is. Daemon-internal, and it moves with `FleetMachinePoller` in phase 4.
- **#33:** merge. Its new seams (`RefusedSpawns`, `SlotRetake`, Retry now / Start again in
  `ExecutionBlock`, `SlotStartAgain`, `output-groups`) become **requirements** for the phase-3
  admission hook: re-admission and "start without admission" are admission actions. The
  phase-0 allowlist absorbs its core touches.
- **#35:** merge after one small rework. `SurfaceRpcHandler` should not name
  `Fleet.FleetOveruse.QuestionIdPrefix`. Instead, register a daemon-question prefix with an answer
  callback, and rename `SendFromDaemonAsync`'s sender to a parameter. Those two hooks are the
  prototypes of §4.7, so making them fleet-free now saves phase 4 a rewrite.
- **Until phase 4 lands**, new fleet features go to `plugins/fleet/` where they can: anything UI
  after phase 1, anything CLI after phase 2. Daemon-side fleet changes still land in
  `SessionServer/Fleet/`, which is where they will move from anyway. The guard makes any *new*
  core seam visible.

---

## 6. Open decisions (the user's to make)

1. **Daemon-side plugins: out-of-process only, or also allow in-process .NET plugins?**
   *Recommend out-of-process only.* The daemon holds every live session. A plugin crash, stall or
   OOM must not be able to take them all, and in-process code sees every secret and token.

2. **Language for fleet's daemon plugin.** C# reuses about 3,900 lines and 1,666 lines of tests
   almost unchanged, but needs per-RID publishing (self-contained and trimmed, since there is no
   PowerShell, so single-file is allowed). Go would be one static binary next to beaglectl, but is
   a rewrite.
   *Recommend C# for phase 4.* Revisit if remote deploy size hurts.

3. **RPC namespace: keep bare `fleet.*` (reserved per plugin), or force `plugin.<id>.*`?**
   *Recommend bare, reserved namespaces.* Every existing client, hook, skill and open PR keeps
   working across the move. The reservation registry prevents collisions.

4. **Frontend trust for v1: trusted same-origin code behind an explicit `ui` grant, or
   sandboxed iframes from the start?**
   *Recommend trusted plus consent for v1.* Fleet's panel is first-party and needs dock and overlay
   integration that iframes make costly. Sandboxed UI, the `SurfaceFrame` model, can come later as
   a second UI tier for third-party plugins.

5. **Integrity and updates: require signatures, or a sha256-pinned consent per package?**
   *Recommend sha256-pinned consent now, re-asked on any change, with opt-in "trust updates from
   this source".* Add signing when there is a third-party distribution channel.

6. **Does the installed BeagleTerm ship the fleet plugin?**
   *Recommend no.* It is installed by dev-setup (`beaglectl plugins install`), which already owns
   `machines.kdl`, fleet-run and tman. That makes "general purpose" literally true of the
   installer. Dev builds install it pre-granted for the dev and e2e instances.

7. **Where fleet lives after phase 5: its own repository, or `plugins/fleet/` in this repo with an
   independent build?**
   *Recommend its own repository* (beside dev-setup and tman, which it is really part of). The
   in-tree directory is the transition home through phase 4.

8. **What happens when an admission plugin is unavailable: fail-open (start the program, with a
   note on the block), or fail-closed (the spawn waits or is refused)?**
   *Recommend fail-open by default, overridable per hook.* A broken plugin must never stop a
   user's terminals. Fleet can turn on `on-unavailable="wait"` for hosts where over-subscribing is
   costly.

9. **The CLI name for managing BeagleTerm plugins.** `beaglectl plugin install` already means
   "install the agent plugin into Claude Code".
   *Recommend `beaglectl plugins …` (plural).* Leave `plugin install` alone, and later alias it to
   `agents setup` to retire the ambiguity.

10. **Open PRs: merge-then-move, or rework against the plugin API?**
    *Recommend merge-then-move for #32 and #33. Merge #35 after making its two core hooks fleet-free.*
