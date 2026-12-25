using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.PowerShell;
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
    private readonly SessionManagerRegistry _registry;

    /// <summary>
    /// Returns session manager metadata for session.list reporting.
    /// </summary>
    internal IEnumerable<(string SessionId, SessionManagerInstance Manager)> GetAllManagers()
    {
        foreach (var (id, sm) in _registry.Managers)
            yield return (id, sm);
    }

    public PsRpcHandler(SessionManagerRegistry registry)
    {
        _registry = registry;

        Register("ps.execute", RpcWork.Plumbing, HandlePsExecute);
        Register("ps.cancel", RpcWork.Plumbing, HandlePsCancel);
        Register("ps.getCompletions", RpcWork.Plumbing, HandlePsGetCompletions);
        Register("ps.getChildren", RpcWork.Plumbing, HandlePsGetChildren);
        Register("ps.resolveCommand", RpcWork.Plumbing, HandlePsResolveCommand);
        Register("ps.resolveLaunch", RpcWork.Plumbing, HandlePsResolveLaunch);
        Register("ps.resolveEditor", RpcWork.Plumbing, HandlePsResolveEditor);
        Register("ps.getEnvironment", RpcWork.Plumbing, HandlePsGetEnvironment);
        Register("ps.getEnvVars", RpcWork.Plumbing, HandlePsGetEnvVars);
        Register("ps.setEnvVar", RpcWork.Plumbing, HandlePsSetEnvVar);
        Register("ps.deleteEnvVar", RpcWork.Plumbing, HandlePsDeleteEnvVar);
        Register("ps.getHistory", RpcWork.Plumbing, HandlePsGetHistory);
    }

    /// <summary>The client's default (unnamed) session manager, built on first use.</summary>
    private SessionManagerInstance GetOrCreateDefaultSessionManager(ServerClient client) =>
        ClientDefaultSessionManager.GetOrCreate(_registry, client);

    /// <summary>
    /// The session manager a session-scoped <c>ps.*</c> request addresses, or null after the
    /// not-found error has been written.
    ///
    /// <para>
    /// A NAMED manager must exist — the rule <c>sm.exec</c> already applies, for the reason it
    /// gives. Every production caller names the id it got from <c>sm.connect</c>
    /// (<c>BridgeSessionContext.WireSessionId</c>), so an unknown name means the daemon restarted
    /// or the manager was closed. Building a runspace under it answered that with a silent
    /// success: the command ran in a fresh, empty session — default cwd, no variables, no history
    /// — and nothing told the GUI to reconnect. Only the unnamed default (the client's own id,
    /// which has no prior meaning to contradict) is created on first use.
    /// </para>
    /// </summary>
    private async Task<SessionManagerInstance?> ResolveSessionManagerAsync(ServerClient client,
        JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var named = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(named))
            return GetOrCreateDefaultSessionManager(client);
        if (_registry.TryGet(named, out var existing))
            return existing;

        await ReplySessionManagerNotFoundAsync(client, request, named, cancellationToken);
        return null;
    }

    /// <summary>
    /// The guard <c>sm.exec</c> / <c>sm.cancel</c> / <c>sm.stop</c> apply, for the <c>ps.*</c>
    /// methods that change a session: another live window's manager is refused (its holder id in
    /// the error data, for an informed <c>force</c>); a DETACHED one has no holder,
    /// unless it is kept for the window after a live upgrade.
    /// </summary>
    private static Task<bool> RefuseIfForeignAsync(ServerClient client, JsonRpcRequest request,
        SessionManagerInstance sm, CancellationToken cancellationToken)
        => OwnershipGuard.RefuseIfForeignAsync(client, request,
            sm.GuardedBy, cancellationToken);

    /// <summary>
    /// Session manager to answer a ROUTING question in. Routing is a Get-Command lookup, so it
    /// is only correct in the runspace the command will execute in.
    /// </summary>
    /// <remarks>
    /// Never creates a fresh session manager the way <see cref="GetOrCreateDefaultSessionManager"/>
    /// does. A brand-new runspace has none of the user's profile aliases or functions loaded,
    /// so it answers "unknown command" for precisely the things this lookup exists to
    /// classify — and "unknown" routes to a PTY that then cannot exec an alias name. When the
    /// requested id is not registered, prefer an existing session manager belonging to this
    /// client (there is normally exactly one) over inventing an empty one.
    /// </remarks>
    private SessionManagerInstance GetSessionManagerForResolve(string sessionId, ServerClient client)
    {
        if (_registry.TryGet(sessionId, out var exact))
            return exact;

        foreach (var candidate in _registry.ClientSessionIds(client.Id))
        {
            if (_registry.TryGet(candidate, out var sm))
            {
                ServerLog.Log($"ps.resolveCommand: session '{sessionId}' not registered; " +
                    $"resolving in this client's session '{candidate}' instead");
                return sm;
            }
        }

        // Nothing exists yet (resolution before the first connect, or a name from a previous
        // daemon). A fresh runspace is the only thing left to ask, and it is correct for that
        // case: there are no user aliases to miss. It is the client's DEFAULT one, never one
        // registered under the requested name — a manager under a stale name makes the next
        // sm.exec / ps.* that names it find "existing" and run in an empty session, which is the
        // silent success ResolveSessionManagerAsync refuses.
        return GetOrCreateDefaultSessionManager(client);
    }

    private async Task HandlePsExecute(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var command = request.GetStringParam("command");
        if (string.IsNullOrEmpty(command))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'command' parameter", cancellationToken);
            return;
        }

        var cwd = request.GetStringParam("cwd");
        // Stamp every ps.* notification with an executionId so output can be attributed to the
        // right command even if a client issues overlapping execs (they serialize, but the
        // ack returns before the prior exec drains). sm.* already carries an executionId.
        var executionId = request.GetStringParam("executionId") ?? Guid.NewGuid().ToString("N");

        SessionManagerInstance sm;
        try
        {
            var resolved = await ResolveSessionManagerAsync(client, request, cancellationToken);
            if (resolved is null) return;
            sm = resolved;
            // Job events (and nothing else here) follow the manager's attached client.
            if (sm.IsOwnedBy(client.Id)) sm.BindNotificationClient(client);
        }
        catch
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                "PowerShell not available on remote host", cancellationToken);
            return;
        }
        var sessionId = sm.Id;

        if (await RefuseIfForeignAsync(client, request, sm, cancellationToken)) return;

        // cwd is applied inside the command's own turn on the runspace (ExecuteAsync syncCwd);
        // doing it here put a Set-Location on a runspace still running the previous command.

        // What ps.cancel {executionId} stops: this command, queued or running, and never the one after it.
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var key = (sessionId, executionId);
        if (!_executions.TryAdd(key, cancel))
        {
            cancel.Dispose();
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "An execution with this 'executionId' is already queued or running", cancellationToken);
            return;
        }

        // As sm.exec: the queued work waits for the acknowledgement, so its first ps.output cannot
        // reach the client before the executionId it belongs to.
        var acked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The manager's ONE command queue, shared with sm.exec. This used to be a bare Task.Run
        // parked on the exec gate: unbounded, unordered, and free to run between another
        // command's pipeline and its completion report.
        var admitted = sm.ExecQueue.Enqueue(async () =>
            {
                try { await RunExecutionAsync(client, sm, sessionId, executionId, command, cwd, acked.Task, cancel.Token); }
                finally { Forget(); }
            },
            ExecQueue.BytesOf(command, cwd));

        void Forget()
        {
            _executions.TryRemove(key, out _);
            cancel.Dispose();
        }

        if (admitted != ExecQueue.EnqueueResult.Accepted)
        {
            Forget();
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                ExecQueue.RefusalMessage(admitted),
                new
                {
                    sessionManagerId = sessionId, limit = ExecQueue.DefaultCapacity,
                    byteLimit = sm.ExecQueue.ByteCapacity
                },
                cancellationToken);
            return;
        }

        try
        {
            // Acknowledge the request immediately with the sessionId
            await client.ReplyAsync(request, new { sessionId, executionId }, cancellationToken);
            acked.TrySetResult(true);
        }
        catch
        {
            // Never reported to the client: the queued item sees `false` and drops itself.
            acked.TrySetResult(false);
            throw;
        }
    }

    /// <summary>
    /// One queued <c>ps.execute</c>, run by its manager's <see cref="ExecQueue"/> drain loop (so
    /// never beside another command for the same manager), streaming results as notifications.
    /// </summary>
    private static async Task RunExecutionAsync(ServerClient client, SessionManagerInstance sm,
        string sessionId, string executionId, string command, string? cwd, Task<bool> ackTask,
        CancellationToken cancellationToken)
    {
          try
          {
            // The ack write failed: nobody knows this executionId, so do not run it.
            if (!await ackTask) return;
            try
            {
                await sm.ExecuteAsync(
                    command,
                    // Redacted as sm.exec's streams are (SPEC §7.1): this is the bridge's command path.
                    output =>
                    {
                        var notification = JsonRpcProtocol.SerializeNotification("ps.output", new
                        {
                            sessionId,
                            executionId,
                            output = Secrets.SecretText.Redact(output)
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    obj =>
                    {
                        var notification = JsonRpcProtocol.SerializeNotification("ps.object", new
                        {
                            sessionId,
                            executionId,
                            data = Secrets.SecretText.Redact(obj)
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    error =>
                    {
                        var notification = JsonRpcProtocol.SerializeNotification("ps.error", new
                        {
                            sessionId,
                            executionId,
                            error = Secrets.SecretText.Redact(error)
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    cancellationToken,
                    syncCwd: cwd,
                    executionId: executionId);

                // Read before this work item returns, i.e. before the queue starts the next
                // command: anything read later can belong to whatever ran next.
                // Real exit code from the runspace ($LASTEXITCODE via $?), not a hardcoded 0 —
                // mirrors sm.complete (SmRpcHandler); both run through sm.ExecuteAsync.
                var exitCode = sm.LastExitCode;
                var completedCwd = sm.Cwd;

                var complete = JsonRpcProtocol.SerializeNotification("ps.complete", new
                {
                    sessionId,
                    executionId,
                    exitCode,
                    cwd = completedCwd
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
                    cancelled = true,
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
                    error = DescribeExecFault("ps.execute", ex)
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
    }

    /// <summary>
    /// The text a client is told when a command's execution throws, for <c>ps.execute</c> and
    /// <c>sm.exec</c> alike (security rule 3).
    ///
    /// <para>
    /// Two different things arrive here and must not be treated alike. A PowerShell
    /// <see cref="System.Management.Automation.RuntimeException"/> — a <c>throw</c>, a parse error,
    /// an <c>-ErrorAction Stop</c> — is the USER'S command failing, and its message is their own
    /// content: it is what a terminal shows, and hiding it would make every failing script read
    /// "Internal error". Anything else (a disposed runspace, a stopping manager, a .NET fault in the
    /// daemon's own plumbing) is an internal fault whose message can carry host paths and type
    /// names; it is logged and replaced. The two allowlisted daemon messages are fixed text.
    /// </para>
    /// </summary>
    internal const string RemoteLinkLost =
        "The connection to the remote computer failed while the command ran. BeagleTerm is reconnecting; run it again once the session is back.";

    internal static string DescribeExecFault(string context, Exception ex)
    {
        switch (ex)
        {
            case System.Management.Automation.Remoting.PSRemotingTransportException:
            case System.Management.Automation.Remoting.PSRemotingDataStructureException:
                // A remoting TRANSPORT fault is a RuntimeException too, but it is the link failing,
                // not the user's command: its text is the SDK's (server, user, WinRM internals).
                ServerLog.Log($"{context}: remoting transport fault: {ex.GetType().Name}: {ex.Message}");
                return RemoteLinkLost;
            case System.Management.Automation.RuntimeException refused:
                return Policy.PowerShellBlock.WithExplanation(ex.Message, refused.ErrorRecord);
            case RunspaceBusyException:
                return RunspaceBusyException.UserMessage;
            case BeagleTerm.PowerShell.Remoting.PsRemoteException:
                // Composed from fixed text and the config's own names, never an SDK message.
                return ex.Message;
            case CwdSyncException:
                return ex.Message;
            case RunspaceHost.RunspaceHostLostException:
                // Fixed text composed by the daemon (HostedRunspace): the host's exit, never its output.
                return ex.Message;
            case InvalidOperationException when ex.Message == SessionManagerInstance.StoppingMessage:
                return SessionManagerInstance.StoppingMessage;
            case InvalidOperationException when ex.Message == SessionManagerInstance.RunspaceAbandonedMessage:
                return SessionManagerInstance.RunspaceAbandonedMessage;
        }
        RpcErrorScrub.LogFault(context, ex);
        return RpcErrorScrub.PublicInternalError;
    }

    /// <summary>
    /// The outcome of a command that threw, in the shared vocabulary (<see cref="RunOutcome"/>), the same split
    /// <see cref="DescribeExecFault"/> makes: the user's own PowerShell error is the command's verdict
    /// (<c>failed-verdict</c>, a finding, never a red terminal); a lost link, a busy or abandoned runspace, a cwd that
    /// would not sync or an internal fault is the machinery's (<c>infra-failed</c>, which alerts).
    /// </summary>
    internal static RunOutcome ExecFaultOutcome(Exception ex) => ex switch
    {
        System.Management.Automation.Remoting.PSRemotingTransportException
            or System.Management.Automation.Remoting.PSRemotingDataStructureException
            or BeagleTerm.PowerShell.Remoting.PsRemoteException => new(RunOutcome.InfraFailed, "transport"),
        RunspaceHost.RunspaceHostLostException => new(RunOutcome.InfraFailed, "lost"),
        System.Management.Automation.RuntimeException => new(RunOutcome.FailedVerdict, "error"),
        RunspaceBusyException => new(RunOutcome.InfraFailed, "session-busy"),
        CwdSyncException => new(RunOutcome.InfraFailed, "sync"),
        InvalidOperationException when ex.Message == SessionManagerInstance.StoppingMessage => new(RunOutcome.Cancelled, "session-stopping", RunOutcome.BySystem),
        InvalidOperationException when ex.Message == SessionManagerInstance.RunspaceAbandonedMessage => new(RunOutcome.InfraFailed, "runspace-abandoned"),
        _ => new(RunOutcome.InfraFailed, "internal"),
    };

    /// <summary>
    /// Replies to a request whose handler faulted: "busy" is the one allowlisted runspace state;
    /// everything else is logged and answered with the opaque internal error.
    /// </summary>
    private static Task WriteFaultAsync(ServerClient client, JsonRpcRequest request, string context,
        Exception ex, CancellationToken cancellationToken)
        => ex is RunspaceBusyException
            ? client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                RunspaceBusyException.UserMessage, cancellationToken)
            : RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, context, ex, cancellationToken);

    /// <summary>
    /// Test seam: invoked (with the method name) at the top of each ps.* read/write handler's
    /// try, so the error-disclosure sentinel tests can drive its catch without a runspace.
    /// </summary>
    internal Action<string>? FaultHookForTest { get; set; }

    /// <summary>The queued and running <c>ps.execute</c> commands, by session manager and execution id.</summary>
    private readonly ConcurrentDictionary<(string SessionId, string ExecutionId), CancellationTokenSource> _executions = new();

    private async Task HandlePsCancel(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        if (_registry.TryGet(sessionId, out var sm))
        {
            // Cancelling ends someone's running command, so it is guarded as sm.cancel is.
            if (await RefuseIfForeignAsync(client, request, sm, cancellationToken)) return;

            // Named: that command or nothing. A cancel can arrive after the command it was meant for has
            // ended, and stopping "whatever runs now" then ended the next one, reported as a plain -1.
            if (request.GetStringParam("executionId") is { Length: > 0 } executionId)
            {
                var found = _executions.TryGetValue((sm.Id, executionId), out var cancel);
                if (found)
                {
                    try { await cancel!.CancelAsync(); }
                    catch (ObjectDisposedException) { found = false; /* it ended between the lookup and here */ }
                }
                await client.ReplyAsync(request, new { cancelled = found, executionId }, cancellationToken);
                return;
            }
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
        if (!_registry.TryGet(sessionId, out var sm))
        {
            await client.ReplyAsync(request, (object?)null, cancellationToken);
            return;
        }

        try
        {
            var result = sm.GetCompletions(input, cursorPosition, cancellationToken);
            await client.ReplyAsync(request, result, cancellationToken);
        }
        catch (Exception)
        {
            await client.ReplyAsync(request, (object?)null, cancellationToken);
        }
    }

    private async Task HandlePsGetChildren(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var path = request.GetStringParam("path") ?? "";
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_registry.TryGet(sessionId, out var sm))
        {
            await client.ReplyAsync(request, new { children = Array.Empty<object>() }, cancellationToken);
            return;
        }

        try
        {
            var children = sm.GetChildren(path);
            await client.ReplyAsync(request, new { children }, cancellationToken);
        }
        catch (Exception)
        {
            await client.ReplyAsync(request, new { children = Array.Empty<object>() }, cancellationToken);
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
                var sm = GetSessionManagerForResolve(sessionId, client);
                // Under the runspace gate: a Get-Command against a runspace mid-command is the
                // concurrency error, surfaced as the NEXT command failing to start.
                CommandAliasResolver.PtyRoutingDecision decision;
                try
                {
                    decision = await Task.Run(() => sm.ResolveCommandForPty(command, cancellationToken), cancellationToken);
                }
                catch (RunspaceBusyException)
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                        RunspaceBusyException.UserMessage, cancellationToken);
                    return;
                }
                recommendPty = decision.UsePty;
                resolvedCommand = decision.ExpandedCommand;
            }
        }

        await client.ReplyAsync(request, new { recommendPty, resolvedCommand }, cancellationToken);
    }

    /// <summary>
    /// <c>ps.resolveLaunch {sessionId, command, cwd?}</c> → <c>{argv}</c>: what a terminal started
    /// from <c>command</c> in that session runs — the one place a typed line becomes an argv (see
    /// <see cref="CommandAliasResolver.ResolveLaunch"/>). <c>argv</c> is null when the line needs a
    /// shell. <c>cwd</c> is where the program will start, which is what a glob matches against; it
    /// is a location, validated as process.spawn validates it.
    /// </summary>
    private async Task HandlePsResolveLaunch(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var command = request.GetStringParam("command") ?? "";
        string? cwd = null;
        if (request.GetStringParam("cwd") is { Length: > 0 } requestedCwd)
        {
            if (!Path.IsPathRooted(requestedCwd) || !Directory.Exists(requestedCwd))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "cwd must be an existing absolute directory", new { reason = "bad-cwd" }, cancellationToken);
                return;
            }
            cwd = requestedCwd;
        }

        IReadOnlyList<string>? argv = null;
        if (command.Trim().Length > 0)
        {
            var sm = GetSessionManagerForResolve(request.GetStringParam("sessionId") ?? client.Id, client);
            argv = await Task.Run(() => sm.ResolveLaunch(command, cwd, cancellationToken), cancellationToken);
        }
        await client.ReplyAsync(request, new { argv }, cancellationToken);
    }

    private async Task HandlePsResolveEditor(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        // The session's environment when the request names one: `$env:EDITOR = 'code -w'` typed in
        // that session is what it means by "my editor". Without one, the daemon's.
        var sm = request.GetStringParam("sessionId") is { Length: > 0 } named
            && _registry.TryGet(named, out var found) ? found : null;
        Func<string, string?> getEnv = sm is null ? Environment.GetEnvironmentVariable : sm.GetEnvironmentValue;

        // Check $EDITOR environment variable first
        var editorEnv = getEnv("EDITOR");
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
        var visualEnv = getEnv("VISUAL");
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
            if (FindExecutable(name, getEnv("PATH")) is not null)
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
            FaultHookForTest?.Invoke("ps.getEnvironment");
            var sm = await ResolveSessionManagerAsync(client, request, cancellationToken);
            if (sm is null) return;
            // Read before the folder: a command that completes meanwhile takes a later number, so its report wins.
            var repoSeq = sm.RepoSeq;
            var info = sm.GetEnvironmentInfo();

            // Git detection
            string? gitBranch = null;
            string? gitRepo = null;
            try
            {
                if (RepoIdentityResolver.Locate(info.Cwd) is (var root, { } gitDir))
                {
                    var headFile = Path.Combine(gitDir, "HEAD");
                    if (File.Exists(headFile))
                    {
                        var headContent = File.ReadAllText(headFile).Trim();
                        gitBranch = headContent.StartsWith("ref: refs/heads/")
                            ? headContent["ref: refs/heads/".Length..]
                            : headContent[..Math.Min(7, headContent.Length)];
                    }
                    gitRepo = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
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
                        WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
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
                // The session's command sequence this describes, as sm.complete carries it.
                repoSeq,
                pythonVersion
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            // A runspace construction failure names host paths and module names.
            await WriteFaultAsync(client, request, "ps.getEnvironment", ex, cancellationToken);
        }
    }

    private async Task HandlePsGetEnvVars(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            FaultHookForTest?.Invoke("ps.getEnvVars");
            var sm = await ResolveSessionManagerAsync(client, request, cancellationToken);
            if (sm is null) return;
            var envVars = sm.GetEnvironmentVariables();

            await client.WriteResponseAsync(request.Id, new { variables = envVars }, cancellationToken);
        }
        catch (Exception ex)
        {
            await WriteFaultAsync(client, request, "ps.getEnvVars", ex, cancellationToken);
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
            FaultHookForTest?.Invoke("ps.setEnvVar");
            var sm = await ResolveSessionManagerAsync(client, request, cancellationToken);
            if (sm is null) return;
            if (await RefuseIfForeignAsync(client, request, sm, cancellationToken)) return;
            var success = sm.SetEnvironmentVariable(name, value);

            await client.WriteResponseAsync(request.Id, new { success }, cancellationToken);
        }
        catch (Exception ex)
        {
            await WriteFaultAsync(client, request, "ps.setEnvVar", ex, cancellationToken);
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
            FaultHookForTest?.Invoke("ps.deleteEnvVar");
            var sm = await ResolveSessionManagerAsync(client, request, cancellationToken);
            if (sm is null) return;
            if (await RefuseIfForeignAsync(client, request, sm, cancellationToken)) return;
            var success = sm.DeleteEnvironmentVariable(name);

            await client.WriteResponseAsync(request.Id, new { success }, cancellationToken);
        }
        catch (Exception ex)
        {
            await WriteFaultAsync(client, request, "ps.deleteEnvVar", ex, cancellationToken);
        }
    }

    private async Task HandlePsGetHistory(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            FaultHookForTest?.Invoke("ps.getHistory");
            var entries = PowerShellHost.ReadHistoryFile(maxEntries: 500);
            await client.WriteResponseAsync(request.Id,
                new { entries }, cancellationToken);
        }
        catch (Exception ex)
        {
            // An IO fault on the history file names its absolute path.
            await WriteFaultAsync(client, request, "ps.getHistory", ex, cancellationToken);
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
        if (_registry.TakeClientSessions(clientId) is not { } psSessionIds)
            return;

        foreach (var psSessionId in psSessionIds)
        {
            if (!_registry.TryGet(psSessionId, out var sm))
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
                // Reattachable: keep alive, detach for later reattach. Stays registered
                // and indexed so sm.connect finds it.
                //
                // A manager WITHOUT a ConnectionUri is normally disposed here, but not while
                // it owns live work: a process spawned under it is reachable by id through
                // process.attach, and an executing command or job is the same
                // ownership-is-not-lifetime case the sweep guards. Marked detached instead,
                // it is reaped by SweepAbandonedSessionManagers once that work has ended.
                sm.MarkDisconnectedIf(clientId);
            }
            else if (_registry.TryRemove(sm))
            {
                sm.Dispose();
            }
        }
    }

    private static string? FindExecutable(string name, string? pathEnv = null)
    {
        pathEnv ??= Environment.GetEnvironmentVariable("PATH");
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
