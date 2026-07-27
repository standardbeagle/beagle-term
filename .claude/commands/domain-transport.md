# Transport Layer Domain Guide

You are working on BeagleTerm's transport layer. Before making changes, review this checklist.

## Architecture Overview

Three transport planes:
1. **Frontend <-> Backend**: `IMessageTransport` (PhotinoTransport for desktop, WebSocketTransport for dev)
2. **Backend <-> Session Server**: `ISessionBridge` (JSON-RPC 2.0 over streams)
3. **Remote Bootstrap**: WslConnection / WorkspaceConnection (deploy + daemon management)

## Key Files

- `src/BeagleTerm/App/IMessageTransport.cs` — frontend transport interface
- `src/BeagleTerm/App/WebSocketTransport.cs` — dev mode (per-client SemaphoreSlim for send serialization)
- `src/BeagleTerm/App/PhotinoTransport.cs` — desktop mode (UI thread marshaling via Invoke)
- `src/BeagleTerm/Pty/Transport/ISessionBridge.cs` — bridge interface
- `src/BeagleTerm/Pty/Transport/SessionBridge.cs` — JSON-RPC protocol handler
- `src/BeagleTerm/Pty/Transport/LocalSessionBridge.cs` — local server process wrapper
- `src/BeagleTerm/Pty/Transport/WorkspaceConnection.cs` — SSH bootstrap + bridge
- `src/BeagleTerm/Pty/Transport/WslConnection.cs` — WSL bootstrap + bridge
- `src/BeagleTerm/Pty/Transport/TransportConfig.cs` — config parsing + SSH config resolution
- `src/BeagleTerm.Core/Terminal/JsonRpcProtocol.cs` — serialization/parsing
- `src/BeagleTerm.SessionServer/StdioBridge.cs` — --attach mode stdio relay

## Pre-Change Checklist

- [ ] Read the target file(s) before modifying
- [ ] All operations go through ISessionBridge — never direct File/Process calls (session-bridge-first rule)
- [ ] WebSocket sends MUST be serialized per-client via SemaphoreSlim (one outstanding SendAsync allowed)
- [ ] Photino sends MUST marshal to UI thread via `_window.Invoke()`
- [ ] SessionBridge notification handler exceptions are logged, never rethrown (don't break read loop)
- [ ] All pending requests are failed with IOException on disconnect (FailAllPending pattern)
- [ ] Use correlation IDs for any new session creation flows
- [ ] Connection managers use per-host SemaphoreSlim for serialized connection creation
- [ ] WorkspaceConnectionManager reconnects with exponential backoff (1s, 2s, 4s, 8s, 16s, 30s cap)
- [ ] WslConnectionManager reconnects with fixed delays (500ms, 1000ms, 2000ms, 3 attempts max)
- [ ] LocalSessionBridge does NOT auto-reconnect — failure is fatal

## Concurrency Patterns

- `ConcurrentDictionary` for pending requests, connection caches, session registries
- `SemaphoreSlim(1,1)` for send serialization and connection creation locks
- `Volatile.Read` for lock-free fast paths on bridge references
- `Interlocked` operations for disposal flags and request ID counters
- `TaskCompletionSource` with `RunContinuationsAsynchronously` for request/response correlation
- Cancellation registration on TCS for request timeout

## Testing Requirements

- Test both success and disconnect scenarios for SendRequestAsync
- Test reconnection behavior (WorkspaceConnectionManager exponential backoff)
- Test notification filtering by sessionId (prevents cross-session contamination)
- Test stale socket cleanup in WSL/SSH probe scripts
- Multi-desktop tests required for any session-related transport changes
- Backend must be restarted between large E2E test runs (runspace exhaustion)

## Common Pitfalls

- Forgetting send serialization causes silently dropped messages (especially ps.complete)
- Not filtering notifications by sessionId on shared bridges causes cross-session leaks
- Calling SendAsync while another is outstanding throws on WebSocket
- Reading from SSH RemoteProcess requires delegate-based SessionBridge constructor (not StreamReader)
- Port 5280 can get stale HttpListener ACL on Windows — check port-configuration rule
