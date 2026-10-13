using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles sm.* RPC methods: connect, reconcile, exec, cancel, getHistory, listProcesses.
/// sm.connect creates or reattaches by sessionKey, or by connectionUri for keyless callers.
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
    // Every accepted execution (queued or running), bound to the manager it was submitted to so a
    // targeted sm.cancel can be checked against the manager the caller names.
    private sealed record ExecutionRecord(string SessionId, CancellationTokenSource Cts);
    private readonly ConcurrentDictionary<string, ExecutionRecord> _runningExecutions = new();
    // The command queue is the manager's own (SessionManagerInstance.ExecQueue): bounded and FIFO,
    // and shared with ps.execute, which drives the same runspace. sm.exec serializes on the
    // session's runspace anyway (via SessionManagerInstance._execGate), but that gate is internal,
    // unordered, and gives no signal about WHICH executionId currently owns the pipeline. The
    // queue's single drain loop makes that observable: the execution it is running is recorded in
    // _runningExecutionBySession so sm.cancel can distinguish "stop the running pipeline" from
    // "drop a still-queued execution".
    // sessionId -> the executionId the queue is currently running on the runspace.
    private readonly ConcurrentDictionary<string, string> _runningExecutionBySession = new();
    // Per-index-key sm.connect gate: makes check-build-publish atomic for one reattach key so
    // two clients racing the same key produce ONE session manager (the second reattaches the
    // first's) instead of two runspaces and a permanently orphaned loser. An entry is retired by
    // ForgetSessionState once its manager is gone and nothing else is indexed under the key;
    // HandleSmConnect re-checks the gate it acquired is still current, so retirement cannot let
    // two connects for one key run side by side.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectGates = new();
    // Manager id -> the index key it was published under, so ForgetSessionState (which is given
    // only the id, possibly after the manager has left _sessionManagers) can find its gate.
    private readonly ConcurrentDictionary<string, string> _connectKeyByManager = new();
    // Managers whose Dispose threw during a stop. Kept for the log line on the retry; a retry
    // is ATTEMPTED, never refused — this used to make every later stop throw forever.
    private readonly ConcurrentDictionary<string, byte> _failedStops = new();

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
        Register("sm.clearHistory", HandleSmClearHistory);
        Register("sm.listProcesses", HandleSmListProcesses);
        Register("sm.get-env", HandleSmGetEnv);
        Register("sm.disconnect", HandleSmDisconnect);
        Register("sm.stop", HandleSmStop);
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

        // The GUI supplies the persisted process id as sessionKey on local AND remote bridges.
        // Only keyless callers use connectionUri; shutdown must never guess a URI-keyed slot
        // when a process-keyed slot is missing, because another desktop could own that slot.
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
        // A gate can be retired (ForgetSessionState) between GetOrAdd and acquiring it. Holding a
        // retired gate would let this connect run beside one that took the replacement — the
        // two-runspaces race the gate exists to prevent — so re-check it is still current.
        SemaphoreSlim gate;
        while (true)
        {
            gate = _connectGates.GetOrAdd(indexKey, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            if (_connectGates.TryGetValue(indexKey, out var current) && ReferenceEquals(current, gate))
                break;
            gate.Release();
        }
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
            if (existing.IsStopping)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Session manager is stopping; retry shutdown", cancellationToken);
                return;
            }
            // Hand the manager over from whoever held it. Dropping it from the PREVIOUS owner's
            // set is not bookkeeping tidiness: that set is what CleanupClient walks when the old
            // socket finally faults, and a manager left in it is a manager the old client's late
            // cleanup still tries to detach or dispose. The id check in CleanupClient makes that
            // harmless; removing it here stops the stale sets accumulating at all.
            var previousOwner = existing.ClientId;
            existing.Reattach(client.Id);
            existing.BindNotificationClient(client);
            if (!string.Equals(previousOwner, client.Id, StringComparison.Ordinal)
                && _clientPsSessions.TryGetValue(previousOwner, out var previousSessions))
            {
                lock (previousSessions) { previousSessions.Remove(existingId); }
            }

            var sessions = _clientPsSessions.GetOrAdd(client.Id, _ => new HashSet<string>());
            lock (sessions) { sessions.Add(existingId); }
            ReleaseIfClientIsGone(client, existing);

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
            sm.BindNotificationClient(client);
        }
        catch (Exception ex)
        {
            // A runspace construction failure carries host paths and module names; log it, and
            // answer with the allowlisted opaque error (security rule 3).
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex,
                cancellationToken);
            return;
        }

        // Apply requested CWD if provided. A throw here (e.g. RunspaceBusyException from a
        // session whose first command is already running) must dispose the manager — it is
        // not in _sessionManagers yet, so nothing else would ever reach it.
        if (!string.IsNullOrEmpty(requestedCwd))
        {
            if (Directory.Exists(requestedCwd))
            {
                try
                {
                    sm.SyncCwdFromClient(requestedCwd);
                }
                catch (Exception ex)
                {
                    try { sm.Dispose(); } catch { /* best effort beside the real failure */ }
                    await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex,
                        cancellationToken);
                    return;
                }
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
                Exception failure = ex;
                try { sm.Dispose(); }
                catch (Exception cleanupError) { failure = new AggregateException(ex, cleanupError); }
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", failure,
                    cancellationToken);
                return;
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
        _connectKeyByManager[sessionId] = indexKey;

        var clientSessions = _clientPsSessions.GetOrAdd(client.Id, _ => new HashSet<string>());
        lock (clientSessions) { clientSessions.Add(sessionId); }
        ReleaseIfClientIsGone(client, sm);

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

    /// <summary>
    /// Releases a manager that <paramref name="client"/> was just given, when that client's
    /// disconnect cleanup has already begun.
    ///
    /// <para>
    /// Building a session manager takes seconds, and a handler is never cancelled by its client
    /// going away, so an <c>sm.connect</c> can finish after the connection it answers is gone. The
    /// cleanup that detaches a client's managers had by then already walked that client's set:
    /// the late manager was registered as attached to a client that no longer exists, nothing
    /// would ever stamp <c>DisconnectedAt</c> on it, and the abandonment sweep — which only looks
    /// at detached managers — kept its runspace for the daemon's lifetime unless the same key
    /// happened to reconnect.
    /// </para>
    /// <para>
    /// It is left exactly as an on-time cleanup leaves it: detached, indexed, reattachable by the
    /// next connect under its key, and sweepable if none comes. Never disposed — the reconnecting
    /// GUI is the likeliest next caller. Called AFTER the manager is in the client's set: cleanup
    /// raises its flag before it reads that set, so whichever of the two runs second sees the
    /// other's write and the manager is released by at least one of them.
    /// </para>
    /// </summary>
    private void ReleaseIfClientIsGone(ServerClient client, SessionManagerInstance sm)
    {
        if (!client.DisconnectCleanupStarted) return;

        if (sm.MarkDisconnectedIf(client.Id))
            ServerLog.Log($"sm.connect finished after its client disconnected; " +
                $"left session manager {sm.Id[..Math.Min(8, sm.Id.Length)]} detached for reattach");

        // The set this client's cleanup would have consumed. Drop the id, and the set with it
        // once empty, so a dead client does not keep an entry for the daemon's lifetime.
        if (_clientPsSessions.TryGetValue(client.Id, out var sessions))
        {
            lock (sessions)
            {
                sessions.Remove(sm.Id);
                if (sessions.Count == 0)
                    _clientPsSessions.TryRemove(
                        new KeyValuePair<string, HashSet<string>>(client.Id, sessions));
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> while holding the connect gate of <paramref name="indexKey"/>,
    /// so it cannot interleave with an <c>sm.connect</c> reattaching the manager published under
    /// that key. Returns false without running it when the gate is held — a connect or a stop for
    /// the key is in flight. For the abandonment sweep, which must not judge a manager detached
    /// and then dispose it after a reconnect has claimed it. A key with no gate has no connect to
    /// race (the gate is published before the manager is), so the action simply runs.
    /// </summary>
    internal bool TryUnderConnectGate(string? indexKey, Action action)
    {
        SemaphoreSlim? gate = null;
        if (indexKey is not null) _connectGates.TryGetValue(indexKey, out gate);
        if (gate is not null && !gate.Wait(0)) return false;
        try
        {
            action();
            return true;
        }
        finally
        {
            gate?.Release();
        }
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
            if (sm.IsOwnedBy(client.Id)) sm.BindNotificationClient(client);
        }
        catch
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "PowerShell not available on remote host", cancellationToken);
            return;
        }

        // Same guard sm.stop / sm.disconnect apply: another live window's runspace is not ours to
        // run commands on (its holder id travels in the error data, for an informed `force`). A
        // DETACHED manager has no holder and stays usable by anyone, as it is for stop.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request,
            sm.DisconnectedAt is null ? sm.ClientId : null, cancellationToken)) return;

        // cwd is applied INSIDE the command's turn on the runspace (ExecuteAsync syncCwd), not
        // here: here is before the exec gate, and a second command typed while the first runs
        // would put its Set-Location on a busy runspace.

        var executionId = Guid.NewGuid().ToString("N");
        // A connection owns the request, not the running command. sm.cancel or manager disposal
        // ends execution; losing this bridge must leave it available to the next bridge.
        var execCts = new CancellationTokenSource();
        _runningExecutions.TryAdd(executionId, new ExecutionRecord(sessionId, execCts));

        // The queued work waits for the acknowledgement so its first sm.output can never reach the
        // client before the executionId it belongs to. Result: whether the ack went out.
        var acked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Admission is decided HERE, before the ack, so a full queue is an error the client sees
        // rather than a command silently dropped. Enqueue order is request order: the dispatcher
        // runs one sm.exec per manager at a time (DispatchOrdering), and Enqueue happens inside it.
        // The queue belongs to the manager, so it is never retired under a caller and a recycled
        // id (the client-default id is reused) gets its new manager's own queue.
        var admitted = sm.ExecQueue.Enqueue(() => RunExecutionAsync(
            sm, sessionId, executionId, command, cwd, bashMode, execCts, acked.Task),
            // Charged until the command has finished, not merely until it is acknowledged: the
            // dispatcher's allowance for this request ends at the ack below.
            ExecQueue.BytesOf(command, cwd));

        if (admitted != ExecQueue.EnqueueResult.Accepted)
        {
            _runningExecutions.TryRemove(executionId, out _);
            execCts.Dispose();
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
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
            if (!request.IsNotification)
                await client.WriteResponseAsync(request.Id,
                    new { sessionId, executionId }, cancellationToken);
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
    /// One queued execution, run by its manager's <see cref="ExecQueue"/> drain loop (so never
    /// beside another execution for the same manager). Owns its own completion reporting.
    /// </summary>
    private async Task RunExecutionAsync(SessionManagerInstance sm, string sessionId, string executionId,
        string command, string? cwd, bool bashMode, CancellationTokenSource execCts, Task<bool> ackTask)
    {
          try
          {
            if (!await ackTask)
            {
                // The ack write failed: nobody knows this executionId, so do not run it.
                _runningExecutions.TryRemove(executionId, out _);
                execCts.Dispose();
                return;
            }
            var console = sm.Console;
            try
            {
                var effectiveCommand = bashMode
                    ? sm.TranspileBash(command) ?? command
                    : command;

                // A queued execution whose sm.cancel arrived while it waited no-ops here without
                // ever touching the runspace (falls to the OperationCanceledException handler
                // below). Only the running execution is recorded in _runningExecutionBySession, so
                // sm.cancel stops the pipeline for the running one and merely drops a queued one.
                execCts.Token.ThrowIfCancellationRequested();
                _runningExecutionBySession[sessionId] = executionId;
                // Captured while this execution still owns the runspace: anything read after the
                // turn ends can belong to whatever ran next. Declared out here so the completion
                // notification below reports THIS command's values.
                int exitCode;
                string completedCwd;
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
                        _ = sm.SendNotificationAsync(notification);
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
                        _ = sm.SendNotificationAsync(notification);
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
                        _ = sm.SendNotificationAsync(notification);
                    },
                    execCts.Token,
                    syncCwd: cwd);

                // Real exit code from the runspace ($LASTEXITCODE via $?), not a hardcoded 0:
                // a native command that fails nonzero without throwing (e.g. `git push`) must
                // report its actual code, while a successful cmdlet still reports 0.
                exitCode = sm.LastExitCode;
                completedCwd = sm.Cwd;
                console.AppendComplete(exitCode, executionId);
                }
                finally
                {
                    _runningExecutionBySession.TryRemove(
                        new KeyValuePair<string, string>(sessionId, executionId));
                }

                var complete = JsonRpcProtocol.SerializeNotification("sm.complete", new
                {
                    sessionId,
                    executionId,
                    exitCode,
                    cwd = completedCwd
                });
                await sm.SendNotificationAsync(complete);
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
                await sm.SendNotificationAsync(complete);
            }
            catch (Exception ex)
            {
                // The user's own PowerShell error passes through; an internal fault is logged and
                // replaced (security rule 3). The transcript gets the same text as the wire: it is
                // replayed to clients by sm.getHistory.
                var error = PsRpcHandler.DescribeExecFault("sm.exec", ex);
                console.AppendError(error, executionId);
                console.AppendComplete(1, executionId);
                var errorNotification = JsonRpcProtocol.SerializeNotification("sm.error", new
                {
                    sessionId,
                    executionId,
                    error
                });
                await sm.SendNotificationAsync(errorNotification);

                var complete = JsonRpcProtocol.SerializeNotification("sm.complete", new
                {
                    sessionId,
                    executionId,
                    exitCode = 1,
                    cwd = sm.Cwd
                });
                await sm.SendNotificationAsync(complete);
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
    }

    private async Task HandleSmCancel(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        var executionId = request.GetStringParam("executionId");

        // Cancelling is destructive to someone's work, so it is guarded as sm.stop is: another
        // live window's manager is refused. Checked against the manager the caller NAMES (or its
        // own default), whichever form of cancel follows.
        _sessionManagers.TryGetValue(sessionId, out var target);
        if (target is not null && await OwnershipGuard.RefuseIfForeignAsync(client, request,
            target.DisconnectedAt is null ? target.ClientId : null, cancellationToken)) return;

        if (!string.IsNullOrEmpty(executionId))
        {
            // Targeted cancel: cancel exactly this execution's CTS. If it is the one currently
            // running the runspace pipeline, also stop the pipeline; if it is still queued, the
            // CTS cancel alone makes it no-op when dequeued -- we must NOT call sm.Cancel(), which
            // would stop the DIFFERENT execution actually running on the shared runspace.
            // An execution belongs to ONE manager: an id submitted to another manager is not
            // found here, so a caller cannot cancel it by naming a manager it may act on.
            if (_runningExecutions.TryGetValue(executionId, out var record)
                && string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
            {
                try { await record.Cts.CancelAsync(); }
                catch (ObjectDisposedException) { /* finished between lookup and cancel */ }

                if (target is not null
                    && _runningExecutionBySession.TryGetValue(sessionId, out var runningId)
                    && runningId == executionId)
                {
                    target.Cancel();
                }
            }
        }
        else if (target is not null)
        {
            // Untargeted cancel (no executionId): stop whatever is currently running.
            target.Cancel();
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

    /// <summary>
    /// <c>sm.clearHistory { sessionId }</c> — the server half of the terminal's "clear". The view
    /// is rebuilt from this timeline on every reload (<c>sm.getHistory</c>), so a clear that only
    /// emptied the view came back whole. Drops completed executions and every entry outside one;
    /// keeps a running execution's entries. Answers <c>{ throughSeq, cleared }</c>.
    ///
    /// <para>
    /// Ordering: an <c>sm.*</c> request naming a session rides that session's chain
    /// (<c>DispatchOrdering.KeyFor</c>), so a clear is ordered against the execs and history reads
    /// submitted around it. Ownership: the rule <c>sm.exec</c> applies — it mutates the session.
    /// </para>
    /// </summary>
    private async Task HandleSmClearHistory(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_sessionManagers.TryGetValue(sessionId, out var sm))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Session manager not found",
                    new { sessionManagerId = sessionId, daemonInstanceId = SessionServer.InstanceId },
                    cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(client, request,
            sm.DisconnectedAt is null ? sm.ClientId : null, cancellationToken)) return;

        long throughSeq;
        int cleared;
        try
        {
            // An execution is in _runningExecutions from before its Command entry until after
            // its Complete, queued ones included — exactly "must still restore as running".
            (throughSeq, cleared) = await sm.Console.ClearHistoryAsync(
                executionId => _runningExecutions.TryGetValue(executionId, out var record)
                    && string.Equals(record.SessionId, sessionId, StringComparison.Ordinal),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The transcript store refused the rewrite (nothing was cleared) or failed it on disk
            // (cleared here, not durably). Either way the caller is told, and may retry.
            RpcErrorScrub.LogFault("sm.clearHistory", ex);
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "The history could not be cleared durably; try again", cancellationToken);
            return;
        }

        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { throughSeq, cleared }, cancellationToken);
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

    /// <summary>
    /// Stop-only addressing for saved layouts and live GUI bindings. Missing is idempotent;
    /// unlike sm.connect this never constructs a runspace or executes startup configuration.
    /// </summary>
    private async Task HandleSmStop(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var key = request.GetStringParam("sessionKey");
        var id = request.GetStringParam("sessionManagerId");
        var processId = request.GetStringParam("processId");
        var selectors = new[] { key, id, processId };
        if (selectors.Count(s => s is not null) != 1 || selectors.Any(s => s is { Length: 0 or > 512 }))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Specify exactly one sessionKey, sessionManagerId, or processId", ct);
            return;
        }

        if (processId is not null)
        {
            var process = _sessionManagers.Values.Select(sm => sm.GetProcess(processId)).FirstOrDefault(p => p is not null);
            if (process is not null)
            {
                if (await OwnershipGuard.RefuseIfForeignAsync(client, request, process.AttachedClientId, ct)) return;
                await process.StopAsync(ct);
                await process.DeleteTranscriptAsync(ct);
            }
            else if (_transcripts is { } store)
                await store.DeleteAsync(ManagedProcess.TranscriptKind, processId, ct);
            await client.WriteResponseAsync(request.Id, new { stopped = true, found = process is not null }, ct);
            return;
        }

        var indexKey = key is not null ? "key:" + key
            : _sessionManagers.TryGetValue(id!, out var named) ? named.IndexKey : null;
        // Share the connect lock across clients: a stop cannot miss a manager still being built
        // under the same persisted key. An explicit missing id does not need a key lock.
        // Connect publishes its gate before its manager. No gate means no connect has begun at
        // this instant; do not retain a new dictionary entry for every arbitrary missing id.
        SemaphoreSlim? gate = null;
        if (indexKey is not null) _connectGates.TryGetValue(indexKey, out gate);
        if (gate is not null) await gate.WaitAsync(ct);
        string? stoppedId = null;
        try
        {
            if (key is not null) _reattachIndex.TryGetValue(indexKey!, out id);
            SessionManagerInstance? sm = null;
            if (id is not null) _sessionManagers.TryGetValue(id, out sm);
            var found = sm is not null;
            var legacyKey = sm?.IndexKey;
            if (request.GetParam("legacyOnly") is { ValueKind: JsonValueKind.True } && sm is not null
                && (legacyKey is null || !legacyKey.StartsWith("uri:", StringComparison.Ordinal)
                    || !_reattachIndex.TryGetValue(legacyKey, out var currentLegacyId) || currentLegacyId != id))
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "The live binding is not a current legacy session", ct);
                return;
            }
            if (sm is not null)
            {
                if (await OwnershipGuard.RefuseIfForeignAsync(client, request,
                    sm.DisconnectedAt is null ? sm.ClientId : null, ct)) return;
                await StopAndForgetAsync(sm, indexKey, ct, releaseConnectGate: () =>
                {
                    gate?.Release();
                    gate = null;
                });
                stoppedId = sm.Id;
            }
            else if (key is not null && _transcripts is { } store)
                await store.DeleteAsync(ConsoleProcess.TranscriptKind, indexKey!, ct);
            // A layout with no live GUI id cannot attribute an old URI-keyed manager. Report
            // that ambiguity without stopping it or pretending the missing process key owns it.
            var keylessSessionsPresent = key is not null && !found && _sessionManagers.Values.Any(manager =>
                manager.IndexKey?.StartsWith("uri:", StringComparison.Ordinal) == true);
            await client.WriteResponseAsync(request.Id, new { stopped = true, found, keylessSessionsPresent }, ct);
        }
        finally
        {
            gate?.Release();
            // After the release: forgetting retires the connect gate, which needs it free.
            if (stoppedId is not null) ForgetSessionState(stoppedId);
        }
    }

    private async Task StopAndForgetAsync(SessionManagerInstance sm, string? indexKey, CancellationToken ct,
        Action? releaseConnectGate = null)
    {
        if (_failedStops.ContainsKey(sm.Id))
            ServerLog.Log($"sm stop: retrying a stop whose dispose failed earlier: {sm.Id[..Math.Min(8, sm.Id.Length)]}");
        // Start the stop so admission closes (_stopping) synchronously, then let the caller drop
        // the key's connect gate. A pipeline that ignores cancellation waits out the bounded
        // exec-gate timeout; holding the gate across that would refuse connects for the key.
        var stopTask = sm.StopAsync(ct);
        releaseConnectGate?.Invoke();
        await stopTask;
        // Stopped-but-delete-pending stays indexed and rejects new work. A rejected OR failed
        // delete (awaited, so a locked file is an error and not a log line) therefore leaves the
        // manager indexed for a retry, instead of forgetting it while its files stay on disk.
        await sm.DeleteProcessTranscriptsAsync(ct);
        if (indexKey is not null && _transcripts is { } store)
            await store.DeleteAsync(ConsoleProcess.TranscriptKind, indexKey, ct);
        // A failed Dispose leaves the manager indexed (so the caller can retry) and is recorded;
        // the retry runs this whole path again. Dispose is idempotent past its first entry, so a
        // retry after a partial dispose completes the forget rather than failing forever.
        try { sm.Dispose(); }
        catch
        {
            _failedStops.TryAdd(sm.Id, 0);
            throw;
        }
        _failedStops.TryRemove(sm.Id, out _);
        _sessionManagers.TryRemove(new KeyValuePair<string, SessionManagerInstance>(sm.Id, sm));
        if (indexKey is not null) _reattachIndex.TryRemove(new KeyValuePair<string, string>(indexKey, sm.Id));
        foreach (var sessions in _clientPsSessions.Values)
            lock (sessions) sessions.Remove(sm.Id);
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

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session manager '{sessionManagerId}' not found", cancellationToken);
            return;
        }

        var indexKey = sm.IndexKey ?? (sm.ConnectionUri is { } uri ? "uri:" + uri : null);
        SemaphoreSlim? gate = null;
        if (indexKey is not null) _connectGates.TryGetValue(indexKey, out gate);
        if (gate is not null) await gate.WaitAsync(cancellationToken);
        var stopped = false;
        try
        {
            if (_sessionManagers.TryGetValue(sessionManagerId, out var current) && ReferenceEquals(current, sm))
            {
                // Destructive exactly as sm.stop is, so guarded exactly as sm.stop is: a manager
                // another live window holds is refused (its holder id in the error data, for an
                // informed `force`); a DETACHED one has no holder and stays stoppable by anyone.
                // Checked under the connect gate so a reattach cannot slip in between.
                if (await OwnershipGuard.RefuseIfForeignAsync(client, request,
                    sm.DisconnectedAt is null ? sm.ClientId : null, cancellationToken)) return;
                await StopAndForgetAsync(sm, indexKey, cancellationToken, releaseConnectGate: () =>
                {
                    gate?.Release();
                    gate = null;
                });
                stopped = true;
            }
            await client.WriteResponseAsync(request.Id, new { disconnected = true }, cancellationToken);
        }
        finally
        {
            gate?.Release();
            if (stopped) ForgetSessionState(sessionManagerId);
        }
    }

    /// <summary>
    /// Drops the per-manager bookkeeping this handler keeps outside the manager itself — the
    /// failed-stop record, and the connect gate of the key it was published under once nothing
    /// is indexed there any more. Each of these only grew: a daemon that lived for weeks kept one
    /// of each for every manager it had ever built. (The command queue and the job-event wiring
    /// used to be kept here too; both now live on the manager and go with it.)
    ///
    /// <para>
    /// Called on the success paths of <c>sm.disconnect</c> / <c>sm.stop</c>, and by the server's
    /// abandonment sweep after it disposes a manager. Idempotent, and safe for an unknown id.
    /// </para>
    /// <para>
    /// Semaphores are dropped, not disposed. A <see cref="SemaphoreSlim"/> whose
    /// <c>AvailableWaitHandle</c> was never touched owns nothing unmanaged, and a late waiter
    /// can still hold a reference (an sm.connect that took the gate before the stop): disposing
    /// under it would turn that wait into an <see cref="ObjectDisposedException"/> instead of a
    /// normal release.
    /// </para>
    /// </summary>
    public void ForgetSessionState(string sessionManagerId)
    {
        if (string.IsNullOrEmpty(sessionManagerId)) return;

        _failedStops.TryRemove(sessionManagerId, out _);

        if (!_connectKeyByManager.TryRemove(sessionManagerId, out var indexKey)) return;
        // Another manager now published under the same key (a reconnect after this one was
        // replaced) still needs the gate.
        if (_reattachIndex.ContainsKey(indexKey)) return;
        if (!_connectGates.TryGetValue(indexKey, out var gate)) return;
        // Retire it only while nobody holds it. A connect that already took a reference and
        // acquires it after this point sees it is no longer current and retries (HandleSmConnect).
        if (!gate.Wait(0)) return;
        try
        {
            if (!_reattachIndex.ContainsKey(indexKey))
                _connectGates.TryRemove(new KeyValuePair<string, SemaphoreSlim>(indexKey, gate));
        }
        finally { gate.Release(); }
    }

    /// <summary>Test seam: sizes of the per-manager maps ForgetSessionState prunes.</summary>
    internal (int ConnectGates, int FailedStops) StateCountsForTest
        => (_connectGates.Count, _failedStops.Count);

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
        catch (RunspaceBusyException)
        {
            // "Busy", not the runspace's own concurrency error: the file tree shows this as a
            // retryable state rather than a broken session.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                RunspaceBusyException.UserMessage, cancellationToken);
            return;
        }

        await client.WriteResponseAsync(request.Id, new { children }, cancellationToken);
    }

}
