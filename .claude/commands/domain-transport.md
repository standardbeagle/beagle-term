# Transport Layer Domain Guide

Verified against source 2026-08-11. URI-scheme section added 2026-08-15.

## URI schemes select the transport — and `ssh://` is NOT `workspace://`

| URI | TransportConfig | Bridge manager | What you get |
|---|---|---|---|
| `ssh://user@host`, `user@host`, bare alias | `SshTransportConfig` | **none** | no session server, so no terminals |
| `workspace://user@host` | `WorkspaceTransportConfig` | `_workspaceManager` | SSH **+ remote session server** |
| `wsl://distro` | `WslTransportConfig` | `_wslManager` | WSL **+ remote session server** |
| `docker://container` | `DockerTransportConfig` | none | no session server, so no terminals |

Both `ssh://` and `workspace://` parse fine — they are not "invalid vs valid", they are two
different transports that look interchangeable.

**The trap.** `SmHandler.HandleSmConnectAsync`'s transport switch ends with
`_ => new LocalTransportConfig()`. `SshTransportConfig` has no bridge manager, so `sm:connect`
with an `ssh://` URI **silently becomes a LOCAL session** — no error, no warning, everything
runs on the developer's own machine while the UI looks connected.

Anything requiring the session server — `/acp`, `/claude`, `process:spawn` PTYs, file
capabilities, execution history — needs `workspace://`. A test written against `ssh://`
passes while proving nothing about SSH.

**Known design bug:** two spellings of "SSH to this host", one silently degraded. `ssh://`
should alias the workspace transport or fail loudly; the silent local fallback should be
unreachable from an explicitly remote URI.

**Proving remoteness in a test:** execute a command and assert on where it ran
(`$IsLinux`). The status bar is not evidence — it shows a `local` button regardless.
`resetAppState()` discards a workspace session, so remote specs must avoid it.

## Three planes

1. **Frontend ↔ Backend** — `IMessageTransport`: `PhotinoTransport` (desktop), `WebSocketTransport` (dev)
2. **Backend ↔ Session Server** — `ISessionBridge`, JSON-RPC 2.0 over streams
3. **Remote bootstrap** — `WslConnection` / `WorkspaceConnection`: deploy + daemon management

## Key files

- `App/IMessageTransport.cs`, `App/WebSocketTransport.cs`, `App/PhotinoTransport.cs`
- `Pty/Transport/ISessionBridge.cs`, `SessionBridge.cs` (JSON-RPC), `LocalSessionBridge.cs`
- `Pty/Transport/RemoteConnectionBase.cs` — shared bridge lifecycle for SSH + WSL
- `Pty/Transport/RemoteConnectionManagerBase.cs` — shared reconnect/backoff/lock bookkeeping
- `Pty/Transport/WorkspaceConnection.cs` (SSH), `WslConnection.cs` — transport-specific overrides only
- `Pty/Transport/ConnectionDoctor.cs` — per-stage diagnostics; its message strings are the product
- `Pty/Transport/TransportConfig.cs`, `BeagleTerm.Core/Terminal/JsonRpcProtocol.cs`
- `BeagleTerm.SessionServer/StdioBridge.cs` — `--attach` stdio relay

## Invariants

- All operations go through `ISessionBridge` — no direct `File.*`/`Process.Start` in handlers.
- **WebSocket sends: bounded `Channel<string>` + ONE writer task**, the only `SendAsync` caller.
  Not a `SemaphoreSlim` — that approach was superseded and must not come back. Racing
  `SendAsync` silently drops messages.
- Photino sends marshal to the UI thread via `_window.Invoke()`.
- Notification-handler exceptions are logged, never rethrown (rethrow kills the read loop).
- All pending requests fail with `IOException` on disconnect (`FailAllPending`).
- Filter notifications by sessionId on shared bridges, or sessions leak into each other.
- New session-creation flows use correlation IDs (see `.claude/rules/correlation-ids.md`).
- `LocalSessionBridge` does NOT auto-reconnect — failure is fatal.

## Reconnect (shared, defined once)

Both managers inherit exponential backoff from `RemoteConnectionManagerBase`:
**1s, 2s, 4s, 8s, 16s, 30s cap; `MaxReconnectAttempts` = 30.** There is no fixed-delay or
3-attempt path — if you read that somewhere, it is stale.

**Do not unify these deliberate asymmetries.** Base hook defaults encode the lean WSL
behavior; SSH overrides to keep its richer path (BeagleTrace emits, `BootstrapFailed`,
`PasswordProvider`, publish-under-connect-lock race guard, per-attempt Failed→Reconnecting
remap, `_reconnectCts`). A missed hook must degrade toward WSL, never silently grant WSL
SSH's events.

| | SSH | WSL |
|---|---|---|
| Bridge verify timeout | 5s | 15s |
| Connect timeout (`BEAGLE_CONNECT_TIMEOUT_SECONDS`) | 120s | 180s |
| Connect-lock scope | held only to publish | held across the whole reconnect |

## Concurrency

`ConcurrentDictionary` for pending requests/caches · `SemaphoreSlim(1,1)` for connection-creation
locks · `Volatile.Read` for lock-free bridge reads · `Interlocked` for disposal flags and the
`_disconnectRaised` latch · `TaskCompletionSource` with `RunContinuationsAsynchronously`.

The disconnect latch is armed **per-bridge, immediately before `StartReading()`** — not at
`ConnectAsync` entry. `RemoteConnectionBase.WireBridge()` owns that ordering; keep it there so
neither subclass can drift.

## Testing

- Success **and** disconnect paths for `SendRequestAsync`.
- Reconnect: both transports, plus SSH's `BootstrapFailed` and per-attempt remap.
- Notification filtering by sessionId; stale-socket cleanup in the probe scripts.
- Multi-desktop tests for any session-related change (`.claude/rules/test-multi-desktop.md`).
- `ConnectionTimeoutTests` lives under `.Integration.` and is **excluded from the fast gate** —
  run `--filter "FullyQualifiedName~ConnectionTimeoutTests"` explicitly.
- Restart the backend between large E2E runs (runspace exhaustion).

## Pitfalls

- Port 5280 can hold a stale HttpListener ACL on Windows — see `.claude/rules/port-configuration.md`.
- Reading from an SSH `RemoteProcess` needs the delegate-based `SessionBridge` ctor, not `StreamReader`.
- Bare `+=` on a singleton publisher is CI-blocked (`.claude/rules/event-subscriptions.md`). Per-connection
  publishers subscribed by the singleton manager are the *safe* direction and are allowlisted —
  do not "migrate" those to the tracker, which would leak one entry per reconnect.
