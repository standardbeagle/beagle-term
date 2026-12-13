# Session Management Domain Guide

Verified against source 2026-08-11.

## Model

Tmux-like: session state lives on the session server, not the GUI. The GUI is a thin
attach/detach client that owns no critical state. Before adding state, ask **"must this
survive a GUI restart?"** — if yes it belongs on the server.

Server-owned today: PTY sessions, AI chat, desktop layout, execution history, file/git ops.
The migration is complete; there is no "blocked on LocalSessionBridge" work left.

## Key files

**GUI** — `PowerShell/SessionContextManager.cs` (routes by sessionId) ·
`PowerShell/RemoteSessionContext.cs` (ISessionContext over the bridge) ·
`App/Handlers/TerminalExecutionHandler.cs` · `WorkspaceMessageHandler.cs` · `SmHandler.cs`

**Server** — `SessionServer.cs` (RPC daemon, ~1250 lines) · `SessionManagerInstance.cs`
(per-session PS host, CWD, env) · `PsRpcHandler.cs` · `SmRpcHandler.cs` · `AiRpcHandler.cs` ·
`FileRpcHandler.cs` · `AiSessionManager.cs` · `AcpRpcHandler.cs` · `LegacyCopilotTranscripts.cs` (read-only)

**Connections** — `LocalSessionBridgeManager.cs` · `WorkspaceConnectionManager.cs` (SSH) ·
`WslConnectionManager.cs`. Both remote managers share `RemoteConnectionManagerBase`:
exponential backoff 1s→30s cap, 30 attempts. See `/domain-transport`.

## Invariants

- Everything goes through `ISessionBridge`/`ISessionContext` — never bypass for "local-only".
- Never branch on `IsRemote`/`IsLocal`; the transport abstraction handles it.
- Filesystem/process features: add the SessionServer RPC **first**, then the thin proxy.
- Correlation IDs on every session-creation flow — a null sessionId matches *everything*
  (`.claude/rules/correlation-ids.md`).
- Remote `/commands` use remote resources: `/claude` on a WSL workspace runs on that WSL host.
- Concurrent runspace access is serialized via `Channel<Func<Task>>`.
- Don't grow `SessionServer.cs` — extract handler classes (`.claude/rules/god-objects.md`).

## Lifecycle

```
Create:   createSession {desktopId, correlationId} → TerminalExecutionHandler
          → SessionContextManager.RegisterLocalBridgeSession → bridge session.create
          → SessionManagerInstance (PowerShellHost + CWD + env)
          → sessionCreated {correlationId}
Execute:  execute {command, sessionId} → RemoteSessionContext.ExecuteAsync
          → ps.execute → PsRpcHandler → SessionManagerInstance → PowerShellHost
          → streamed ps.output / ps.object / ps.error / ps.complete
Detach:   GUI disconnect → session survives; reconnect rediscovers via session.list
```

Note `process:*` and `pty:*` are **separate id-spaces** with separate RPCs
(`sm.reconcile` vs `session.list`) — don't cross them.

## Environment isolation — PARTIAL, know the gap

Each `SessionManagerInstance` holds an `_envOverlay` (`:25`). CWD is tracked authoritatively
per-session; shell config is detected once at creation.

- **API path (`ps.setEnvVar`) is isolated.** `PowerShellExecutionEngine.SetEnvironmentVariable`
  deliberately does *not* call `Environment.SetEnvironmentVariable` (see the NOTEs at `:289`,
  `:317`) — writes land in the per-session overlay.
- **Raw `$env:FOO="a"` typed at the terminal is NOT isolated.** Runspaces in one daemon share
  the process env block, so it leaks to other sessions and into every subsequently spawned
  PTY. Open epic `01KY91YV3PV` (out-of-process PS host per session) is the fix.

So do not claim "sessions have independent env" without qualifying which path. Any test
proving isolation must drive the write through `ExecuteAsync`, not `ps.setEnvVar` — the API
path passes while the real vector still leaks.

## Testing

- Multi-desktop tests for every session feature (`.claude/rules/test-multi-desktop.md`):
  Desktop A's output must never appear in B.
- Reconnect: state survives bridge disconnect/reconnect.
- correlationId filtering: concurrent creates don't cross-contaminate.
- **The fast gate excludes `.SessionServer.`** — a SessionServer isolation test "passing" the
  gate may never have run. Run its filter explicitly and confirm a nonzero count.
- Restart the backend between large E2E runs (runspace exhaustion).
