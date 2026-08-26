using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles process.* RPC methods: run (standalone), spawn, list, kill, input, resize.
/// process.spawn creates PTY processes owned by a SessionManagerInstance.
/// </summary>
internal sealed class ProcessRpcHandler : RpcHandlerBase
{
    private static readonly TimeSpan ProcessRunTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;

    /// <summary>
    /// Global index of all managed processes by processId for O(1) lookup.
    ///
    /// Keyed to PROCESS lifetime, not client lifetime: a spawned process belongs to its session
    /// manager, which outlives the connection under the tmux model, so the entry must survive a
    /// disconnect or a reconnecting client could never resolve its own process again. Pruned when
    /// the process exits (<see cref="OnProcessExited"/>) and by <see cref="PruneExitedProcesses"/>
    /// for processes torn down without an exit event (e.g. their session manager was swept).
    /// </summary>
    private readonly ConcurrentDictionary<string, ManagedProcess> _processIndex = new();

    // processId -> currently-owning clientId. process.exited must reach only the owner and never
    // fan out, so this is re-pointed on every attach and dropped when that client disconnects.
    // Unlike the index, this IS client-scoped.
    private readonly ConcurrentDictionary<string, string> _processOwners = new();

    public ProcessRpcHandler(
        ConcurrentDictionary<string, SessionManagerInstance> sessionManagers,
        ConcurrentDictionary<string, ServerClient> clients)
    {
        _sessionManagers = sessionManagers;
        _clients = clients;

        Register("process.run", HandleProcessRun);
        Register("process.spawn", HandleProcessSpawn);
        Register("process.list", HandleProcessList);
        Register("process.kill", HandleProcessKill);
        Register("process.input", HandleProcessInput);
        Register("process.resize", HandleProcessResize);
        Register("process.background", HandleProcessBackground);
        Register("process.foreground", HandleProcessForeground);
        Register("process.detach", HandleProcessDetach);
        Register("process.attach", HandleProcessAttach);
    }

    private async Task HandleProcessSpawn(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionManagerId = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionManagerId' parameter", cancellationToken);
            return;
        }

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session manager '{sessionManagerId}' not found", cancellationToken);
            return;
        }

        var command = request.GetStringParam("command") ?? ShellResolver.GetDefaultShell();
        var cols = GetIntParam(request, "cols") ?? 80;
        var rows = GetIntParam(request, "rows") ?? 24;

        string[]? args = null;
        if (request.GetParam("args") is { } argsEl && argsEl.ValueKind == JsonValueKind.Array)
        {
            args = argsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
        }

        // Default TRUE: every existing caller spawns something that draws (/x, shells), and a
        // client that predates this parameter must keep getting a terminal.
        var usePty = request.GetParam("usePty") is { } ptyEl && ptyEl.ValueKind == JsonValueKind.False
            ? false
            : true;

        try
        {
            var managed = await sm.SpawnProcessAsync(command, args, cols, rows,
                OnProcessExited, cancellationToken, usePty);

            // Add to global process index for fast lookup
            _processIndex.TryAdd(managed.Id, managed);
            _processOwners[managed.Id] = client.Id;

            // Attach client and start reading output
            managed.AttachAndStartReading(client);

            ServerLog.Log($"process.spawn: id={managed.Id} pid={managed.Model.Pid} sm={sessionManagerId}");

            if (!request.IsNotification)
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    processId = managed.Id,
                    pid = managed.Model.Pid,
                    sessionManagerId
                }, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.spawn", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("process.spawn", ex);
        }
    }

    private async Task HandleProcessList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionManagerId' parameter", cancellationToken);
            return;
        }

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session manager '{sessionManagerId}' not found", cancellationToken);
            return;
        }

        var processes = new List<object>();
        foreach (var managed in sm.GetAllProcesses())
        {
            var m = managed.Model;
            processes.Add(new
            {
                processId = m.Id,
                sessionManagerId = m.SessionManagerId,
                pid = m.Pid,
                kind = m.Kind.ToString(),
                command = m.Command,
                name = m.Name,
                state = m.State.ToString(),
                exitCode = m.ExitCode,
                cols = m.Cols,
                rows = m.Rows,
                startedAt = m.StartedAt.ToString("O"),
                exitedAt = m.ExitedAt?.ToString("O")
            });
        }

        await client.WriteResponseAsync(request.Id, new { processes }, cancellationToken);
    }

    private async Task HandleProcessKill(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        managed.Kill();

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                killed = true
            }, cancellationToken);
        }
    }

    private async Task HandleProcessInput(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        var data = request.GetStringParam("data");

        if (string.IsNullOrEmpty(processId) || data is null)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' and/or 'data' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        try
        {
            managed.WriteInput(data);
        }
        catch (ArgumentException ex)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    ex.Message, cancellationToken);
            return;
        }
        catch (InvalidOperationException ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.input", ex,
                    cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { processId, written = true },
                cancellationToken);
        }
    }

    private async Task HandleProcessResize(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");
        if (cols is null || rows is null || cols <= 0 || rows <= 0)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing or invalid 'cols' and/or 'rows' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        try
        {
            managed.Resize(cols.Value, rows.Value);
        }
        catch (InvalidOperationException ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.resize", ex,
                    cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                cols = cols.Value,
                rows = rows.Value
            }, cancellationToken);
        }
    }

    private async Task HandleProcessBackground(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        if (!managed.Background())
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    $"Cannot background process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString()
            }, cancellationToken);
        }
    }

    private async Task HandleProcessForeground(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        if (!await managed.ForegroundAsync())
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    $"Cannot foreground process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString()
            }, cancellationToken);
        }
    }

    private async Task HandleProcessDetach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        if (!managed.Detach())
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    $"Cannot detach process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString()
            }, cancellationToken);
        }
    }

    private async Task HandleProcessAttach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Process '{processId}' not found", cancellationToken);
            return;
        }

        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");

        if (!await managed.AttachAsync(client, cols, rows))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    $"Cannot attach process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        // The attaching client is now the owner: after a reconnect the original owner is gone, and
        // process.exited must reach whoever currently holds the process, not a dead connection.
        _processOwners[processId] = client.Id;

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString(),
                cols = managed.Model.Cols,
                rows = managed.Model.Rows
            }, cancellationToken);
        }
    }

    private void OnProcessExited(string sessionManagerId, string processId, int exitCode)
    {
        ServerLog.Log($"process.exited: processId={processId} exitCode={exitCode}");

        // Prune the index so the exited (soon-disposed) process is no longer resolvable.
        _processIndex.TryRemove(processId, out _);
        var hadOwner = _processOwners.TryRemove(processId, out var ownerId);

        var notification = JsonRpcProtocol.SerializeNotification("process.exited", new
        {
            processId,
            sessionManagerId,
            exitCode
        });

        // Notify only the owning client; never fan out to every connection.
        if (hadOwner && _clients.TryGetValue(ownerId!, out var client))
        {
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        }
    }

    /// <summary>
    /// Drops the OWNERSHIP claims of a disconnecting client, so a later <c>process.exited</c> is
    /// not addressed to a dead connection.
    ///
    /// It deliberately leaves <see cref="_processIndex"/> intact. Processes belong to their
    /// session manager, which survives a disconnect under the tmux model — dropping the index
    /// entry here made every surviving process unresolvable after a reconnect, so
    /// <c>process.attach</c> / <c>input</c> / <c>kill</c> answered "Process not found" and the
    /// detach-reconnect-reattach contract could not complete. Index entries are keyed to process
    /// lifetime instead (exit, or <see cref="PruneExitedProcesses"/>).
    /// </summary>
    public void CleanupClient(string clientId)
    {
        foreach (var (processId, ownerId) in _processOwners)
        {
            if (ownerId != clientId) continue;
            _processOwners.TryRemove(new KeyValuePair<string, string>(processId, clientId));
        }
    }

    /// <summary>
    /// Detaches every process still attached to a disconnecting client, so the model stops
    /// claiming someone is receiving output when nobody is.
    ///
    /// <para>
    /// Dropping ownership alone was not enough. <see cref="ProcessModelState"/> stayed
    /// <c>Running</c> with a dead <c>_attachedClient</c>, and <c>Running -> Running</c> is not a
    /// legal transition — so the reconnecting GUI's <c>process.attach</c> was refused with
    /// "Cannot attach process in state 'Running'". Moving to Detached is both the truthful state
    /// and the one attach can come back from.
    /// </para>
    /// <para>
    /// Takes the <see cref="ServerClient"/> rather than an id because the detach is id-checked
    /// against the currently attached instance: this runs after the socket died, and a
    /// reconnecting GUI may already have attached.
    /// </para>
    /// </summary>
    public void DetachClientProcesses(ServerClient client)
    {
        var detached = 0;
        foreach (var (_, managed) in _processIndex)
        {
            try
            {
                if (managed.DetachIf(client)) detached++;
            }
            catch (Exception ex)
            {
                // One bad process must not stop the rest from being released.
                ServerLog.Log($"process detach on disconnect threw: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (detached > 0)
            ServerLog.Log($"Detached {detached} process(es) from a disconnecting client; they keep running");
    }

    /// <summary>
    /// Drops index entries for processes that have exited. Backstop for processes torn down
    /// without an exit event reaching <see cref="OnProcessExited"/> — notably those disposed
    /// wholesale when their session manager is swept — so the index cannot grow unbounded or keep
    /// disposed processes resolvable. Driven from the server's periodic sweep.
    /// </summary>
    internal int PruneExitedProcesses()
    {
        var pruned = 0;
        foreach (var (processId, managed) in _processIndex)
        {
            if (managed.Model.State != ProcessModelState.Exited) continue;
            if (!_processIndex.TryRemove(new KeyValuePair<string, ManagedProcess>(processId, managed)))
                continue;
            _processOwners.TryRemove(processId, out _);
            pruned++;
        }
        return pruned;
    }

    // --- Existing process.run (standalone, non-PTY) ---

    /// <summary>
    /// Validates that a command name does not contain shell metacharacters or path traversal.
    /// Only bare executable names (e.g. "git", "dotnet") or absolute paths to executables
    /// are permitted.
    /// </summary>
    private static bool IsValidCommandName(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        foreach (var ch in command)
        {
            if (ch is '|' or '&' or ';' or '$' or '`' or '(' or ')' or '{' or '}'
                or '<' or '>' or '\'' or '"' or '\\' or '\n' or '\r' or '!' or '~')
                return false;
        }

        if (command.Contains(".."))
            return false;

        return true;
    }

    private async Task HandleProcessRun(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var command = request.GetStringParam("command");
        var arguments = request.GetStringParam("arguments") ?? "";
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(command))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'command' parameter", cancellationToken);
            return;
        }

        if (!IsValidCommandName(command))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Invalid command name: contains disallowed characters", cancellationToken);
            return;
        }

        var workingDirectory = !string.IsNullOrEmpty(cwd) ? cwd : null;

        try
        {
            var (stdout, stderr, exitCode) = await ProcessRunner.RunAsync(
                command, arguments, cancellationToken,
                workingDirectory: workingDirectory,
                timeout: ProcessRunTimeout,
                outputEncoding: Encoding.UTF8);

            await client.WriteResponseAsync(request.Id,
                new { exitCode, stdout, stderr }, cancellationToken);
        }
        catch (TimeoutException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                $"Process '{command}' timed out after {ProcessRunTimeout.TotalSeconds:F0}s",
                cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.run", ex,
                cancellationToken);
        }
    }

}
