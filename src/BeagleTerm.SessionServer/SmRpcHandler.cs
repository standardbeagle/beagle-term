using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles sm.* RPC methods: connect, reconcile, exec, cancel, getHistory, listProcesses.
/// sm.connect creates or reattaches a session manager by connectionUri.
/// sm.reconcile returns alive/exited/lost process lists after reconnect.
/// sm.exec wraps PowerShell execution and appends results to the console
/// process history as HistoryEntry records.
/// </summary>
internal sealed class SmRpcHandler : RpcHandlerBase
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers;
    private readonly ConcurrentDictionary<string, HashSet<string>> _clientPsSessions;
    // Reattach index: maps a namespaced reattach key to a live session-manager id.
    // Keys are prefixed by kind ("key:" for a client-supplied sessionKey, "uri:" for a
    // connectionUri) so a client cannot pass sessionKey="ssh://host" and collide with a
    // URI-keyed slot. The prefix is applied at EVERY read/write of this dictionary.
    private readonly ConcurrentDictionary<string, string> _reattachIndex;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runningExecutions = new();
    // Per-session exec gate. sm.exec serializes on the session's runspace anyway (via
    // SessionManagerInstance._execGate), but that gate is internal and gives no signal about
    // WHICH executionId currently owns the pipeline. This gate makes that observable: the
    // execution holding it is the one running on the runspace, recorded in
    // _runningExecutionBySession so sm.cancel can distinguish "stop the running pipeline"
    // from "drop a still-queued execution".
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionExecGates = new();
    // sessionId -> the executionId currently holding its session's exec gate (running on the runspace).
    private readonly ConcurrentDictionary<string, string> _runningExecutionBySession = new();
    private readonly ConcurrentDictionary<string, byte> _jobEventsWired = new();
    // Per-index-key sm.connect gate: makes check-build-publish atomic for one reattach key so
    // two clients racing the same key produce ONE session manager (the second reattaches the
    // first's) instead of two runspaces and a permanently orphaned loser. Entries are never
    // removed: an index key is a desktop's identity for the daemon's life, the value is a
    // SemaphoreSlim(1,1), and the count is bounded by the number of desktops ever connected.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectGates = new();

    // Where console timelines and pipes streams outlive this daemon. Null: memory-only.
    private readonly TranscriptStore? _transcripts;

    public SmRpcHandler(
        ConcurrentDictionary<string, SessionManagerInstance> sessionManagers,
        ConcurrentDictionary<string, HashSet<string>> clientPsSessions,
        ConcurrentDictionary<string, string> reattachIndex,
        TranscriptStore? transcripts = null)
    {
        _sessionManagers = sessionManagers;
        _clientPsSessions = clientPsSessions;
        _reattachIndex = reattachIndex;
        _transcripts = transcripts;

        Register("sm.connect", HandleSmConnect);
        Register("sm.reconcile", HandleSmReconcile);
        Register("sm.exec", HandleSmExec);
        Register("sm.cancel", HandleSmCancel);
        Register("sm.getHistory", HandleSmGetHistory);
        Register("sm.listProcesses", HandleSmListProcesses);
        Register("sm.get-env", HandleSmGetEnv);
        Register("sm.disconnect", HandleSmDisconnect);
        Register("sm.getCompletions", HandleSmGetCompletions);
        Register("sm.getChildren", HandleSmGetChildren);
    }

    private async Task HandleSmConnect(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var connectionKindStr = request.GetStringParam("connectionKind");
        if (string.IsNullOrEmpty(connectionKindStr))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'connectionKind' parameter", cancellationToken);
            return;
        }

        if (!Enum.TryParse<ConnectionKind>(connectionKindStr, ignoreCase: true, out var connectionKind))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Invalid connectionKind '{connectionKindStr}'. Valid values: local, ssh, wsl, docker",
                cancellationToken);
            return;
        }

        var connectionUri = request.GetStringParam("connectionUri");

        // For non-local connections, connectionUri is required
        if (connectionKind != ConnectionKind.Local && string.IsNullOrEmpty(connectionUri))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"connectionUri is required for {connectionKind} connections", cancellationToken);
            return;
        }

        // Validate connectionUri format if provided
        if (!string.IsNullOrEmpty(connectionUri) && !IsValidConnectionUri(connectionUri))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Invalid connectionUri format: '{connectionUri}'", cancellationToken);
            return;
        }

        // For local connections, synthesize a canonical URI
        connectionUri ??= "local://localhost";

        // The reattach index key. When the client supplies a sessionKey (each
        // local desktop generates a unique one), sessions key on that so every
        // desktop gets its OWN runspace — cwd, variables, and history are isolated.
        // Without a sessionKey we fall back to connectionUri (remote reattach by
        // host: connecting to the same ssh://host reuses its session).
        var sessionKey = request.GetStringParam("sessionKey");
        // Namespace the key by kind so a client-supplied sessionKey can never collide with a
        // connectionUri slot (e.g. sessionKey="ssh://host" hijacking a URI-keyed session).
        var indexKey = !string.IsNullOrEmpty(sessionKey)
            ? "key:" + sessionKey
            : "uri:" + connectionUri;

        // Serialise check-build-publish per index key. The lookup and the
        // `_reattachIndex[indexKey] = sessionId` publish are separated by the slowest operation
        // in the process — `new SessionManagerInstance(...)`, ~2s warm and ~6.5s cold. Two
        // bridges racing for one key (two windows on the shared `default` instance, or an old
        // bridge whose sm.connect is still in flight when its replacement connects) both missed
        // the index, both built a runspace, and last-writer-wins on the index left the loser in
        // _sessionManagers holding a runspace behind a stale IndexKey that no sweep would ever
        // match — while the two windows held DIFFERENT sessionManagerIds for one desktop, with
        // divergent cwd, env and history. The same-client case was already safe (an id-less
        // sm.connect keys to sm:<default>, so one client's connects serialise); this covers the
        // two-client case, which is the one that actually happens.
        var gate = _connectGates.GetOrAdd(indexKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await ConnectUnderKeyAsync(client, request, indexKey, connectionKind, connectionUri,
                cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The check-build-publish half of <c>sm.connect</c>, run under this index key's gate. Split
    /// out only so the gate can wrap it without re-indenting the body.
    /// </summary>
    private async Task ConnectUnderKeyAsync(ServerClient client, JsonRpcRequest request,
        string indexKey, ConnectionKind connectionKind, string connectionUri,
        CancellationToken cancellationToken)
    {
        // Check for an existing session manager by index key (reattach case)
        if (_reattachIndex.TryGetValue(indexKey, out var existingId) &&
            _sessionManagers.TryGetValue(existingId, out var existing))
        {
            // Hand the manager over from whoever held it. Dropping it from the PREVIOUS owner's
            // set is not bookkeeping tidiness: that set is what CleanupClient walks when the old
            // socket finally faults, and a manager left in it is a manager the old client's late
            // cleanup still tries to detach or dispose. The id check in CleanupClient makes that
            // harmless; removing it here stops the stale sets accumulating at all.
            var previousOwner = existing.ClientId;
            existing.Reattach(client.Id);
            if (!string.Equals(previousOwner, client.Id, StringComparison.Ordinal)
                && _clientPsSessions.TryGetValue(previousOwner, out var previousSessions))
            {
                lock (previousSessions) { previousSessions.Remove(existingId); }
            }

            var sessions = _clientPsSessions.GetOrAdd(client.Id, _ => new HashSet<string>());
            lock (sessions) { sessions.Add(existingId); }

            var envInfo = existing.GetEnvironmentInfo();
            await client.WriteResponseAsync(request.Id, new
            {
                sessionManagerId = existing.Id,
                cwd = existing.Cwd,
                env = new { user = envInfo.User, hostname = envInfo.Hostname, home = envInfo.Home, platform = envInfo.Platform },
                shell = envInfo.PsVersion,
                reattached = true,
                daemonInstanceId = SessionServer.InstanceId
            }, cancellationToken);
            return;
        }

        // Create new session manager
        var sessionId = Guid.NewGuid().ToString("N");
        var requestedCwd = request.GetStringParam("requestedCwd");
        // Default .psbashrc content the GUI resolved for a machine lacking its own (may be null).
        var defaultPsBashRc = request.GetStringParam("defaultPsBashRc");
        string? warning = null;

        SessionManagerInstance sm;
        try
        {
            sm = new SessionManagerInstance(sessionId, client.Id, connectionKind, connectionUri, defaultPsBashRc);
        }
        catch (Exception ex)
        {
            // A runspace construction failure carries host paths and module names; log it, and
            // answer with the allowlisted opaque error (security rule 3).
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex,
                cancellationToken);
            return;
        }

        // Apply requested CWD if provided
        if (!string.IsNullOrEmpty(requestedCwd))
        {
            if (Directory.Exists(requestedCwd))
            {
                sm.SyncCwdFromClient(requestedCwd);
            }
            else
            {
                warning = $"Requested directory '{requestedCwd}' does not exist; using '{sm.Cwd}'";
            }
        }

        sm.IndexKey = indexKey;

        // The timeline is keyed on the INDEX key, which is what a reconnecting GUI presents, so
        // a session rebuilt after a daemon restart is seeded from the one the old daemon kept.
        // Under the connect gate for this key, so two clients racing the same key cannot both
        // seed (the loser reattaches the winner's manager and never reaches here).
        if (_transcripts is { } transcripts)
        {
            try
            {
                await sm.Console.BindPersistenceAsync(transcripts, indexKey, new TranscriptHeader
                {
                    Command = connectionKind.ToString(),
                    Cwd = sm.Cwd,
                    DaemonInstanceId = SessionServer.InstanceId,
                }, cancellationToken);
                sm.Transcripts = transcripts;
            }
            catch (Exception ex)
            {
                // Persistence is an add-on to a session that already works; never fail the connect.
                ServerLog.Log($"Console transcript binding failed for {indexKey}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (!_sessionManagers.TryAdd(sessionId, sm))
        {
            sm.Dispose();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                "Failed to register session manager", cancellationToken);
            return;
        }

        _reattachIndex[indexKey] = sessionId;

        var clientSessions = _clientPsSessions.GetOrAdd(client.Id, _ => new HashSet<string>());
        lock (clientSessions) { clientSessions.Add(sessionId); }

        var info = sm.GetEnvironmentInfo();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionManagerId = sessionId,
            cwd = sm.Cwd,
            env = new { user = info.User, hostname = info.Hostname, home = info.Home, platform = info.Platform },
            shell = info.PsVersion,
            warning,
            reattached = false,
            recoveredHistory = sm.Console.Recovery is not null,
            daemonInstanceId = SessionServer.InstanceId
        }, cancellationToken);
    }

    private async Task HandleSmReconcile(ServerClient client, JsonRpcRequest request,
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
            // `known: false`, not three empty arrays. Empty arrays are indistinguishable from
            // "this manager exists and is running nothing", which is the one answer a restoring
            // client must never confuse with "the manager is gone": the first means idle, the
            // second means every process recorded against it is a casualty to be reported, not
            // forgotten. daemonInstanceId says WHICH daemon is answering, so the client can tell
            // a restart from a close.
            await client.WriteResponseAsync(request.Id, new
            {
                known = false,
                daemonInstanceId = SessionServer.InstanceId,
                alive = Array.Empty<object>(),
                exited = Array.Empty<object>(),
                lost = Array.Empty<object>()
            }, cancellationToken);
            return;
        }

        var (alive, exited) = sm.Reconcile();

        await client.WriteResponseAsync(request.Id, new
        {
            known = true,
            daemonInstanceId = SessionServer.InstanceId,
            alive = alive.Select(p => new
            {
                id = p.Id,
                kind = p.Kind.ToString().ToLowerInvariant(),
                name = p.Name,
                state = p.State.ToString().ToLowerInvariant()
            }).ToArray(),
            exited = exited.Select(p => new
            {
                id = p.Id,
                kind = p.Kind.ToString().ToLowerInvariant(),
                name = p.Name,
                exitCode = p.ExitCode
            }).ToArray(),
            lost = Array.Empty<object>()
        }, cancellationToken);
    }

    /// <summary>
    /// Validates connectionUri format. Accepts local://, ssh://, wsl://, docker:// schemes.
    /// </summary>
    private static bool IsValidConnectionUri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return false;

        var validSchemes = new[] { "local://", "ssh://", "wsl://", "docker://" };
        return validSchemes.Any(s => uri.StartsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    private SessionManagerInstance GetOrCreateSessionManager(string sessionId, string clientId)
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

        sm.Dispose();
        return _sessionManagers.TryGetValue(sessionId, out var winner)
            ? winner
            : throw new ObjectDisposedException("Client disconnected during session manager initialization");
    }

    private async Task HandleSmExec(ServerClient client, JsonRpcRequest request,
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

        // A NAMED session manager must exist. Auto-creating one under a client-supplied id is a
        // silent success in the worst place: a GUI that survived a daemon restart (or lost its
        // manager to a late disconnect cleanup) still holds the previous instance's
        // sessionManagerId, and every other sm.* method answers "not found" for it —
        // sm.getHistory, sm.listProcesses, sm.get-env all do. Only sm.exec built a fresh
        // runspace: default cwd, empty history, no IndexKey (so never in _reattachIndex, disposed
        // on the next disconnect). The user's command ran, looked fine, and executed in the wrong
        // directory with none of their session state. The unnamed default path below keeps its
        // auto-create — that id is the client's own and has no prior meaning to contradict.
        var namedSessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(namedSessionId) && !_sessionManagers.ContainsKey(namedSessionId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Session manager not found",
                    // The instance id lets the caller tell "the daemon restarted, reconnect" from
                    // "that manager was closed" without a second, non-atomic health round trip.
                    new { sessionManagerId = namedSessionId, daemonInstanceId = SessionServer.InstanceId },
                    cancellationToken);
            return;
        }

        var sessionId = namedSessionId ?? client.Id;
        var cwd = request.GetStringParam("cwd");
        var bashModeParam = request.GetParam("bashMode");
        var bashMode = bashModeParam?.ValueKind != JsonValueKind.False;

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

        // cwd is applied INSIDE the command's turn on the runspace (ExecuteAsync syncCwd), not
        // here: here is before the exec gate, and a second command typed while the first runs
        // would put its Set-Location on a busy runspace.

        var executionId = Guid.NewGuid().ToString("N");
        var execCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runningExecutions.TryAdd(executionId, execCts);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id,
                new { sessionId, executionId }, cancellationToken);
        }

        _ = Task.Run(async () =>
        {
          try
          {
            var console = sm.Console;
            try
            {
                var effectiveCommand = bashMode
                    ? sm.TranspileBash(command) ?? command
                    : command;

                // Serialize per session and record the running executionId. A queued execution
                // waits here; if sm.cancel cancels its CTS meanwhile, WaitAsync throws and the
                // execution no-ops without ever touching the runspace (falls to the
                // OperationCanceledException handler below). Only the gate holder is recorded in
                // _runningExecutionBySession, so sm.cancel stops the pipeline for the running one
                // and merely drops a queued one.
                var execGate = _sessionExecGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
                await execGate.WaitAsync(execCts.Token);
                _runningExecutionBySession[sessionId] = executionId;
                try
                {
                // The boundary the transcript is rebuilt from: without this the history is a
                // flat stream of output nobody can attribute to a command. Recorded as TYPED
                // (the original), not as transpiled — the transcript shows what the user did.
                console.AppendCommand(command, executionId);

                await sm.ExecuteAsync(
                    effectiveCommand,
                    output =>
                    {
                        console.AppendOutput(output, executionId);
                        var notification = JsonRpcProtocol.SerializeNotification("sm.output", new
                        {
                            sessionId,
                            executionId,
                            output
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    obj =>
                    {
                        console.AppendObject(obj, executionId);
                        var notification = JsonRpcProtocol.SerializeNotification("sm.object", new
                        {
                            sessionId,
                            executionId,
                            data = obj
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    error =>
                    {
                        console.AppendError(error, executionId);
                        var notification = JsonRpcProtocol.SerializeNotification("sm.error", new
                        {
                            sessionId,
                            executionId,
                            error
                        });
                        _ = client.WriteLineAsync(notification, CancellationToken.None);
                    },
                    execCts.Token,
                    syncCwd: cwd);

                console.AppendComplete(sm.LastExitCode, executionId);
                }
                finally
                {
                    _runningExecutionBySession.TryRemove(
                        new KeyValuePair<string, string>(sessionId, executionId));
                    execGate.Release();
                }

                var complete = JsonRpcProtocol.SerializeNotification("sm.complete", new
                {
                    sessionId,
                    executionId,
                    // Real exit code from the runspace ($LASTEXITCODE via $?), not a hardcoded 0:
                    // a native command that fails nonzero without throwing (e.g. `git push`) must
                    // report its actual code, while a successful cmdlet still reports 0.
                    exitCode = sm.LastExitCode,
                    cwd = sm.Cwd
                });
                await client.WriteLineAsync(complete, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // Recorded unconditionally: if the execution was cancelled while still QUEUED,
                // no Command entry exists and this Complete is an orphan a transcript rebuild
                // simply ignores; if it was cancelled mid-run, this is the honest end marker.
                console.AppendComplete(-1, executionId);
                var complete = JsonRpcProtocol.SerializeNotification("sm.complete", new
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
                console.AppendError(ex.Message, executionId);
                console.AppendComplete(1, executionId);
                var errorNotification = JsonRpcProtocol.SerializeNotification("sm.error", new
                {
                    sessionId,
                    executionId,
                    error = ex.Message
                });
                await client.WriteLineAsync(errorNotification, CancellationToken.None);

                var complete = JsonRpcProtocol.SerializeNotification("sm.complete", new
                {
                    sessionId,
                    executionId,
                    exitCode = 1,
                    cwd = sm.Cwd
                });
                await client.WriteLineAsync(complete, CancellationToken.None);
            }
            finally
            {
                _runningExecutions.TryRemove(executionId, out _);
                execCts.Dispose();
            }
          }
          catch (Exception fault)
          {
            // Completion writes can throw if the client disconnected mid-exec; log instead
            // of letting the work-item fault unobserved (client just won't get sm.complete).
            ServerLog.Log($"sm.exec work-item for {sessionId}/{executionId} faulted after dispatch: {fault.GetType().Name}: {fault.Message}");
          }
        }, cancellationToken);
    }

    private async Task HandleSmCancel(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        var executionId = request.GetStringParam("executionId");

        if (!string.IsNullOrEmpty(executionId))
        {
            // Targeted cancel: cancel exactly this execution's CTS. If it is the one currently
            // running the runspace pipeline, also stop the pipeline; if it is still queued, the
            // CTS cancel alone makes it no-op when dequeued -- we must NOT call sm.Cancel(), which
            // would stop the DIFFERENT execution actually running on the shared runspace.
            if (_runningExecutions.TryGetValue(executionId, out var cts))
                await cts.CancelAsync();

            if (_runningExecutionBySession.TryGetValue(sessionId, out var runningId)
                && runningId == executionId
                && _sessionManagers.TryGetValue(sessionId, out var sm))
            {
                sm.Cancel();
            }
        }
        else if (_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            // Untargeted cancel (no executionId): stop whatever is currently running.
            sm.Cancel();
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { cancelled = true }, cancellationToken);
        }
    }

    private async Task HandleSmGetHistory(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        var history = sm.Console.GetHistory();
        var entries = history.Select(e => new
        {
            id = e.Id,
            seq = e.Seq,
            timestamp = e.Timestamp.ToString("O"),
            kind = e.Kind.ToString().ToLowerInvariant(),
            data = e.Data,
            executionId = e.ExecutionId
        }).ToArray();

        // `recovered` names the cut: entries up to throughSeq came from a transcript a previous
        // daemon wrote, everything after happened here. The client draws the line; without it a
        // recovered command and one run a minute ago are indistinguishable.
        var recovery = sm.Console.Recovery;
        await client.WriteResponseAsync(request.Id, new
        {
            entries,
            recovered = recovery is null ? null : new
            {
                previousDaemonInstanceId = recovery.PreviousDaemonInstanceId,
                lastActivity = recovery.LastActivity.ToString("O"),
                at = recovery.RecoveredAt.ToString("O"),
                throughSeq = recovery.ThroughSeq,
                entries = recovery.Entries,
            }
        }, cancellationToken);
    }

    private async Task HandleSmGetEnv(ServerClient client, JsonRpcRequest request,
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

        var info = sm.GetEnvironmentInfo();
        var config = sm.ShellConfig;

        await client.WriteResponseAsync(request.Id, new
        {
            user = info.User,
            hostname = info.Hostname,
            home = info.Home,
            platform = info.Platform,
            loginShell = config.LoginShell,
            shellVersion = config.ShellVersion,
            psVersion = info.PsVersion,
            locale = config.Locale,
            profileSourced = config.ProfileSourced,
            cwd = info.Cwd
        }, cancellationToken);
    }

    private async Task HandleSmListProcesses(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        var processes = new List<object>();

        // Console process is always present
        var console = sm.Console.Model;
        processes.Add(new
        {
            id = console.Id,
            kind = console.Kind.ToString().ToLowerInvariant(),
            state = console.State.ToString().ToLowerInvariant(),
            name = console.Name
        });

        // PTY processes
        foreach (var managed in sm.GetAllProcesses())
        {
            processes.Add(new
            {
                id = managed.Model.Id,
                kind = managed.Model.Kind.ToString().ToLowerInvariant(),
                state = managed.Model.State.ToString().ToLowerInvariant(),
                name = managed.Model.Name
            });
        }

        // See ProcessRpcHandler.HandleProcessList: the instance id rides on the LIST so a client
        // can tell "this session exited" from "the daemon that owned it restarted" without a
        // second, non-atomic health round trip.
        await client.WriteResponseAsync(request.Id,
            new { processes, daemonInstanceId = SessionServer.InstanceId }, cancellationToken);
    }

    private async Task HandleSmDisconnect(ServerClient client, JsonRpcRequest request,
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

        if (!_sessionManagers.TryRemove(sessionManagerId, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session manager '{sessionManagerId}' not found", cancellationToken);
            return;
        }

        // Remove from the reattach index. IndexKey is the namespaced key set at connect;
        // fall back to a "uri:"-prefixed ConnectionUri so it matches the namespaced write.
        var indexKey = sm.IndexKey ?? (sm.ConnectionUri is { } uri ? "uri:" + uri : null);
        if (indexKey is not null)
            // Value-conditional remove: only drop the index entry if it still points at
            // THIS sm. A concurrent connect with the same indexKey may have already
            // rebound index[indexKey] to a new live sm between the TryRemove above and
            // here; an unconditional remove would silently orphan that new sm.
            _reattachIndex.TryRemove(new KeyValuePair<string, string>(indexKey, sessionManagerId));

        // Remove from client sessions
        if (_clientPsSessions.TryGetValue(client.Id, out var sessions))
        {
            lock (sessions) { sessions.Remove(sessionManagerId); }
        }

        sm.Dispose();

        // sm.disconnect is the user ending the session (closing the process, shutting the desktop
        // down), never a transport loss — the abandonment sweep disposes without coming here. So
        // this is the one place the timeline is deleted rather than kept for recovery.
        if (indexKey is not null)
            _transcripts?.Delete(ConsoleProcess.TranscriptKind, indexKey);

        _jobEventsWired.TryRemove(sessionManagerId, out _);

        await client.WriteResponseAsync(request.Id, new { disconnected = true }, cancellationToken);
    }

    private async Task HandleSmGetCompletions(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId") ?? client.Id;
        var input = request.GetStringParam("input") ?? "";
        var cursorPosition = GetIntParam(request, "cursorPosition") ?? input.Length;

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            await client.WriteResponseAsync(request.Id, new { result = (object?)null },
                cancellationToken);
            return;
        }

        // Run completions on a thread pool thread to avoid blocking the RPC handler
        var result = await Task.Run(() =>
        {
            try
            {
                return sm.GetCompletions(input, cursorPosition, cancellationToken);
            }
            catch
            {
                return null;
            }
        }, cancellationToken);

        await client.WriteResponseAsync(request.Id, new { result }, cancellationToken);
    }

    private async Task HandleSmGetChildren(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId") ?? client.Id;
        var path = request.GetStringParam("path");

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'path' parameter", cancellationToken);
            return;
        }

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            await client.WriteResponseAsync(request.Id,
                new { children = Array.Empty<object>() }, cancellationToken);
            return;
        }

        object children;
        try
        {
            children = await Task.Run(() => sm.GetChildren(path), cancellationToken);
        }
        catch (RunspaceBusyException ex)
        {
            // "Busy", not the runspace's own concurrency error: the file tree shows this as a
            // retryable state rather than a broken session.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, cancellationToken);
            return;
        }

        await client.WriteResponseAsync(request.Id, new { children }, cancellationToken);
    }

    private void WireJobEventsIfNeeded(string sessionId, SessionManagerInstance sm, ServerClient client)
    {
        if (!_jobEventsWired.TryAdd(sessionId, 0))
            return;

        JobNotificationWiring.Wire(sessionId, sm, client);
    }

}
