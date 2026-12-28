# Capability plane

The capability plane is the uniform base layer that lets a feature (file tree, git,
database) behave identically on local Windows, WSL, and SSH without any
channel-specific branching in feature code. It realizes the tmux-architecture rule:
the session server is the source of truth; the GUI is a thin renderer.

This page is the reference. The 2026-06-02 design spec it was built from has landed and was removed
(`git log --diff-filter=D -- docs/superpowers/specs/2026-06-02-capability-plane-design.md` recovers it).

## Shape

```
GUI (thin)                    Shared                  SessionServer (truth)
─────────────                 ──────                  ─────────────────────
CapabilityProxy         ◄── DTOs + contract ──►   CapabilityHandler : RpcHandlerBase
  forward + render          (BeagleTerm.Capabilities)   owns ALL feature logic
CapabilityRegistry      ◄── capabilities.list ──►   CapabilityCatalog
  negotiate / grey-out                                advertises supported set
        │                                                     │
        └──────────────── ISessionBridge ────────────────────┘
              (Local / WSL / Workspace — UNCHANGED)
```

- **`BeagleTerm.Capabilities`** (shared) — typed request/response DTOs + capability-id
  constants. The single source of truth for the wire contract, compiled into both the
  GUI and the SessionServer.
- **`CapabilityHandler : RpcHandlerBase`** (server, `src/BeagleTerm.SessionServer/Capabilities/`) —
  owns all feature logic (`FileTreeRpcHandler`, `GitRpcHandler`, `DbRpcHandler`). Runs
  and parses; returns typed DTOs.
- **`CapabilityCatalog`** (server) — each handler self-registers its id + version;
  answers `capabilities.list`. A capability is "available" only when its preconditions
  hold on that host (e.g. `git` on PATH, a DB driver present).
- **`CapabilityProxy`** (GUI, `src/BeagleTerm/Capabilities/`) — forwards a typed request
  over the session's `ISessionBridge`, returns the typed response. No parsing.
- **`CapabilityRegistry`** (GUI store) — caches each session's advertised set;
  UI binds enable/disable to it; re-negotiates on reconnect (tmux detach/reattach).

The GUI `*:MessageHandler` classes (`GitMessageHandler`, `FileTreeMessageHandler`,
`DbMessageHandler`) are thin forwarders that resolve the active session's
`ISessionBridge` and hand off to a proxy — they contain no feature logic.

## The invariant

**Feature code in the capability plane never references a concrete channel bridge**
(`LocalSessionBridge`, `WslConnection`, `WorkspaceConnection`). Channel-specific code
lives only in the bridges themselves plus genuine perf/networking concerns (chunked
listing, watch streaming, compression). The plane talks to the abstraction
(`ISessionBridge`), never a concrete transport.

Enforcement: `CapabilityBoundaryInvariantTests.CapabilityPlane_NeverReferencesConcreteBridges`
(in `tests/BeagleTerm.Tests/Capabilities/`) scans `src/BeagleTerm/Capabilities/` and
`src/BeagleTerm.SessionServer/Capabilities/` and fails if any of the three bridge type
names appears. It runs in the normal fast test gate — no separate CI wiring.

## Adding a new feature (the zero-transport-edit recipe)

A new capability is **DTO contract + server handler + thin proxy + renderer**, with
**zero edits to the transport/bridge layer**:

1. **DTO contract** — add typed request/response records and a capability id to
   `BeagleTerm.Capabilities` (the shared assembly). This is the wire contract.
2. **Server handler** — add a `CapabilityHandler` subclass under
   `src/BeagleTerm.SessionServer/Capabilities/` that owns the logic (run + parse) and
   returns the typed DTOs. Register it in `CapabilityComposition`; advertise its
   preconditions so `CapabilityCatalog` can gate availability.
3. **Thin GUI proxy** — add a `CapabilityProxy` under `src/BeagleTerm/Capabilities/`
   that forwards the typed request through `ISessionBridge` and returns the typed
   response. Wire a thin `*:MessageHandler` for the frontend message surface.
4. **Renderer** — render the typed DTO in a Svelte component / store. No client-side
   parsing of raw command output.

If you find yourself editing `LocalSessionBridge`, `WslConnection`,
`WorkspaceConnection`, or adding an `IsRemote` / `IsLocal` branch in feature code, stop:
that is the invariant breaking. Route through `ISessionBridge` instead. The only
legitimate reasons to touch a bridge are transport/perf concerns (streaming, chunking,
compression), never feature behavior.

## Error handling

Fail-fast, no fallbacks. Calling an unavailable database capability returns a
typed `CapabilityUnavailable` error (git returns ordinary errors), and only the
file tree reads `capabilities.list` to disable itself (git and database UI do
not). There is no silent GUI-side fallback or dummy data. Dead GUI-side feature
logic is deleted after a migration, not kept as a fallback path
(replace-don't-keep).

## Streaming capabilities

Watch/notification streams (`filetree.watch`, future push capabilities) route through
`BridgeNotificationRouter` (method → frontend message) and MUST register any
long-lived-publisher subscription with `EventSubscriptionTracker` per
[`.claude/rules/event-subscriptions.md`](../../.claude/rules/event-subscriptions.md).
