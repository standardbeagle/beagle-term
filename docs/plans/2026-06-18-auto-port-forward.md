# Auto SSH Port Forwarding for Remote Sessions

Status: Implemented (all 4 phases) — verified end-to-end against a live SSH host on 2026-06-18
Date: 2026-06-18

## Implementation notes (as built)

- **Server** (`BeagleTerm.SessionServer/NetRpcHandler.cs`): `net.listeners` snapshot RPC + per-client
  poller pushing `net.listener.added/removed`. Filters to TCP loopback/wildcard binds, excludes :22.
  Removal is debounced `RemovalGraceCycles` (2) polls so an HMR/dev-server restart doesn't flap.
  Wired into `SessionServer` dispatch (`net.` case) + per-client cleanup.
- **GUI** (`App/Handlers/PortForwardService.cs` + `PortForwardMessageHandler.cs`): the handler owns one
  service **per connection key** (not per sessionManagerId) — multiple session managers on one SSH host
  share a single service, so each port prompts once. Service subscribes to the bridge's
  `net.listener.*`, applies policy, and tunnels via `WorkspaceConnection.OpenForwardedStreamAsync`
  (Tmds.Ssh `OpenTcpConnectionAsync`) with same-port-preferred local allocation + remap-on-collision.
  Reconnect re-establishment is driven by `WorkspaceConnectionManager.Reconnected` (tracked).
- **Persistence**: `SessionStoreForwardPolicyStore` keys `forward.policy::{connKey}::{port}` in the
  server KV (`ui_preferences`); Always/Never survive restart.
- **Frontend**: `stores/port-forward.svelte.ts` (rune store, `flushSync` in WS handlers) +
  `PortsPanel.svelte` (bottom-left pill → list, open/copy/stop) + `PortForwardToasts.svelte` (per-port
  prompt: Forward / Always / Ignore / Never). `App.svelte` auto-`ensureWatching` for every connected
  non-local session manager (backend ignores non-SSH).
- **Verified**: detection of multiple real ports incl. PostgreSQL :5432 (one prompt each), Forward and
  Always both open a working tunnel (`localhost:8077` → HTTP 200 through SSH), dedup across two session
  managers on one connection.
- **Known gotcha**: the remote stale-binary hash only covers `BeagleTerm.SessionServer.dll`, so deploying
  this needed a forced redeploy once (clear `.version-fd` + restart daemon). See the psbash memory note.
- **Not implemented (deliberate)**: PTY URL-scrape accelerator (ss-poll already covers detection ~1.5s)
  and in-app iframe viewer for web ports (external `window.open` is used, which devs generally prefer).

---


## Goal

When working on an SSH workspace, automatically surface ports that remote processes
bind (`npm run dev` → :5173, a database → :5432, etc.) and — with the user's
permission — forward them to `localhost:<port>` on the GUI host so they're reachable
locally (browser, DB client, etc.).

## Decisions (locked)

- **Trigger policy: ask-per-port, remember per connection.** Never auto-forward
  silently. The first time a given port appears on a given connection, prompt
  (toast with Forward / Ignore / Always-forward-this-port / Never). Remember the
  choice per connection profile so it's silent thereafter.
- **Scope: SSH workspaces only** for v1. WSL (localhost already mirrored to Windows)
  and Docker are out of scope; the detection layer is transport-agnostic so they can
  follow later as surface-only.
- **Surfacing: persistent "Ports" panel + toasts.** A VS Code-style panel lists active
  forwards per desktop/connection with open/copy/stop; a toast announces each new
  detected port and carries the prompt actions.

## Non-goals (v1)

- Remote forwards (local → remote). Local-forward only.
- WSL/Docker tunnels.
- Forwarding non-loopback binds to the public internet.
- Rewriting the in-app viewer; web ports just deep-link into the existing viewer/iframe
  or the external browser.

## Architecture

### 1. Detection — session server is the source of truth

Reuse `NetworkService.GetListenersAsync()` (already runs on the session server; parses
`ss -tlnp/-ulnp` into port + pid + process + well-known service name).

- New session-server RPC `net.listeners` returning the current `ListenerEntry[]`.
- The session server runs a lightweight poller (≈1.5s while ≥1 PTY/agent is attached;
  paused when idle) that diffs snapshots and emits bridge notifications:
  - `net:listener:added` `{ port, protocol, processName, pid, serviceName }`
  - `net:listener:removed` `{ port }`
- Filtering at the source: only loopback / `0.0.0.0` / `::` binds; **ignore** the
  session-server's own socket, sshd, and a configurable ignore-list. Debounce so a
  port must persist one poll cycle before it's announced (skips ephemeral binds).
- Routed to the GUI through the existing `BridgeNotificationRouter` →
  `BridgeSessionContext` notification path used by `pty:*` / `copilot:*`.
- Optional accelerator (phase 2): scrape PTY output for `https?://localhost:PORT` /
  `Local:` lines to attach a friendly URL and announce faster. `ss` polling stays the
  authority; URL scrape only enriches/labels.

### 2. Forwarding — Tmds.Ssh direct-tcpip in the GUI

`WorkspaceConnection` already owns the live `SshClient`. Add a `PortForwardService`
(per connection) that, on an approved port:

1. Picks a local port: prefer the same number; if taken, pick the next free and record
   the remap (surfaced in the panel/toast).
2. Binds a `TcpListener` on `127.0.0.1:<localPort>`.
3. Per accepted socket, opens `_client.OpenTcpConnectionAsync("localhost", remotePort)`
   and bidirectionally copies bytes until either side closes.
4. Registers the forward `{ connectionId, remotePort, localPort, serviceName, state }`.

Concurrency/cleanup follow existing discipline: subscriptions via
`EventSubscriptionTracker`; the listener + per-connection CTS torn down on stop.

### 3. Lifecycle

- Tear down a forward when: `net:listener:removed` fires for it, the owning process
  exits, the desktop/connection detaches, or the user clicks Stop.
- On reconnect, re-establish forwards whose remembered policy is Forward/Always and
  whose listener is still present.
- Forwards are GUI-side (they bind local sockets) but the *policy* and *active set* are
  reported to the panel via the store; nothing critical is lost on GUI restart beyond
  the local sockets, which re-establish on reconnect.

### 4. Prompt + remembered policy

- Per-port decision persisted on the **connection profile**: `Forward | Always | Ignore | Never`.
  (`Always`/`Never` = silent forward/skip on future appearances; `Forward`/`Ignore` =
  one-shot for this occurrence.)
- Stored alongside existing connection-profile settings
  (`ConnectionProfileService` / store).

## Message protocol (follows `domain:action`)

Server → GUI (bridge notifications): `net:listener:added`, `net:listener:removed`.
GUI ↔ server RPC: `net.listeners` (snapshot on attach).
GUI internal (frontend ↔ backend):

| Message | Dir | Purpose |
|---|---|---|
| `forward:detected` | B→F | new port found (drives toast + prompt) |
| `forward:start` | F→B | user approved; start a forward |
| `forward:started` | B→F | forward active `{ remotePort, localPort, remapped }` |
| `forward:stop` | F→B | stop a forward |
| `forward:stopped` | B→F | forward torn down |
| `forward:list` | F→B | request current forwards (panel open / reattach) |
| `forward:policy:set` | F→B | persist per-port decision on the profile |

## New components

Backend:
- `App/Handlers/PortForwardMessageHandler.cs` (`IMessageHandler`; **not** added to
  `MessageRouter` directly — god-object rule).
- `Pty/Transport/PortForwardService.cs` (per-connection listener + tunnel registry).
- Session server: `net.listeners` RPC + listener poller emitting `net:listener:*`.

Frontend:
- `lib/stores/port-forward.svelte.ts` (rune store; WS handlers wrapped in `flushSync`).
- `lib/components/PortsPanel.svelte` (active forwards per desktop; open/copy/stop).
- Toast wired through existing `NotificationService`/notification store with prompt actions.

## Edge cases / safety

- Only bind to `127.0.0.1` locally; never `0.0.0.0`.
- Skip the session-server socket, sshd, and well-known noise; honor an ignore-list.
- Local-port collisions → remap + surface; never silently fail.
- Multiple desktops on the same connection share one forward (dedupe by
  `connectionId+remotePort`).
- Rapid bind/unbind (HMR restarts) → debounce; keep the forward warm briefly across a
  restart instead of flapping.
- DB ports: expose `localhost:<port>` + copy; do not auto-open.

## Testing (SSH MUST use Docker fixtures — never skipped)

- Unit: `ss` diff logic; local-port allocation/remap; policy resolution.
- Integration (in-process session server): `net.listeners` RPC; poller emits
  added/removed on a real bound socket.
- E2E (Playwright + SSH Docker fixtures): start a listener in the container
  (`python3 -m http.server`), assert `forward:detected` → approve → `localhost:<port>`
  reachable from the test; stop the listener → forward torn down. Cover a remapped-port
  case and the remembered-policy (silent on second appearance) case.

## Phased plan

1. **Detect + list (no tunnel):** `net.listeners` RPC, poller + `net:listener:*`,
   `forward:detected`, Ports panel showing detected (un-forwarded) ports + toasts.
2. **Forward:** `PortForwardService` (Tmds.Ssh tunnel), `forward:start/stop`, open/copy.
3. **Policy + persistence:** per-port decisions on the profile; silent Always/Never;
   reconnect re-establishment.
4. **Polish:** PTY URL-scrape enrichment, web deep-link into in-app viewer, debounce
   tuning for HMR restarts.
