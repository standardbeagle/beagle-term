using System.Collections.Concurrent;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all ps.* RPC methods: execute, cancel, getCompletions, getChildren,
/// resolveCommand, resolveEditor, getEnvironment, getEnvVars, setEnvVar,
/// deleteEnvVar, getHistory.
///
/// Delegates to <see cref="SessionManagerInstance"/> for all session-scoped operations.
/// </summary>
internal sealed class PsRpcHandler : RpcHandlerBase
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers;
    private readonly ConcurrentDictionary<string, HashSet<string>> _clientPsSessions;
    private readonly ConcurrentDictionary<string, byte> _jobEventsWired = new();

    /// <summary>
    /// Returns session manager metadata for session.list reporting.
    /// </summary>
    internal IEnumerable<(string SessionId, SessionManagerInstance Manager)> GetAllManagers()
    {
        foreach (var (id, sm) in _sessionManagers)
            yield return (id, sm);
    }

    public PsRpcHandler(
        ConcurrentDictionary<string, SessionManagerInstance> sessionManagers,
        ConcurrentDictionary<string, HashSet<string>> clientPsSessions)
    {
        _sessionManagers = sessionManagers;
        _clientPsSessions = clientPsSessions;

        Register("ps.execute", HandlePsExecute);
        Register("ps.cancel", HandlePsCancel);
        Register("ps.getCompletions", HandlePsGetCompletions);
        Register("ps.getChildren", HandlePsGetChildren);
        Register("ps.resolveCommand", HandlePsResolveCommand);
        Register("ps.resolveEditor", HandlePsResolveEditor);
        Register("ps.getEnvironment", HandlePsGetEnvironment);
        Register("ps.getEnvVars", HandlePsGetEnvVars);
        Register("ps.setEnvVar", HandlePsSetEnvVar);
        Register("ps.deleteEnvVar", HandlePsDeleteEnvVar);
        Register("ps.getHistory", HandlePsGetHistory);
    }

    internal SessionManagerInstance GetOrCreateSessionManager(string sessionId, string clientId)
    {
        if (_sessionManagers.TryGetValue(sessionId, out var existing))
            return existing;

        var sm = new SessionManagerInstance(sessionId, clientId);
        if (_sessionManagers.TryAdd(sessionId, sm))
        {
            var sessions = _clientPsSessions.GetOrAdd(clientId, _ => new HashSet<string>());
            lock (sessions) { sessions.Add(sessionId); }
            return sm;
        }

        // Another thread won the race; dispose our instance and use theirs
        sm.Dispose();
        return _sessionManagers.TryGetValue(sessionId, out var winner)
            ? winner
            : throw new ObjectDisposedException("Client disconnected during session manager initialization");
    }

    /// <summary>
    /// Session manager to answer a ROUTING question in. Routing is a Get-Command lookup, so it
    /// is only correct in the runspace the command will execute in.
    /// </summary>
    /// <remarks>
    /// Never creates a fresh session manager the way <see cref="GetOrCreateSessionManager"/>
    /// does. A brand-new runspace has none of the user's profile aliases or functions loaded,
    /// so it answers "unknown command" for precisely the things this lookup exists to
    /// classify — and "unknown" routes to a PTY that then cannot exec an alias name. When the
    /// requested id is not registered, prefer an existing session manager belonging to this
    /// client (there is normally exactly one) over inventing an empty one.
    /// </remarks>
    private SessionManagerInstance GetSessionManagerForResolve(string sessionId, string clientId)
    {
        if (_sessionManagers.TryGetValue(sessionId, out var exact))
            return exact;

        if (_clientPsSessions.TryGetValue(clientId, out var owned))
        {
            string[] candidates;
            lock (owned) { candidates = owned.ToArray(); }

            foreach (var candidate in candidates)
            {
                if (_sessionManagers.TryGetValue(candidate, out var sm))
                {
                    ServerLog.Log($"ps.resolveCommand: session '{sessionId}' not registered; " +
                        $"resolving in this client's session '{candidate}' instead");
                    return sm;
                }
            }
        }

        // Nothing exists yet (resolution before the first connect). Creating one here is the
        // only option, and it is correct for that case: there are no user aliases to miss.
        return GetOrCreateSessionManager(sessionId, clientId);
    }

    private async Task HandlePsExecute(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var command = request.GetStringParam("command");
        if (string.IsNullOrEmpty(command))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'command' parameter", cancellationToken);
            return;
        }

        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        var cwd = request.GetStringParam("cwd");
        // Stamp every ps.* notification with an executionId so output can be attributed to the
        // right command even if a client issues overlapping execs (they serialize, but the
        // ack returns before the prior exec drains). sm.* already carries an executionId.
        var executionId = request.GetStringParam("executionId") ?? Guid.NewGuid().ToString("N");

        SessionManagerInstance sm;
        try
        {
            sm = GetOrCreateSessionManager(sessionId, client.Id);
            WireJobEventsIfNeeded(sessionId, sm, client);
        }
        catch
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "PowerShell not available on remote host", cancellationToken);
            return;
        }

        // cwd is applied inside the command's own turn on the runspace (ExecuteAsync syncCwd);
        // doing it here put a Set-Location on a runspace still running the previous command.

        // Acknowledge the request immediately with the sessionId
        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { sessionId, executionId }, cancellationToken);
        }

        // Execute asynchronously, streaming results as notifications
        _ = Task.Run(async () =>
        {
          try
          {
            try
            {
                await sm.ExecuteAsync(
                    command,
                    output =>
                    {
                        var notification = JsonRpcProtocol.SerializeNotification("ps.output", new
                        {
                            sessionId,
                            executionId,
                            output
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    obj =>
                    {
                        var notification = JsonRpcProtocol.SerializeNotification("ps.object", new
                        {
                            sessionId,
                            executionId,
                            data = obj
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    error =>
                    {
                        var notification = JsonRpcProtocol.SerializeNotification("ps.error", new
                        {
                            sessionId,
                            executionId,
                            error
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    cancellationToken,
                    syncCwd: cwd);

                var complete = JsonRpcProtocol.SerializeNotification("ps.complete", new
                {
                    sessionId,
                    executionId,
                    // Real exit code from the runspace ($LASTEXITCODE via $?), not a hardcoded 0 —
                    // mirrors sm.complete (SmRpcHandler); both run through sm.ExecuteAsync.
                    exitCode = sm.LastExitCode,
                    cwd = sm.Cwd
                });
                await client.WriteLineAsync(complete, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                var complete = JsonRpcProtocol.SerializeNotification("ps.complete", new
                {
                    sessionId,
                    executionId,
                    exitCode = -1,
                    cwd = sm.Cwd
                });
                await client.WriteLineAsync(complete, CancellationToken.None);
            }
            catch (Exception ex)
            {
                var errorNotification = JsonRpcProtocol.SerializeNotification("ps.error", new
                {
                    sessionId,
                    executionId,
                    error = ex.Message
                });
                await client.WriteLineAsync(errorNotification, CancellationToken.None);

                var complete = JsonRpcProtocol.SerializeNotification("ps.complete", new
                {
                    sessionId,
                    executionId,
                    exitCode = 1,
                    cwd = sm.Cwd
                });
                await client.WriteLineAsync(complete, CancellationToken.None);
            }
          }
          catch (Exception fault)
          {
            // The completion writes above can themselves throw (e.g. the client
            // disconnected mid-exec). Without this the work-item would fault unobserved
            // and the client would simply never receive ps.complete. Nothing left to send.
            ServerLog.Log($"ps.execute work-item for {sessionId}/{executionId} faulted after dispatch: {fault.GetType().Name}: {fault.Message}");
          }
        }, cancellationToken);
    }

    private void WireJobEventsIfNeeded(string sessionId, SessionManagerInstance sm, ServerClient client)
    {
        if (!_jobEventsWired.TryAdd(sessionId, 0))
            return;

        JobNotificationWiring.Wire(sessionId, sm, client);
    }

    private async Task HandlePsCancel(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        if (_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            sm.Cancel();
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { cancelled = true }, cancellationToken);
        }
    }

    private async Task HandlePsGetCompletions(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var input = request.GetStringParam("input") ?? "";
        var cursorPosition = GetIntParam(request, "cursorPosition") ?? input.Length;

        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        if (!_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, (object?)null, cancellationToken);
            return;
        }

        try
        {
            var result = sm.GetCompletions(input, cursorPosition, cancellationToken);
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, result, cancellationToken);
        }
        catch (Exception)
        {
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, (object?)null, cancellationToken);
        }
    }

    private async Task HandlePsGetChildren(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var path = request.GetStringParam("path") ?? "";
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { children = Array.Empty<object>() }, cancellationToken);
            return;
        }

        try
        {
            var children = sm.GetChildren(path);
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { children }, cancellationToken);
        }
        catch (Exception)
        {
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id, new { children = Array.Empty<object>() }, cancellationToken);
        }
    }

    private async Task HandlePsResolveCommand(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var command = request.GetStringParam("command") ?? "";
        var recommendPty = false;
        // Set only when the typed command was an alias/wrapper: the command line it expands to.
        // A PTY spawns an executable directly with no shell to expand aliases, so the caller
        // must launch this rather than the token the user typed.
        string? resolvedCommand = null;

        if (!string.IsNullOrEmpty(command))
        {
            var fastResult = CommandAliasResolver.TryResolveWithoutRunspace(command);
            if (fastResult.HasValue)
            {
                recommendPty = fastResult.Value;
            }
            else
            {
                var sessionId = request.GetStringParam("sessionId") ?? client.Id;
                var sm = GetSessionManagerForResolve(sessionId, client.Id);
                // Under the runspace gate: a Get-Command against a runspace mid-command is the
                // concurrency error, surfaced as the NEXT command failing to start.
                CommandAliasResolver.PtyRoutingDecision decision;
                try
                {
                    decision = await Task.Run(() => sm.ResolveCommandForPty(command, cancellationToken), cancellationToken);
                }
                catch (RunspaceBusyException ex)
                {
                    if (!request.IsNotification)
                        await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, cancellationToken);
                    return;
                }
                recommendPty = decision.UsePty;
                resolvedCommand = decision.ExpandedCommand;
            }
        }

        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { recommendPty, resolvedCommand }, cancellationToken);
    }

    private async Task HandlePsResolveEditor(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        // Check $EDITOR environment variable first
        var editorEnv = Environment.GetEnvironmentVariable("EDITOR");
        if (!string.IsNullOrEmpty(editorEnv))
        {
            var parts = editorEnv.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1)
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    editor = parts[0],
                    args = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                }, cancellationToken);
                return;
            }
            await client.WriteResponseAsync(request.Id, new
            {
                editor = editorEnv,
                args = Array.Empty<string>()
            }, cancellationToken);
            return;
        }

        // Check $VISUAL as secondary option
        var visualEnv = Environment.GetEnvironmentVariable("VISUAL");
        if (!string.IsNullOrEmpty(visualEnv))
        {
            var parts = visualEnv.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1)
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    editor = parts[0],
                    args = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                }, cancellationToken);
                return;
            }
            await client.WriteResponseAsync(request.Id, new
            {
                editor = visualEnv,
                args = Array.Empty<string>()
            }, cancellationToken);
            return;
        }

        // Fall back to common terminal editors in order of preference
        (string name, string[] editorArgs)[] fallbackEditors =
        [
            ("nano", []),
            ("vim", []),
            ("vi", []),
            ("nvim", []),
            ("emacs", ["-nw"])
        ];

        foreach (var (name, editorArgs) in fallbackEditors)
        {
            if (FindExecutable(name) is not null)
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    editor = name,
                    args = editorArgs
                }, cancellationToken);
                return;
            }
        }

        await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
            "No editor found: set $EDITOR or install nano/vim/vi/nvim/emacs", cancellationToken);
    }

    private async Task HandlePsGetEnvironment(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            var sessionId = request.GetStringParam("sessionId") ?? client.Id;
            var sm = GetOrCreateSessionManager(sessionId, client.Id);
            var info = sm.GetEnvironmentInfo();

            // Git detection
            string? gitBranch = null;
            string? gitRepo = null;
            try
            {
                var gitDir = FindGitDirectory(info.Cwd);
                if (gitDir != null)
                {
                    var headFile = Path.Combine(gitDir, "HEAD");
                    if (File.Exists(headFile))
                    {
                        var headContent = File.ReadAllText(headFile).Trim();
                        gitBranch = headContent.StartsWith("ref: refs/heads/")
                            ? headContent["ref: refs/heads/".Length..]
                            : headContent[..Math.Min(7, headContent.Length)];
                    }
                    gitRepo = Path.GetFileName(Path.GetDirectoryName(gitDir));
                }
            }
            catch { /* ignore git detection errors */ }

            // Python version detection
            string? pythonVersion = null;
            try
            {
                var pythonPath = FindExecutable("python3") ?? FindExecutable("python");
                if (pythonPath != null)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = pythonPath,
                        Arguments = "--version",
                        RedirectStandardOutput = true,
                        // Redirect stderr too. Unredirected, a child's stderr is inherited and
                        // lands in the daemon's own stderr, which LocalSessionBridge drains into
                        // the app log — that is how Windows' "Python was not found; run without
                        // arguments to install from the Microsoft Store" ended up looking like a
                        // BeagleTerm error on every session start.
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc != null)
                    {
                        var stdout = proc.StandardOutput.ReadToEnd().Trim();
                        proc.StandardError.ReadToEnd();
                        proc.WaitForExit(5000);

                        // Only trust a real answer. The Store alias stub exits non-zero and
                        // prints nothing on stdout; without this the field became "" and the UI
                        // showed an empty Python version.
                        if (proc.HasExited && proc.ExitCode == 0 &&
                            stdout.StartsWith("Python ", StringComparison.OrdinalIgnoreCase))
                        {
                            pythonVersion = stdout["Python ".Length..].Trim();
                        }
                    }
                }
            }
            catch { /* ignore python detection errors */ }

            await client.WriteResponseAsync(request.Id, new
            {
                user = info.User,
                hostname = info.Hostname,
                cwd = info.Cwd,
                home = info.Home,
                platform = info.Platform,
                psVersion = info.PsVersion,
                gitBranch,
                gitRepo,
                pythonVersion
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                ex.Message, cancellationToken);
        }
    }

    private async Task HandlePsGetEnvVars(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            var sessionId = request.GetStringParam("sessionId") ?? client.Id;
            var sm = GetOrCreateSessionManager(sessionId, client.Id);
            var envVars = sm.GetEnvironmentVariables();

            await client.WriteResponseAsync(request.Id, new { variables = envVars }, cancellationToken);
        }
        catch (Exception ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                ex.Message, cancellationToken);
        }
    }

    private async Task HandlePsSetEnvVar(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var name = request.GetStringParam("name");
        var value = request.GetStringParam("value") ?? "";

        if (string.IsNullOrEmpty(name))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'name' parameter", cancellationToken);
            return;
        }

        try
        {
            var sessionId = request.GetStringParam("sessionId") ?? client.Id;
            var sm = GetOrCreateSessionManager(sessionId, client.Id);
            var success = sm.SetEnvironmentVariable(name, value);

            await client.WriteResponseAsync(request.Id, new { success }, cancellationToken);
        }
        catch (Exception ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                ex.Message, cancellationToken);
        }
    }

    private async Task HandlePsDeleteEnvVar(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var name = request.GetStringParam("name");

        if (string.IsNullOrEmpty(name))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'name' parameter", cancellationToken);
            return;
        }

        try
        {
            var sessionId = request.GetStringParam("sessionId") ?? client.Id;
            var sm = GetOrCreateSessionManager(sessionId, client.Id);
            var success = sm.DeleteEnvironmentVariable(name);

            await client.WriteResponseAsync(request.Id, new { success }, cancellationToken);
        }
        catch (Exception ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                ex.Message, cancellationToken);
        }
    }

    private async Task HandlePsGetHistory(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            var entries = PowerShellHost.ReadHistoryFile(maxEntries: 500);
            await client.WriteResponseAsync(request.Id,
                new { entries }, cancellationToken);
        }
        catch (Exception ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                ex.Message, cancellationToken);
        }
    }

    /// <summary>
    /// Handles a client disconnect. Reattachable session managers (those with a
    /// ConnectionUri — the sm.* sessions, keyed in _reattachIndex) are kept ALIVE in a
    /// detached state so the same connection can reattach and recover its CWD/env/history —
    /// the tmux contract (沿 tmux-architecture.md). Non-reattachable ps.* sessions (no
    /// ConnectionUri, no reattach key) are disposed. Abandoned detached SMs are reaped by
    /// SessionServer's sweep so keeping them alive doesn't leak runspaces forever.
    /// </summary>
    internal void CleanupClient(string clientId)
    {
        if (!_clientPsSessions.TryRemove(clientId, out var psSessionIds))
            return;

        lock (psSessionIds)
        {
            foreach (var psSessionId in psSessionIds)
            {
                if (!_sessionManagers.TryGetValue(psSessionId, out var sm))
                    continue;

                // Id-checked, like every sibling detach (ManagedSession.DetachIf,
                // ManagedProcess.DetachIf, AgentSessionEntry.DetachIf, the value-conditional
                // _processOwners remove). A VPN blip gives the GUI a NEW bridge client that
                // sm.connect-reattaches this manager before the host's sshd faults the old
                // socket; the old client's cleanup then arrives last. Unconditional, it stamped
                // DisconnectedAt on a live, attached manager (swept ~10min later) or disposed it
                // outright — and the user's next sm.exec landed in a fresh empty runspace with
                // the wrong cwd, no env and no history.
                if (!sm.IsOwnedBy(clientId))
                    continue;

                if (sm.ConnectionUri is not null || sm.HasLiveWork)
                {
                    // Reattachable: keep alive, detach for later reattach. Stays in
                    // _sessionManagers + _reattachIndex so sm.connect finds it.
                    //
                    // A manager WITHOUT a ConnectionUri is normally disposed here, but not while
                    // it owns live work: a process spawned under it is reachable by id through
                    // process.attach, and an executing command or job is the same
                    // ownership-is-not-lifetime case the sweep guards. Marked detached instead,
                    // it is reaped by SweepAbandonedSessionManagers once that work has ended.
                    sm.MarkDisconnectedIf(clientId);
                }
                else if (_sessionManagers.TryRemove(psSessionId, out var dead))
                {
                    dead.Dispose();
                }
            }
        }
    }

    private static string? FindGitDirectory(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            var gitDir = Path.Combine(current, ".git");
            if (Directory.Exists(gitDir))
                return gitDir;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }
        return null;
    }

    private static string? FindExecutable(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        var isWindows = OperatingSystem.IsWindows();
        var extensions = isWindows ? new[] { ".exe", ".cmd", ".bat" } : new[] { "" };
        var separator = isWindows ? ';' : ':';

        foreach (var dir in pathEnv.Split(separator))
        {
            foreach (var ext in extensions)
            {
                var fullPath = Path.Combine(dir, name + ext);
                if (!File.Exists(fullPath)) continue;

                // Windows App Execution Aliases (%LOCALAPPDATA%\Microsoft\WindowsApps\*.exe) are
                // zero-length reparse points that exist on PATH whether or not the app is
                // installed. File.Exists says yes, running one prints a Store advert to stderr
                // and exits non-zero — so treating it as "found" produces a spawn, log noise,
                // and a bogus result. Skip them; a real interpreter later on PATH still wins.
                if (isWindows)
                {
                    try
                    {
                        var info = new FileInfo(fullPath);
                        if (info.Length == 0 && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                    }
                    catch { /* unreadable candidate — fall through and let the caller try it */ }
                }

                return fullPath;
            }
        }
        return null;
    }
}
