# Capability Plane: Uniform Base Layer Across Local / WSL / SSH

**Date:** 2026-06-02
**Status:** Approved design
**Author:** Andy Brummer (with Claude)

## Problem

Feature code (file tree, git rendering, database commands) needs channel-specific
branching today, even though the channels (local Windows, WSL, SSH) differ only in
*transport and networking*. We want a uniform base layer so the **only** place that
needs channel-specific code is genuine performance/networking differences — never
feature logic.

This realizes the project's tmux-architecture rule: the session server is the source
of truth; the GUI is a thin attach/detach client.

## Current State

A *partial* base layer already exists:

- `ISessionContext.RunProcessAsync / ReadFileAsync / WriteFileAsync / GetChildren`
  works uniformly across local and remote (`BridgeSessionContext` routes over the
  bridge; `SessionContextManager.GetContextForSession` falls back to local).
- `GitMessageHandler` already *runs* git through `ISessionContext.RunProcessAsync`,
  so it works remotely — **but it parses git output GUI-side** (the ~1060-line
  handler builds a `GitService` client-side). Logic is not server-side.
- `FileRpcHandler` (SessionServer) exposes `file.read / file.write / file.serve`
  but **no directory enumeration / tree listing / watch** — the gap blocking a
  file-tree feature.
- No capability negotiation. No `DbRpcHandler`.
- `FileMessageHandler` `file:openInExplorer / open / openTerminal` use OS APIs
  directly (local-only); `file:read / write` are already bridge-aware.

## Decisions (locked)

- **Feature logic lives in server-side RPC handlers** on `BeagleTerm.SessionServer`.
  The GUI is a thin renderer.
- **Typed capability contracts.** Each capability is a typed RPC interface; the
  server advertises which it supports; the GUI negotiates.
- **Pilot:** file tree (clear remote gap, high value).
- **Scope of this epic:** base layer + all three features (file tree, git, database).

## Architecture

Three new layers slot onto the existing, unchanged bridge:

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

**Invariant:** feature code touches none of the three bridges
(`LocalSessionBridge`, `WslConnection`, `WorkspaceConnection`). Channel-specific
code = bridges + perf concerns (chunked listing, watch streaming, compression) only.
A new feature = new DTO contract + server handler + thin proxy + renderer, with
**zero transport edits**.

## Components

- **`BeagleTerm.Capabilities`** (new shared assembly) — typed request/response DTOs
  per capability + capability-id constants. Compiled into both GUI and SessionServer.
  Single source of truth for the wire contract.
- **`CapabilityCatalog`** (server) — each handler self-registers its capability id +
  version. Answers `capabilities.list`. A capability is "supported" iff its
  preconditions hold on that host (e.g. `git` on PATH, a DB driver present).
- **`CapabilityHandler` base** (server) — thin extension of `RpcHandlerBase` adding
  capability-id + precondition probe. `FileTreeRpcHandler`, `GitRpcHandler`,
  `DbRpcHandler` derive from it. Handler signature stays
  `Task Handle*(ServerClient, JsonRpcRequest, CancellationToken)`.
- **`CapabilityProxy`** (GUI) — replaces ad-hoc handler bodies. Forwards typed
  request over the session's bridge, returns typed response, hands to renderer. No
  parsing logic.
- **`CapabilityRegistry`** (GUI store, `.svelte.ts` rune) — caches each session's
  advertised set; UI binds enable/disable to it. Re-negotiates on reconnect
  (tmux detach/reattach).

## Capability Negotiation Flow

On `sm:connect` success → GUI sends `capabilities.list` → server returns
`[{id, version, available}]` → registry caches per-session → unsupported features are
greyed, not errored. Calling an unavailable capability fails fast with a typed
`CapabilityUnavailable` error (no silent fallback — fail-fast rule).

## The Three Features

### File tree (pilot — proves the layer)
- RPC: `filetree.list(path, depth)`, `filetree.stat(path)`,
  `filetree.watch(path)` (streaming notifications, modeled on PTY output streaming).
- Fills the current `FileRpcHandler` enumeration gap.
- Perf concern (server + bridge only): chunked/lazy listing of large directories,
  watch debounce.

### Git
- Migrate parsing from GUI `GitService` into a server `GitRpcHandler`.
- GUI `git:*` handlers shrink to proxies. Server runs **and** parses git; returns
  typed status/log/diff/blame/stash DTOs.
- Largest migration: ~1060-line GUI handler → thin proxy + server logic. The plane
  is already proven by the file-tree pilot before this starts.

### Database
- Net-new `DbRpcHandler`: `db.connect`, `db.query`, `db.schema`.
- Capability advertises per-driver availability. Greenfield — no migration.

## Error Handling

- Fail-fast: unavailable capability → typed error, UI disables the feature.
- No fallback / dummy data anywhere.
- Replace, don't keep: dead GUI-side feature logic is deleted after migration, not
  left as a fallback path.

## Testing

- **Unit:** capability DTOs serialize round-trip; each server handler's logic is
  unit-tested without a bridge.
- **E2E acceptance gate for "uniform":** one E2E per feature run across
  **local + WSL + SSH**, proving identical behavior on all three channels. This
  triple-run is the definition of done for each feature.

## Migration Order (de-risked)

1. **Capability plane scaffold** — `BeagleTerm.Capabilities` assembly, `CapabilityCatalog`,
   `CapabilityHandler` base, `CapabilityProxy`, `CapabilityRegistry`, negotiation
   handshake. No features yet.
2. **File tree** end-to-end across 3 channels → proves the plane.
3. **Git migration** — move logic server-side, shrink GUI handler to a proxy.
4. **Database** — greenfield `DbRpcHandler` + capability advertisement.
5. **Cleanup** — delete dead GUI-side feature logic; confirm no fallbacks remain;
   event-subscription lint clean.

## Out of Scope

- Docker transport (the abstraction admits it later via a new bridge; not built here).
- Migrating `file:openInExplorer / openTerminal` — these are genuinely local OS-shell
  actions, not session-server capabilities.
- AI chat / desktop layout / execution-history migration (separate tmux-rule tracks).

## Event-Subscription Discipline

New streaming capabilities (`filetree.watch`, any future push notifications) that
subscribe to long-lived publishers MUST use `EventSubscriptionTracker` per the
project rule. Watch streams wire through the existing `BridgeNotificationRouter`
pattern (method → frontend message), reusing its dedup guard.
