# PowerShell Integration Domain Guide

You are working on BeagleTerm's PowerShell integration layers. Before making changes, review this checklist.

## Architecture Overview

Three-tier execution pipeline:
1. **PowerShellHost** (BeagleTerm.Core) — in-process runspace, streaming execution, object conversion
2. **SessionManagerInstance** (SessionServer) — per-session wrapper, CWD tracking, env overlay
3. **PsRpcHandler** (SessionServer) — JSON-RPC dispatch for ps.* methods

## Key Files

### Core PowerShell (BeagleTerm.Core)
- `PowerShell/PowerShellHost.cs` — runspace management, ExecuteAsync, LoadPsBash, InjectFunctions
- `PowerShell/IObjectTypeConverter.cs` — converter interface + ObjectTypeConverterHelpers
- `PowerShell/CommandAliasResolver.cs` — alias->cmdlet mapping, PTY vs SDK routing
- `PowerShell/OutputTypeRegistry.cs` — cmdlet->output type mapping for completions
- `PowerShell/PipelineContextAnalyzer.cs` — pipeline-aware completion context
- `PowerShell/SmartCompletionProvider.cs` — property-aware tab completions
- `PowerShell/Types/OutputTypes.cs` — ObjectData, ObjectKind, ColumnDef, ObjectAction
- `PowerShell/ServiceRegistration.cs` — (VariableName, Service, ScriptFile, Category)
- `PowerShell/Scripts/*.ps1` — embedded PS scripts that wrap C# services

### Session Server (BeagleTerm.SessionServer)
- `SessionManagerInstance.cs` — per-session PowerShellHost wrapper, CWD, env overlay
- `PsRpcHandler.cs` — ps.execute, ps.cancel, ps.getCompletions, ps.resolveCommand
- `SessionServer.cs` — RPC dispatch, client management (~1250 lines; still large — extract
  handlers rather than growing it, see `.claude/rules/god-objects.md`)

### Service Layer (BeagleTerm.Services)
- `BeagleServices.cs` — registers all converters and service registrations
- `Converters/*.cs` — 10 converters (Git, Api, Db, FileSystem, Process, etc.)

## Pre-Change Checklist

- [ ] Read the target file(s) before modifying
- [ ] PSHOME must be set to AppContext.BaseDirectory before any PS SDK calls
- [ ] No PublishSingleFile — Assembly.Location is null in single-file bundles
- [ ] All operations route through session bridge — never direct PowerShell.Create() in handlers
- [ ] PowerShell runspace is NOT thread-safe — execution serialized via Channel<Func<Task>>
- [ ] Object converters checked in array order — place specific converters before generic ones
- [ ] Don't add RPC methods directly to SessionServer.cs — extract to handler classes

## Adding a New Object Type (Widget Suite)

1. **Types**: Add enum value to `ObjectKind` in `OutputTypes.cs`
2. **Converter**: Create `XxxObjectConverter.cs` implementing `IObjectTypeConverter`
   - Match on `psObject.TypeNames.Any(t => t == "BeagleXxx")`
   - Use `ObjectTypeConverterHelpers.BuildObjectData()` for construction
   - Use `GetPsProperty()` for safe property extraction
3. **Register**: Add to `BeagleServices.Converters` array (order matters)
4. **OutputTypeRegistry**: Add function->type mapping to `WellKnownOutputTypes`
5. **CommandAliasResolver**: Add alias->function mapping to `AliasToCmdlet` (for PTY routing)
6. **Frontend**: Create widget, register in WidgetRenderer, add to WidgetKind type

## Adding a New C# Service (Injected Functions)

1. **Service class**: Implement in `BeagleTerm.Services/` with async methods
2. **PS script**: Create `XxxFunctions.ps1` in `PowerShell/Scripts/` (embedded resource)
   - Access service via `$global:__BeagleXxxService`
   - Return PSCustomObjects with `PSTypeName = 'BeagleXxx'`
3. **Registration**: Add `ServiceRegistration` to `BeagleServices.Registrations`
4. **Converter**: Create matching `IObjectTypeConverter`

## Execution Flow

```
Frontend: send("sm:exec", { command, sessionManagerId, executionId, cwd?, bashMode?, routePty?, correlationId })
  (execution-actions.svelte.ts; the legacy `execute` route is gone — see docs/api/messages.md)
  -> MessageRouter -> SmHandler.HandleSmExecAsync()
     `clear`/`cls` short-circuit to terminal:clear + sm:exec:complete (a VIEW action, never run)
  -> GetBridgeForSessionAsync(sessionManagerId) -> ISessionBridge
  -> bridge.SendRequestAsync("sm.exec", { sessionId, command, cwd, bashMode })
     routePty (typed commands): statically PowerShell -> sm.exec; otherwise sm.execRouted, which
     routes under the runspace gate (30s wait behind a running command) and either queues or
     answers { route: "pty", resolvedCommand } without running -> sm:exec:routed -> the frontend
     spawns an inline PTY. MethodNotFound (older daemon) -> ps.resolveCommand, then sm.exec.
  -> SessionServer.DispatchAsync() -> SmRpcHandler (sm.exec)
     reply { sessionId, executionId } -> GUI adds clientExecutionId -> sm:exec:started
  -> SessionManagerInstance.ExecuteAsync(command, callbacks)
  -> PowerShellHost.ExecuteAsync()
    -> BeginInvoke (async) with streaming DataAdded handlers
    -> Output: OutputBlock (text) or ObjectData (via converters)
    -> 16ms batched output notifications back through bridge
       sm.output -> sm:output, sm.object -> sm:object, sm.error -> sm:exec:error
  -> sm.complete notification (-> sm:complete) with updated CWD
```

## ps-bash Integration

- PsBash loaded via `Import-Module PsBash -Global -DisableNameChecking` in `LoadPsBash()`
- ps-bash aliases (ls, grep, find, etc.) route through PS SDK for typed object output
- `PsBashObjectConverter` converts PsBash.* types to ObjectData for widget rendering
- Auto-installed on remote hosts during deploy via curl + unzip from PSGallery

## Testing Requirements

- Backend tests: `dotnet test tests/BeagleTerm.Tests/ --filter "Category!=Live"`
- Known failures: `ExecuteAsync_AddsToHistory` (reads real PS history), `ClaudeSessionTests.Exited` (timing)
- Test converters with mock PSObjects carrying the expected TypeNames
- Test CommandAliasResolver.Resolve() returns correct function names
- Test that new aliases route through PS SDK (TryResolveWithoutRunspace returns false)

## Common Pitfalls

- Concurrent runspace access crashes — always serialize via Channel
- Forgetting to update CommandAliasResolver when adding new aliases — causes PTY routing
- Object converter order matters — generic converters shadow specific ones
- ResultTracking variables ($__LastResult, $__Screen, etc.) updated AFTER each pipeline
- CWD updated from runspace after each command — stale if Set-Location failed
- env overlay needed because PowerShell runspaces share process-level environment
