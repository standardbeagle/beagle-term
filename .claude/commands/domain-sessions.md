# Session Management Domain Guide

You are working on BeagleTerm's session management layer. Before making changes, review this checklist.

## Architecture Overview

BeagleTerm follows a **tmux-like architecture**: all session state lives on the session server, not the GUI.

- **Session server is source of truth**: PTY sessions, AI chat, desktop layout, execution history
- **GUI is a thin attach/detach client**: renders server state, owns no critical state
- **Per-connection persistence**: state survives GUI restarts and reconnects
- **Ask**: "Does this state need to survive a GUI restart?" If yes, it belongs on the session server

## Key Files

### GUI Side
- `src/BeagleTerm/PowerShell/SessionContextManager.cs` — routes ops through bridges by sessionId
- `src/BeagleTerm/PowerShell/RemoteSessionContext.cs` — ISessionContext adapter for bridge
- `src/BeagleTerm/PowerShell/SessionManager.cs` — GUI session lifecycle (deprecated path)
- `src/BeagleTerm/App/Handlers/TerminalExecutionHandler.cs` — execute, cancel, createSession
- `src/BeagleTerm/App/Handlers/WorkspaceMessageHandler.cs` — workspace attach/detach
- `src/BeagleTerm/App/Handlers/SmHandler.cs` — session manager operations

### Server Side
- `src/BeagleTerm.SessionServer/SessionServer.cs` — RPC daemon, client/session management
- `src/BeagleTerm.SessionServer/SessionManagerInstance.cs` — per-session PS host, CWD, env
- `src/BeagleTerm.SessionServer/PsRpcHandler.cs` — ps.* RPC method dispatch
- `src/BeagleTerm.SessionServer/AiRpcHandler.cs` — AI session RPC methods
- `src/BeagleTerm.SessionServer/FileRpcHandler.cs` — file operation RPC methods
- `src/BeagleTerm.SessionServer/SmRpcHandler.cs` — session manager lifecycle RPC

### Connection Management
- `src/BeagleTerm/Pty/Transport/LocalSessionBridgeManager.cs` — local bridge singleton
- `src/BeagleTerm/Pty/Transport/WorkspaceConnectionManager.cs` — SSH with auto-reconnect
- `src/BeagleTerm/Pty/Transport/WslConnectionManager.cs` — WSL with 3-attempt reconnect

## Pre-Change Checklist

- [ ] Read the target file(s) before modifying
- [ ] All operations go through ISessionBridge/ISessionContext — never bypass the bridge
- [ ] Never check IsRemote/IsLocal to branch behavior — transport abstraction handles it
- [ ] New features that access filesystem/processes: add RPC method to SessionServer FIRST
- [ ] Use correlation IDs for all session creation flows
- [ ] Session IDs are filtering keys on shared bridges — always check sessionId match
- [ ] Don't add to SessionServer.cs directly (2173 lines) — extract to handler classes
- [ ] Remote /commands use remote resources (e.g., /claude on WSL runs Claude on WSL host)

## Session Lifecycle

```
Create:
  Frontend: send("createSession", { desktopId, correlationId })
  -> TerminalExecutionHandler.HandleCreateSession()
  -> SessionContextManager.RegisterLocalBridgeSession(sessionId)
  -> bridge.SendRequestAsync("session.create", { sessionId })
  -> SessionServer creates SessionManagerInstance (PowerShellHost + CWD + env)
  -> Frontend receives "sessionCreated" with matching correlationId

Execute:
  Frontend: send("execute", { command, sessionId })
  -> RemoteSessionContext.ExecuteAsync(command)
  -> bridge: ps.execute -> PsRpcHandler -> SessionManagerInstance -> PowerShellHost
  -> Streamed results: ps.output, ps.object, ps.error, ps.complete

Detach/Reattach:
  GUI disconnect -> session survives on server
  GUI reconnect -> bridge re-established, sessions discoverable via session.list
```

## Environment Isolation

Each SessionManagerInstance has an env overlay dictionary:
- Base vars from PowerShell runspace (process-level, shared)
- Overlay tracks per-session changes (two sessions in same process have independent env)
- CWD tracked authoritatively per-session (updated after every command)
- Shell config detected once at session creation (login shell, PATH, locale)

## Implementation Status

- **Done**: PTY sessions, file ops, git ops, AI sessions via bridge
- **In progress**: LocalSessionBridge unifying local/remote paths
- **Blocked**: Desktop layout persistence, execution history (waiting on LocalSessionBridge)

## Testing Requirements

- Multi-desktop tests required for all session features (test-multi-desktop rule)
- Test session isolation: output from Desktop A must not appear in Desktop B
- Test reconnection: session state survives bridge disconnect/reconnect
- Test correlationId filtering: concurrent creates don't cross-contaminate
- Backend must be restarted between large E2E test runs (70+ tests exhaust runspaces)
- Build SessionServer.dll before E2E: `dotnet build src/BeagleTerm.SessionServer -o src/BeagleTerm/bin/Debug/net10.0/`

## Common Pitfalls

- Bypassing bridge for "local-only" operations — breaks when session runs remotely
- Not filtering notifications by sessionId on shared bridges
- Forgetting correlationId — null === null matches all concurrent creates
- Adding state to GUI that should survive restarts — put it on session server
- Concurrent runspace access — serialized via Channel<Func<Task>>
- PowerShell runspaces share process-level env — use overlay dictionary
