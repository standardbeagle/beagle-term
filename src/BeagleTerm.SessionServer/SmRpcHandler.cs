using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Xray;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles sm.* RPC methods: connect, reconcile, exec, cancel, getHistory, listProcesses.
/// sm.connect creates or reattaches by sessionKey, or by connectionUri for keyless callers.
/// sm.reconcile returns alive/exited/lost process lists after reconnect.
/// sm.exec wraps PowerShell execution and appends results to the console
/// process history as HistoryEntry records.
/// </summary>
internal sealed partial class SmRpcHandler : RpcHandlerBase
{
    // Who exists, which key names whom, who holds what, and the per-key lock — see the registry.
    private readonly SessionManagerRegistry _registry;
    // Every accepted execution (queued or running) — see SmExecutionRecord.
    private readonly ConcurrentDictionary<string, SmExecutionRecord> _runningExecutions = new();
    // The command queue is the manager's own (SessionManagerInstance.ExecQueue): bounded and FIFO,
    // and shared with ps.execute, which drives the same runspace. sm.exec serializes on the
    // session's runspace anyway (via SessionManagerInstance._execGate), but that gate is internal,
    // unordered, and gives no signal about WHICH executionId currently owns the pipeline. The
    // queue's single drain loop makes that observable: the execution it is running is recorded in
    // _runningExecutionBySession so sm.cancel can distinguish "stop the running pipeline" from
    // "drop a still-queued execution".
    // sessionId -> the executionId the queue is currently running on the runspace.
    private readonly ConcurrentDictionary<string, string> _runningExecutionBySession = new();
    // Managers whose Dispose threw during a stop. Kept for the log line on the retry; a retry
    // is ATTEMPTED, never refused — this used to make every later stop throw forever.
    private readonly ConcurrentDictionary<string, byte> _failedStops = new();

    // One cold host build at a time, on a thread of its own (see ConnectUnderKeyAsync).
    internal SessionBuildQueue Builds { get; } = new(PowerShellWarmup.MaxWait);

    /// <summary>
    /// The daemon's ready-built host, adopted by the next connect that matches it. Null (every
    /// in-process test server, or <c>BEAGLE_SPARE_HOST=off</c>): every connect builds its own.
    /// Set once by <see cref="SessionServer.EnableSpareHosts"/>, before the server accepts.
    /// </summary>
    internal SpareHostPool<SpareHost>? SpareHosts { get; set; }

    /// <summary>
    /// Repository identities by directory (B1): read from files, 60s TTL, re-read after a
    /// <c>git</c> command. Settable so a test can hand it a fake clock or resolver.
    /// </summary>
    internal RepoIdentityCache Repos { get; set; } = new();

    /// <summary>
    /// Where a directory is, by the terminals' rule (<see cref="ProcessRpcHandler.PlaceOfCwd"/>): a PowerShell tab's
    /// runspace location (<c>Set-Location</c>) named as a project · branch, else a folder. Rides on <c>sm.complete</c>
    /// and every connect reply as <c>place</c>, so the tab's own row shows where it works. Null until wired.
    /// </summary>
    internal Func<string?, TerminalPlace>? PlaceOfCwd { get; set; }

    /// <summary>The wire <c>place</c> for <paramref name="cwd"/>, or null when unwired or unreadable. Never throws.</summary>
    private object? PlaceWire(string? cwd)
    {
        if (PlaceOfCwd is not { } placeOf) return null;
        try { return TerminalPlaceFacts.Wire(placeOf(cwd)); }
        catch (Exception ex)
        {
            ServerLog.Log($"shell place read failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// How long a batched row may wait for company (<see cref="ObjectRowBatch"/>'s <c>maxDelay</c>). Null: its
    /// <see cref="ObjectRowBatch.MaxDelay"/>. A test that counts frames sets <see cref="Timeout.InfiniteTimeSpan"/>, so
    /// the count is the size cap's and the ordering flushes', not how many 16 ms ticks the machine took to make the rows.
    /// </summary>
    internal TimeSpan? RowBatchDelay { get; set; }

    // Where console timelines and pipes streams outlive this daemon. Null: memory-only.
    private readonly TranscriptStore? _transcripts;

    /// <summary>What ran when a daemon went without a word, or with the computer (<see cref="Shutdown.RestartRecord"/>).</summary>
    internal Shutdown.RestartRecord? RestartRecord { get; set; }

    /// <summary>What the daemon before this one cut off (<see cref="Shutdown.ShutdownLedger"/>); null answers no <c>continuable</c>.</summary>
    internal Shutdown.ShutdownLedger? Ledger { get; set; }

    /// <summary>As <see cref="ProcessRpcHandler.LeftRunning"/>: terminals that run and are not held yet.</summary>
    internal Func<LeftTerminals>? LeftRunning { get; set; }
    internal Func<CancellationToken, Task>? RetryLeft { get; set; }

    /// <summary><c>stillRunning</c> on a list or a reconcile: absent when there is none, so a missing process means what it did.</summary>
    private object? StillRunningWire() => LeftRunning?.Invoke() is { } left ? StillRunningWire(left) : null;

    private static object? StillRunningWire(LeftTerminals left) => left.Any
        ? new { ids = left.StillRunning, unnamed = left.Unnamed, remoteIds = left.Remote, unnamedRemote = left.UnnamedRemote } : null;

    /// <summary>
    /// How long a detached user-owned shell is kept, and which ones a limit disposed. The sweep
    /// (in <see cref="SessionServer"/>) applies it; <c>sm.connect</c> reports what it recorded.
    /// </summary>
    internal DetachedShellRetention ShellRetention { get; } = new();

    // The daemon's client registry, to ask whether a manager's holder is still a live holder
    // (ServerClient.IsLiveHolder). Null (some tests): every attached holder counts as live.
    private readonly ConcurrentDictionary<string, ServerClient>? _clients;

    public SmRpcHandler(
        SessionManagerRegistry registry,
        TranscriptStore? transcripts = null,
        ConcurrentDictionary<string, ServerClient>? clients = null,
        string? instance = null)
    {
        _registry = registry;
        _transcripts = transcripts;
        _clients = clients;

        Register("sm.connect", RpcWork.NewSessionManager, HandleSmConnect);
        Register("sm.attach", RpcWork.Plumbing, HandleSmAttach);
        Register("sm.reconcile", RpcWork.Plumbing, HandleSmReconcile);
        Register("sm.exec", RpcWork.Plumbing, (c, r, ct) => HandleSmExec(c, r, ct, routePty: false));
        Register(ExecRoutedMethod, RpcWork.Plumbing, (c, r, ct) => HandleSmExec(c, r, ct, routePty: true));
        Register("sm.cancel", RpcWork.Plumbing, HandleSmCancel);
        Register("sm.getHistory", RpcWork.Plumbing, HandleSmGetHistory);
        Register("sm.clearOutput", RpcWork.Plumbing, HandleSmClearOutput);
        Register("sm.mergeShell", RpcWork.Plumbing, HandleSmMergeShell);
        Register("sm.markCleared", RpcWork.Plumbing, HandleSmMarkCleared);
        Register("sm.markExecutionsCleared", RpcWork.Plumbing, HandleSmMarkExecutionsCleared);
        Register("sm.listProcesses", RpcWork.Plumbing, HandleSmListProcesses);
        Register("sm.get-env", RpcWork.Plumbing, HandleSmGetEnv);
        Register("sm.disconnect", RpcWork.Plumbing, HandleSmDisconnect);
        Register("sm.stop", RpcWork.Plumbing, HandleSmStop);
        Register("sm.getCompletions", RpcWork.Plumbing, HandleSmGetCompletions);
        Register("sm.getChildren", RpcWork.Plumbing, HandleSmGetChildren);
        Register("sm.commandHelp", RpcWork.Plumbing, HandleSmCommandHelp);
        Register(HistorySearchMethod, RpcWork.Plumbing, HandleSmHistorySearch);
        Register(LaunchCheckMethod, RpcWork.Plumbing, HandleSmLaunchCheck);
        Register("sm.remoteSessions", RpcWork.Plumbing, HandleSmRemoteSessions);
        Register("sm.reconnect", RpcWork.Plumbing, HandleSmReconnect);
        Register("sm.cancelReconnect", RpcWork.Plumbing, HandleSmCancelReconnect);
        RegisterPrompts();
        RegisterEnhanced();
        RegisterResetForTests(instance);
    }

    private async Task HandleSmConnect(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);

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
        connectionUri ??= SessionManagerRegistry.LocalConnectionUri;

        // The GUI supplies the persisted process id as sessionKey on local AND remote bridges.
        // Only keyless callers use connectionUri; shutdown must never guess a URI-keyed slot
        // when a process-keyed slot is missing, because another desktop could own that slot.
        // Namespaced by kind so a client-supplied sessionKey can never collide with a
        // connectionUri slot (e.g. sessionKey="ssh://host" hijacking a URI-keyed session).
        var indexKey = SessionManagerRegistry.IndexKeyFor(
            request.GetStringParam("sessionKey"), connectionUri);

        // Serialise check-build-publish per index key. The lookup and the publish are separated
        // by the slowest operation in the process — `new SessionManagerInstance(...)`, ~2s warm
        // and ~6.5s cold. Two bridges racing for one key (two windows on the shared `default`
        // instance, or an old bridge whose sm.connect is still in flight when its replacement
        // connects) both missed the index, both built a runspace, and last-writer-wins on the
        // index left the loser holding a runspace behind a stale IndexKey that no sweep would ever
        // match — while the two windows held DIFFERENT sessionManagerIds for one desktop, with
        // divergent cwd, env and history. One client's requests for the key are additionally
        // ordered by the dispatcher (DispatchOrdering: one chain per reattach key).
        using var keyLock = await _registry.EnterKeyLockAsync(indexKey, cancellationToken);
        await ConnectUnderKeyAsync(client, request, indexKey, connectionKind, connectionUri,
            cancellationToken);
    }

    /// <summary>
    /// Makes <paramref name="client"/> the attached holder of <paramref name="sm"/>: ownership, the
    /// notification binding, and the per-client set that disconnect cleanup walks. Throws
    /// <see cref="InvalidOperationException"/> if the manager is stopping.
    /// </summary>
    private void HandOver(ServerClient client, SessionManagerInstance sm)
    {
        // Dropping it from the PREVIOUS owner's set is not bookkeeping tidiness: that set is what
        // CleanupClient walks when the old socket finally faults, and a manager left in it is a
        // manager the old client's late cleanup still tries to detach or dispose. The id check in
        // CleanupClient makes that harmless; removing it here stops the stale sets accumulating.
        var previousOwner = sm.ClientId;
        var wasLiveForeign = LiveHolderOf(sm) is { } holder
            && !string.Equals(holder, client.Id, StringComparison.Ordinal);
        if (sm.GuardedBy == OwnershipGuard.ReturningWindow) client.TakeForReturningWindow(sm.ReturnClock);
        sm.Reattach(client.Id);
        sm.BindNotificationClient(client);
        if (!string.Equals(previousOwner, client.Id, StringComparison.Ordinal))
            _registry.RemoveFromClient(previousOwner, sm.Id);

        // A holder that was live and just lost the shell is told, or it sees only silence and
        // reads that as a stalled shell (the same notice a PTY takeover sends).
        if (wasLiveForeign && _clients is not null && _clients.TryGetValue(previousOwner, out var displaced))
        {
            _ = displaced.WriteLineAsync(JsonRpcProtocol.SerializeNotification("sm.displaced", new
            {
                sessionManagerId = sm.Id,
                reason = "takeover",
                byClientId = client.Id
            }), CancellationToken.None);
        }

        _registry.AddToClient(client.Id, sm.Id);
        ReleaseIfClientIsGone(client, sm);
    }

    /// <summary>The <c>sessionKey</c> of the one session every CLI start shares (<c>cliSessionKey</c> in tools/bctl/op_start.go).</summary>
    private const string CliSessionKey = "bctl-cli";

    /// <summary>
    /// Whether a connect only means to start something in the session all CLI starts share. Such a client never becomes the
    /// holder: it may stay connected for as long as its command runs, and every other start would be refused meanwhile. A
    /// window holds the session as it does any other, and so does a client that adopted it or claims it for a returning window.
    /// </summary>
    private bool IsSharedStart(ServerClient client, string indexKey, SessionManagerInstance? existing = null) =>
        indexKey == SessionManagerRegistry.IndexKeyFor(CliSessionKey, null)
        && !client.IsWindow && !client.IsReturningWindow
        && (existing is null || LiveHolderOf(existing) != client.Id && existing.GuardedBy != OwnershipGuard.ReturningWindow);

    /// <summary>
    /// Records the window's Claude Code renderer setting (<c>claudeTui</c>) on the manager. A connect
    /// that sends none (an older window, a CLI) leaves what an earlier connect recorded.
    /// </summary>
    private static void ApplyClaudeTui(SessionManagerInstance sm, JsonRpcRequest request)
    {
        if (request.GetStringParam("claudeTui") is { } claudeTui)
            sm.ClaudeTuiSetting = claudeTui;
        if (request.GetStringParam("claudeThreads") is { } claudeThreads)
            sm.ClaudeThreadsSetting = claudeThreads;
    }

    /// <summary>
    /// Records the window's smart cd setting (<c>smartCd</c>: on / off / zoxide) on this daemon's engine. One user, one
    /// choice: the latest connect's word holds for every session of this daemon. None sent leaves it as it was.
    /// </summary>
    private static void ApplySmartCd(JsonRpcRequest request) =>
        SmartCd.SmartCdEngine.Current?.ApplySetting(request.GetStringParam("smartCd"));

    /// <summary>
    /// The check-build-publish half of <c>sm.connect</c>, run under this index key's gate. Split
    /// out only so the gate can wrap it without re-indenting the body.
    /// </summary>
    private async Task ConnectUnderKeyAsync(ServerClient client, JsonRpcRequest request,
        string indexKey, ConnectionKind connectionKind, string connectionUri,
        CancellationToken cancellationToken)
    {
        // Check for an existing session manager by index key (reattach case)
        if (_registry.TryGetIndexed(indexKey, out var existing))
        {
            if (existing.IsStopping)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Session manager is stopping; retry shutdown", cancellationToken);
                return;
            }
            // Reconnecting is recovery by the SAME client (a page reload rides the GUI backend's
            // one bridge client) or reclaiming a detached shell. A different client that is
            // still live and holding it must be named in `force`, exactly as sm.attach demands:
            // otherwise a restore or rebind in one window reclaims a shell another window
            // deliberately adopted, and two windows' reconnect loops trade it back and forth.
            await ServerClient.SettleIfClosedAsync(_clients, LiveHolderOf(existing), client, request, cancellationToken);
            if (await OwnershipGuard.RefuseIfForeignAsync(client, request, HolderToAsk(client, request, existing), cancellationToken))
                return;

            // One an earlier server had open is connected in place, with its terminals, or the window hears why not.
            if (existing.WaitingFor is not null && !await ConnectWaitingAsync(client, request, existing, connectionKind, connectionUri, cancellationToken))
                return;

            // Hand the manager over from whoever held it.
            if (!IsSharedStart(client, indexKey, existing)) HandOver(client, existing);
            else if (LiveHolderOf(existing) is null) existing.RenewUnheld();
            else existing.ReleaseWhenIdle = false; // the holder it named keeps it; the start needs it to stay
            ApplyClaudeTui(existing, request);
            ApplySmartCd(request);

            var envInfo = existing.GetEnvironmentInfo();
            var told = existing.TakeRemoteLoss();
            await client.WriteResponseAsync(request.Id, new
            {
                sessionManagerId = existing.Id,
                cwd = existing.Cwd,
                repo = RepoOf(existing, out var existingRepoSeq),
                repoSeq = existingRepoSeq,
                place = PlaceWire(existing.Cwd),
                env = new { user = envInfo.User, hostname = envInfo.Hostname, home = envInfo.Home, platform = envInfo.Platform },
                shell = envInfo.PsVersion,
                reattached = true,
                psRemote = RemoteWire(existing, told),
                // What this computer calls itself (ComputerName): the GUI names the host by it.
                hostName = ComputerName.Current,
                daemonInstanceId = SessionServer.InstanceId,
                stillRunning = StillRunningWire(), // before the lineage: one taken over in between is in that
                // The daemons whose terminals this one holds by live upgrade (SessionServer.PredecessorInstanceIds).
                predecessorInstanceIds = SessionServer.PredecessorInstanceIds
            }, cancellationToken);
            if (client.IsFaulted) existing.KeepRemoteLoss(told);
            existing.RetryRemoteIfDown(); // after the reply, which introduces the session its states are about
            return;
        }

        // A runspace on another host: opened here, owned here, no spare and no build turn.
        if (connectionKind == ConnectionKind.PsRemote)
        {
            await ConnectRemoteAsync(client, request, indexKey, connectionUri, cancellationToken);
            return;
        }

        if (connectionKind == ConnectionKind.Mosh)
        {
            await ConnectMoshAsync(client, request, indexKey, connectionUri, cancellationToken);
            return;
        }

        // Create new session manager
        var requestedCwd = request.GetStringParam("requestedCwd");
        // Default .psbashrc content the GUI resolved for a machine lacking its own (may be null),
        // withheld when it is the GUI machine's own rc for a different platform (PsBashRcDefaults).
        var rcDecision = PsBashRcDefaults.ForHost(
            request.GetStringParam("defaultPsBashRc"),
            request.GetStringParam("defaultPsBashRcOrigin"),
            request.GetStringParam("defaultPsBashRcPlatform"),
            hostIsWindows: OperatingSystem.IsWindows());
        var defaultPsBashRc = rcDecision.Content;
        string? warning = null;

        SessionManagerInstance sm;
        // While this connect is getting a host, no spare build starts (SpareHostPool): one
        // started now would take the construction gate ahead of us, or of the next desktop in a
        // restore. Ended as soon as the manager exists, with the spec the next spare should match.
        var spares = SpareHosts;
        var demand = spares?.BeginDemand();
        SpareHostSpec? spec = null;
        // Where the runspace ended up (docs/design/live-upgrade.md §11): a host process, or this
        // daemon — and, for the second when hosts are on, why (the limit, a host that failed).
        string? runspaceHost = null;
        string? runspaceHostReason = null;
        try
        {
            SpareHost? spare = null;
            SessionManagerInstance? hostedManager = null;
            if (RunspaceHost.RunspaceHostLauncher.Current is { } launcher && connectionKind == ConnectionKind.Local)
            {
                try
                {
                    var hosted = await launcher.LaunchAsync(new SpareHostSpec(null, defaultPsBashRc), cancellationToken);
                    try { hostedManager = new SessionManagerInstance(hosted.SessionId, client.Id, hosted, connectionKind, connectionUri); }
                    catch
                    {
                        await hosted.StopAsync();
                        throw;
                    }
                    runspaceHost = "process";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The session is still had, in this daemon, as before hosts existed: a host that
                    // cannot be started must never be why a tab has no shell.
                    runspaceHost = "in-daemon";
                    runspaceHostReason = ex is RunspaceHost.RunspaceHostLimitException
                        ? ex.Message
                        : "the PowerShell host process could not be started";
                    ServerLog.Log($"sm.connect: runspace host unavailable ({ex.GetType().Name}: {ex.Message}); building in the daemon");
                }
            }
            // Hosts carry no environment of their own any more: the user's shell environment is
            // applied to the daemon process, which every runspace reads live — so a spare built
            // before the shell reported is as good as one built after.
            if (hostedManager is null && spares is not null)
            {
                spec = new SpareHostSpec(null, defaultPsBashRc);
                spare = await spares.TryTakeAsync(spec, PowerShellWarmup.MaxWait, cancellationToken);
            }

            if (hostedManager is not null)
            {
                sm = hostedManager;
            }
            else if (spare is not null)
            {
                // Adopted under the id it was built for (its host is named after it). A throw
                // past adoption disposes the spare with the manager, as for a host of its own.
                sm = new SessionManagerInstance(spare.SessionId, client.Id, connectionKind,
                    connectionUri, defaultPsBashRc, spare);
            }
            else
            {
                // Connects for different keys now run concurrently (DispatchOrdering keys them per
                // reattach key), but host construction is serialized anyway (PowerShellWarmup) —
                // and it waits there on a BLOCKED thread. So the turn is queued for asynchronously,
                // and the build itself, with its wait for the prewarm, gets a thread of its own:
                // never one of the pool's, which on two cores has two (SessionBuildQueue).
                sm = await Builds.BuildAsync(() => new SessionManagerInstance(Guid.NewGuid().ToString("N"),
                    client.Id, connectionKind, connectionUri, defaultPsBashRc), cancellationToken);
            }
            sm.BindNotificationClient(client);
            spec ??= spares is null ? null : new SpareHostSpec(null, defaultPsBashRc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            demand?.End(null);
            // A runspace construction failure carries host paths and module names; log it, and
            // answer with the allowlisted opaque error (security rule 3).
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "sm.connect", ex,
                cancellationToken);
            return;
        }
        finally
        {
            // Idempotent: the failure path ended it already, without a spec; a cancelled wait
            // ends it here. Success records what the next spare should be built for.
            demand?.End(spec);
        }
        var sessionId = sm.Id;

        // Apply requested CWD if provided. A throw here (e.g. RunspaceBusyException from a
        // session whose first command is already running) must dispose the manager — it is
        // not in _sessionManagers yet, so nothing else would ever reach it.
        if (!string.IsNullOrEmpty(requestedCwd))
        {
            if (Directory.Exists(requestedCwd))
            {
                try
                {
                    var failure = sm.SyncCwdFromClient(requestedCwd);
                    if (failure != null)
                        warning = $"Requested directory '{requestedCwd}' could not be entered ({failure}); using '{sm.Cwd}'";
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

        // A sessionKey is a desktop pane's persisted process id: under one, this runspace is a
        // user's shell (UserOwned derives from it). Set before publication, so the sweep can never
        // see it published and not yet owned.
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

        if (!_registry.TryPublish(sm, indexKey, client.Id))
        {
            sm.Dispose();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                "Failed to register session manager", cancellationToken);
            return;
        }

        // A shell the retention limit disposed while nobody was attached: say so, on the wire and
        // on the timeline, rather than present this fresh runspace as the one the user left.
        var expired = ShellRetention.TakeExpired(indexKey);
        if (expired is not null)
        {
            sm.Console.AppendSystem(new
            {
                @event = "shell-expired",
                reason = "the detached shell was closed by the retention limit; variables, functions, environment and directory were lost",
                detachedAt = expired.DetachedAt,
                expiredAt = expired.ExpiredAt,
                retentionHours = expired.Limit.TotalHours,
            });
        }

        ApplyClaudeTui(sm, request);
        ApplySmartCd(request);
        if (IsSharedStart(client, indexKey))
        {
            sm.MarkDisconnectedIf(client.Id);
            _registry.RemoveFromClient(client.Id, sm.Id);
        }
        ReleaseIfClientIsGone(client, sm);

        var info = sm.GetEnvironmentInfo();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionManagerId = sessionId,
            cwd = sm.Cwd,
            repo = RepoOf(sm, out var repoSeq),
            repoSeq,
            place = PlaceWire(sm.Cwd),
            env = new { user = info.User, hostname = info.Hostname, home = info.Home, platform = info.Platform },
            shell = info.PsVersion,
            warning,
            shellEnvironment = ShellEnvironmentReport(sm.ShellConfig),
            psBashRc = new { source = sm.PsBashRcSource, skippedDefault = rcDecision.Skipped },
            reattached = false,
            recoveredHistory = sm.Console.Recovery is not null,
            shellExpired = expired is null ? null : new
            {
                detachedAt = expired.DetachedAt,
                expiredAt = expired.ExpiredAt,
                retentionHours = expired.Limit.TotalHours,
            },
            hostName = ComputerName.Current,
            daemonInstanceId = SessionServer.InstanceId,
            stillRunning = StillRunningWire(), // before the lineage: one taken over in between is in that
            // The daemons whose terminals this one holds by live upgrade (SessionServer.PredecessorInstanceIds).
            predecessorInstanceIds = SessionServer.PredecessorInstanceIds,
            runspaceHost,
            runspaceHostReason,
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
        _registry.RemoveFromClient(client.Id, sm.Id);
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

        if (RetryLeft is { } retry) await retry(cancellationToken);
        if (Ledger is { } ledger) await ledger.WhenGoneAsync(request.GetParam("resumeFor"), cancellationToken);
        var stillRunning = StillRunningWire(); // before the manager and its processes (SessionServer.LeftRunning)
        var continuable = Shutdown.LostWorkAnswer.For(request.GetParam("resumeFor"), Ledger, RestartRecord);
        if (!_registry.TryGet(sessionManagerId, out var sm))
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
                daemonInstanceId = SessionServer.InstanceId, predecessorInstanceIds = SessionServer.PredecessorInstanceIds,
                alive = Array.Empty<object>(),
                exited = Array.Empty<object>(),
                lost = Array.Empty<object>(),
                stillRunning,
                // Gone with the PTY host on THIS daemon, which a manager it no longer holds may have had: the same loss.
                lostWithHost = PtyHost.LostWithHost.Wire(),
                // OSC 7577: of the casualties the client asks about, the ones whose program left a
                // resume command on this host. Absent when not asked (resumeFor).
                resumable = await ProgramResumeStore.ResumableAsync(_transcripts, request.GetParam("resumeFor"), cancellationToken),
                // Of those, the ones a stop or replace cut off, and what comes back by itself (Shutdown.ShutdownLedger).
                continuable,
                ended = await EndedAsync(request.GetParam("resumeFor"), sm: null, continuable, cancellationToken),
            }, cancellationToken);
            return;
        }

        var (alive, exited) = sm.Reconcile();

        await client.WriteResponseAsync(request.Id, new
        {
            known = true,
            daemonInstanceId = SessionServer.InstanceId, predecessorInstanceIds = SessionServer.PredecessorInstanceIds,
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
            lost = Array.Empty<object>(),
            stillRunning,
            lostWithHost = PtyHost.LostWithHost.Wire(),
            ended = await EndedAsync(request.GetParam("resumeFor"), sm, continuable, cancellationToken),
        }, cancellationToken);
    }

    /// <summary>
    /// Validates connectionUri format. Accepts local://, ssh://, wsl://, docker://, psremote:// and mosh:// schemes.
    /// </summary>
    private static bool IsValidConnectionUri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return false;

        var validSchemes = new[] { "local://", "ssh://", "wsl://", "docker://", "psremote://", "mosh://" };
        return validSchemes.Any(s => uri.StartsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// <c>sm.exec</c> that first asks where the command belongs. A command that needs a terminal
    /// (a native executable, a TUI, an alias of one) is NOT executed: the reply is
    /// <c>{ sessionId, route: "pty", resolvedCommand }</c> and the caller spawns it as a PTY. Any
    /// other command is queued exactly as <c>sm.exec</c> queues it and answered
    /// <c>{ sessionId, executionId, route: "ps" }</c>.
    ///
    /// <para>
    /// This folds the <c>ps.resolveCommand</c> round trip into the exec itself: a submitted command
    /// used to cost resolve-then-exec, two sequential trips to the host, of which the first decided
    /// nothing for a PowerShell command. The routing is the same decision
    /// (<see cref="CommandAliasResolver"/>, the single source of truth) asked in the same runspace,
    /// on the same ordering chain, with the same wait: <see cref="SessionManagerInstance.ResolveCommandForPty"/>
    /// waits for a running command (30s) rather than answering "busy". Decided before the command
    /// is queued, so a routed command and the plain ones typed after it keep their order.
    /// </para>
    /// <para>
    /// A separate METHOD, not a flag on <c>sm.exec</c>, because an older daemon would ignore a flag
    /// and run <c>vim</c> in the PowerShell host. An older daemon answers an unknown method with
    /// MethodNotFound and runs nothing, which the GUI answers by resolving first, as it used to.
    /// </para>
    /// </summary>
    internal const string ExecRoutedMethod = "sm.execRouted";

    /// <summary>
    /// <c>sm.launchCheck {sessionId, launchConfirmed?}</c>: a launch from the bar that is not a command line here
    /// (<c>/claude</c>, <c>/acp</c>, <c>/x</c>, <c>/tile</c>) asks whether the user must be asked first, by the same
    /// rule <c>sm.execRouted</c> applies (<see cref="LaunchAfterFailedCd"/>). Answers <c>{ confirm }</c>; absent means go
    /// ahead, and the launch is then the session's latest command.
    /// </summary>
    internal const string LaunchCheckMethod = "sm.launchCheck";

    private async Task HandleSmLaunchCheck(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var id = request.GetStringParam("sessionId") ?? request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(id) || !_registry.TryGet(id, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, id ?? "", cancellationToken);
            return;
        }
        var confirm = LaunchAfterFailedCd.Decide(sm.LaunchGuard.Current,
            request.GetParam("launchConfirmed")?.ValueKind == JsonValueKind.True);
        if (confirm is null) sm.LaunchGuard.Started(null);
        await client.ReplyAsync(request, new { confirm }, cancellationToken);
    }

    /// <summary>The <c>reason</c> of an <c>sm.exec</c> refused because a bash history reference named nothing.</summary>
    internal const string HistoryExpansionRefusal = "history-expansion";

    private async Task HandleSmExec(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken, bool routePty)
    {
        var command = request.GetStringParam("command");
        if (string.IsNullOrEmpty(command))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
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
        //
        // ONE lookup decides it. This used to check ContainsKey and then call a get-or-create: a
        // manager stopped or swept between the two was rebuilt, empty, under the id the caller
        // still held — the very silent success the check exists to refuse.
        var namedSessionId = request.GetStringParam("sessionId");
        var cwd = request.GetStringParam("cwd");
        var bashModeParam = request.GetParam("bashMode");
        var bashMode = bashModeParam?.ValueKind != JsonValueKind.False;
        // The client reads sm.objects (ObjectRowBatch); absent, every row is its own sm.object.
        var objectBatches = request.GetParam("objectBatches")?.ValueKind == JsonValueKind.True;
        // The client shows a file row's other members by asking for them (sm.grid.details); absent, every row is whole.
        var listingRows = request.GetStringParam("rows") == ListingRows.Listing;
        // The client reads sm.outputs (OutputLineBatch); absent, every line is its own sm.output.
        var outputBatches = request.GetParam("outputBatches")?.ValueKind == JsonValueKind.True;
        // The client wants the pipeline X-ray (sm.xray) of this command, if it is one it can capture.
        var xray = request.GetParam("xray")?.ValueKind == JsonValueKind.True && XrayCapture.Enabled;
        // The client draws a command's prompts in its block and answers them (sm.promptOpened / sm.promptAnswer). Absent,
        // a prompt fails at once: nobody would see it (ConsolePromptBroker).
        var prompts = request.GetParam("prompts")?.ValueKind == JsonValueKind.True;

        SessionManagerInstance? sm;
        if (!string.IsNullOrEmpty(namedSessionId))
        {
            if (!_registry.TryGet(namedSessionId, out sm))
            {
                await ReplySessionManagerNotFoundAsync(client, request, namedSessionId, cancellationToken);
                return;
            }
        }
        else
        {
            try
            {
                sm = ClientDefaultSessionManager.GetOrCreate(_registry, client);
            }
            catch
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                    "PowerShell not available on remote host", cancellationToken);
                return;
            }
        }
        var sessionId = sm.Id;

        // Bash mode: history references (!!, !$, !n, !prefix, ^old^new) are expanded before anything reads the line —
        // routing, the transcript, the history file — by ps-bash's own expander, against this session's history
        // (SessionCommandHistory), as bash does before it parses. A reference that names nothing runs nothing, with
        // bash's message. The reply names the line that ran (`expandedCommand`) so the window shows it, as bash echoes it.
        string? expandedCommand = null;
        if (bashMode && sm.ConnectionKind == ConnectionKind.Local)
        {
            var expanded = sm.CommandHistory.Expand(command, out var expansionError);
            if (expanded is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"bash: {expansionError ?? "history expansion failed"}", new { reason = HistoryExpansionRefusal }, cancellationToken);
                return;
            }
            if (!string.Equals(expanded, command, StringComparison.Ordinal))
            {
                expandedCommand = expanded;
                command = expanded;
            }
        }

        // A line the user typed may be one a rule opens a view for, or runs another command for (EnhancedCommands). Only
        // the window's command bar sends `enhance`, so scripts, agents and the CLI always get the command they wrote.
        var enhanced = await EnhanceAsync(sm, request, command, bashMode, cwd, cancellationToken);
        var startLine = enhanced?.Run ?? command;
        var enhancedReply = EnhancedReply(sm, enhanced, cwd);

        // Routing first, before ownership, exactly where the separate ps.resolveCommand used to
        // run: a command that becomes a PTY never claims the manager, as it never did.
        if (routePty && enhanced?.View is null)
        {
            CommandAliasResolver.PtyRoutingDecision decision;
            try
            {
                var fast = CommandAliasResolver.TryResolveWithoutRunspace(startLine);
                decision = fast.HasValue
                    ? new CommandAliasResolver.PtyRoutingDecision(fast.Value, null)
                    // Under the runspace gate, as ps.resolveCommand: a Get-Command against a
                    // runspace mid-command is the concurrency error.
                    : await Task.Run(() => sm.ResolveCommandForPty(startLine, cancellationToken), cancellationToken);
            }
            catch (RunspaceBusyException)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                    RunspaceBusyException.UserMessage, cancellationToken);
                return;
            }

            if (decision.UsePty)
            {
                // A program started right after a folder change that left the shell where it was: the user is asked
                // first (LaunchAfterFailedCd, the one rule), and nothing starts until they answer — their Start comes
                // back as this same request with `launchConfirmed`.
                var confirmed = request.GetParam("launchConfirmed")?.ValueKind == JsonValueKind.True;
                if (LaunchAfterFailedCd.Decide(sm.LaunchGuard.Current, confirmed) is { } confirm)
                {
                    await client.ReplyAsync(request, new { sessionId, route = "confirm", confirm }, cancellationToken);
                    return;
                }
                // The launch is the session's latest command now: the folder change before it is no longer "last".
                sm.LaunchGuard.Started(null);
                sm.CommandHistory.Add(command);
                await client.ReplyAsync(request, new { sessionId, route = "pty", resolvedCommand = decision.ExpandedCommand ?? enhanced?.Run, argv = decision.Argv, expandedCommand, enhanced = enhancedReply },
                    cancellationToken);
                return;
            }
        }

        if (sm.IsOwnedBy(client.Id) && sm.DisconnectedAt is null)
        {
            sm.BindNotificationClient(client);
        }
        else if (!await TakeOverForExecAsync(client, request, sm, cancellationToken))
        {
            return;
        }

        // cwd is applied INSIDE the command's turn on the runspace (ExecuteAsync syncCwd), not
        // here: here is before the exec gate, and a second command typed while the first runs
        // would put its Set-Location on a busy runspace.

        var executionId = Guid.NewGuid().ToString("N");
        // A connection owns the request, not the running command. sm.cancel or manager disposal
        // ends execution; losing this bridge must leave it available to the next bridge.
        var execCts = new CancellationTokenSource();
        var record = new SmExecutionRecord(sessionId, execCts)
        {
            Command = command,
            Enhanced = enhanced,
            Succeeded = PersonsTask?.Invoke(client, request),
            // The CLI order this command was accepted under (desktop.consoleAccept), kept on its Command entry so a
            // reload sorts the CLI's list by it. Opaque and bounded; a positive number or nothing.
            ConsoleSeq = request.GetParam("consoleSeq") is { ValueKind: JsonValueKind.Number } cs && cs.TryGetInt64(out var seqValue) && seqValue > 0 ? seqValue : null,
            AcceptId = request.GetStringParam("acceptId") is { Length: > 0 and <= 128 } acceptId && !acceptId.Any(char.IsControl) ? acceptId : null,
        };
        if (objectBatches)
        {
            record.Rows = new ObjectRowBatch(record, sessionId, executionId, frame => _ = sm.SendNotificationAsync(frame),
                RowBatchDelay);
        }
        if (outputBatches)
        {
            record.Lines = new OutputLineBatch(record, sessionId, executionId, frame => _ = sm.SendNotificationAsync(frame));
        }
        _runningExecutions.TryAdd(executionId, record);

        // The queued work waits for the acknowledgement so its first sm.output can never reach the
        // client before the executionId it belongs to. Result: whether the ack went out.
        var acked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Admission is decided HERE, before the ack, so a full queue is an error the client sees
        // rather than a command silently dropped. Enqueue order is request order: the dispatcher
        // runs one sm.exec per manager at a time (DispatchOrdering), and Enqueue happens inside it.
        // The queue belongs to the manager, so it is never retired under a caller and a recycled
        // id (the client-default id is reused) gets its new manager's own queue.
        var admitted = sm.ExecQueue.Enqueue(() => RunExecutionAsync(
            sm, sessionId, executionId, command, cwd, bashMode, record, acked.Task, xray, prompts, listingRows),
            // Charged until the command has finished, not merely until it is acknowledged: the
            // dispatcher's allowance for this request ends at the ack below.
            ExecQueue.BytesOf(command, cwd),
            // So a cancel while it waits can take it out of the queue (sm.cancel).
            tag: executionId);

        if (admitted != ExecQueue.EnqueueResult.Accepted)
        {
            _runningExecutions.TryRemove(executionId, out _);
            execCts.Dispose();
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
        // The session's latest command (LaunchAfterFailedCd): whatever came before it is no longer what a launch follows.
        sm.LaunchGuard.Started(executionId);

        // In request order (this is the manager's sm.exec chain): the line typed next expands against this one.
        sm.CommandHistory.Add(command);
        try
        {
            await client.ReplyAsync(request, routePty ? new { sessionId, executionId, route = "ps", expandedCommand, enhanced = enhancedReply } : (object)new { sessionId, executionId, expandedCommand, enhanced = enhancedReply },
                cancellationToken);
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
    /// <c>sm.exec</c> by a client that is not the manager's attached holder: the manager is
    /// DETACHED (nobody holds it), or another live window holds it and the caller named that holder
    /// in <c>force</c>. Either way the caller takes it over before its command is queued.
    ///
    /// <para>
    /// The ownership guard used to admit both cases and leave the binding alone. But
    /// <c>sm.output</c> / <c>sm.object</c> / <c>sm.complete</c> go only to the manager's bound
    /// notification client, which is bound only for its holder — so the command was accepted, its
    /// executionId returned, and every byte of its output and its completion went to nobody (a
    /// detached manager has no one bound) or to the other window. The pane sat at "Running..."
    /// forever. Running a command in a session is the strongest claim on it there is; the tmux
    /// contract already gives a detached session to whoever reclaims it, and a forced exec is an
    /// informed takeover, the shape attach's takeover has.
    /// </para>
    /// <para>
    /// Under the manager's key lock (<see cref="SessionManagerRegistry.LockKeyOf"/>), as
    /// <c>sm.connect</c>'s reattach is, so the abandonment sweep (which judges and disposes under
    /// that lock) cannot dispose the manager between this check and the hand-over. The guard is
    /// decided under the lock too: the holder it names is the one being replaced.
    /// </para>
    /// </summary>
    /// <returns>True when the caller now holds the manager; false after an error reply.</returns>
    private async Task<bool> TakeOverForExecAsync(ServerClient client, JsonRpcRequest request,
        SessionManagerInstance sm, CancellationToken ct)
    {
        using var keyLock = await _registry.EnterKeyLockAsync(SessionManagerRegistry.LockKeyOf(sm), ct);
        try
        {
            if (!_registry.TryGet(sm.Id, out var current) || !ReferenceEquals(current, sm))
            {
                await ReplySessionManagerNotFoundAsync(client, request, sm.Id, ct);
                return false;
            }

            // Same guard sm.stop / sm.disconnect apply: another live window's runspace is not ours
            // to run commands on (its holder id travels in the error data, for an informed
            // `force`).
            await ServerClient.SettleIfClosedAsync(_clients, LiveHolderOf(sm), client, request, ct);
            if (await OwnershipGuard.RefuseIfForeignAsync(client, request, HolderToAsk(client, request, sm), ct))
                return false;

            var previous = sm.ClientId;
            HandOver(client, sm);
            ServerLog.Log($"sm.exec: client {Short(client.Id)} took over session manager {Short(sm.Id)} " +
                $"from {Short(previous)} to run a command");
            return true;
        }
        catch (InvalidOperationException)
        {
            // Reattach refuses a stopping manager.
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                SessionManagerInstance.StoppingMessage, ct);
            return false;
        }
    }

    /// <summary>
    /// The client that holds <paramref name="sm"/> and is still there to hold it, or null. A
    /// DETACHED manager has no holder, and neither has one whose holder has stopped reading but
    /// whose disconnect cleanup has not marked it detached yet (ServerClient.IsLiveHolder).
    /// </summary>
    private string? LiveHolderOf(SessionManagerInstance sm)
        => sm.DisconnectedAt is null
            && (_clients is null || ServerClient.IsLiveHolderId(_clients, sm.ClientId))
            ? sm.ClientId : null;

    /// <summary>
    /// Whom a claim of <paramref name="sm"/> is refused for: its live holder, or the window it is kept for after a live upgrade when
    /// a terminal's program asks. The window claims it before it has said what it is, so a client that shows no token is let in.
    /// </summary>
    private string? HolderToAsk(ServerClient client, JsonRpcRequest request, SessionManagerInstance sm)
    {
        CallerIdentity.Of(client, request);
        return LiveHolderOf(sm)
            ?? (client.IsProcessCaller && sm.GuardedBy == OwnershipGuard.ReturningWindow ? OwnershipGuard.ReturningWindow : null);
    }

    /// <summary>Fixed public text: a manager <c>sm.attach</c> cannot hand on under a stable key.</summary>
    internal const string NotAttachableMessage =
        "This session was not opened under a stable key, so it cannot be attached from another window";

    /// <summary>
    /// <c>sm.attach {sessionManagerId, force?}</c> — adopt an EXISTING manager, named by its id. No
    /// current window sends it: it stays for the attach dialog of older windows on this daemon.
    ///
    /// <para>
    /// The dialog used to verify the id with a <c>ps.execute</c> and then open a tab whose connect
    /// was keyed by the new tab's own process id. <c>sm.connect</c> indexes by key, so that connect
    /// built a FRESH runspace: the user picked a shell for its variables, functions and cwd and got
    /// a new one, under a tab named after the old. Here the manager itself is handed over, and the
    /// reply says the key it is published under (<c>sessionKey</c>) — its canonical identity. The
    /// adopting tab connects and reconnects under that key, so the next <c>sm.connect</c>, and every
    /// one after a reload, reattaches this same manager instead of building another.
    /// </para>
    /// <para>
    /// The holder is honoured as <c>sm.exec</c>'s takeover honours it: a manager another live
    /// client holds is refused with that client's id in the data (the GUI reads it as
    /// <c>held-elsewhere</c>), and only a caller that names that holder in <c>force</c> takes it.
    /// A detached manager belongs to whoever reclaims it. Under the manager's key lock, so the
    /// sweep, a stop or a connect for the key cannot interleave with the judgement and hand-over.
    /// </para>
    /// <para>
    /// A manager published under no client key (a client's default, or a keyless URI slot) is
    /// refused rather than adopted: there is no key a reload could present to reach it again, and
    /// an attach that works until the next reload is the defect this method exists to remove.
    /// </para>
    /// </summary>
    private async Task HandleSmAttach(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var id = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(id))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionManagerId' parameter", ct);
            return;
        }

        Task NotFound() => ReplySessionManagerNotFoundAsync(client, request, id, ct);

        if (!_registry.TryGet(id, out var sm))
        {
            await NotFound();
            return;
        }

        using var keyLock = await _registry.EnterKeyLockAsync(SessionManagerRegistry.LockKeyOf(sm), ct);
        // Removed (or replaced under the id) while this waited for the lock.
        if (!_registry.TryGet(id, out var current) || !ReferenceEquals(current, sm))
        {
            await NotFound();
            return;
        }

        if (SessionManagerRegistry.SessionKeyOf(sm.IndexKey) is not { } sessionKey
            || !_registry.IsIndexedAs(sm.IndexKey!, sm.Id))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                NotAttachableMessage, new { sessionManagerId = id }, ct);
            return;
        }

        await ServerClient.SettleIfClosedAsync(_clients, LiveHolderOf(sm), client, request, ct);
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, HolderToAsk(client, request, sm), ct))
            return;

        var previous = sm.ClientId;
        try
        {
            HandOver(client, sm);
        }
        catch (InvalidOperationException)
        {
            // Reattach refuses a stopping manager.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                SessionManagerInstance.StoppingMessage, ct);
            return;
        }
        ServerLog.Log($"sm.attach: client {Short(client.Id)} adopted session manager {Short(sm.Id)} " +
            $"from {Short(previous)}");

        var envInfo = sm.GetEnvironmentInfo();
        await client.WriteResponseAsync(request.Id, new
        {
            sessionManagerId = sm.Id,
            sessionKey,
            cwd = sm.Cwd,
            repo = RepoOf(sm, out var repoSeq),
            repoSeq,
            place = PlaceWire(sm.Cwd),
            env = new { user = envInfo.User, hostname = envInfo.Hostname, home = envInfo.Home, platform = envInfo.Platform },
            shell = envInfo.PsVersion,
            reattached = true,
            // The loss stays the tab's to tell: the window that adopts this shell connects its tab next.
            psRemote = RemoteWire(sm, sm.RemoteLoss),
            hostName = ComputerName.Current,
            daemonInstanceId = SessionServer.InstanceId,
            // The daemons whose terminals this one holds by live upgrade (SessionServer.PredecessorInstanceIds).
            predecessorInstanceIds = SessionServer.PredecessorInstanceIds
        }, ct);
        sm.RetryRemoteIfDown();
    }

    private static string Short(string id) => id[..Math.Min(8, id.Length)];

    /// <summary>
    /// The outcome of a command that ended without throwing: abandoned (it ignored the cancel and still runs on the
    /// host) is not known; cancelled is the owner's; otherwise its exit code decides (<see cref="RunOutcome.FromExit"/>).
    /// </summary>
    internal static RunOutcome ExecOutcome(int exitCode, string? command, bool cancelled, bool abandoned) =>
        abandoned ? new(RunOutcome.Unknown, "abandoned")
        : cancelled ? new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner)
        : RunOutcome.FromExit(exitCode, command);

    /// <summary>
    /// How long a cancelled RUNNING command gets to stop before it is reported abandoned, however it was cancelled:
    /// <c>sm.cancel</c>, or its own prompt cancelled or timed out. It bounds the report only. Cleanup (a
    /// <c>finally</c>) that ends within it is reported as usual, and one that takes longer still runs to its end.
    /// </summary>
    internal TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Public text of the error an abandoned execution reports. Fixed (security rule 3): it states
    /// the situation and the way out, never a runtime detail.
    /// </summary>
    internal const string AbandonedMessage = "The command did not stop when cancelled. " + AbandonedConsequence;

    /// <summary><see cref="AbandonedMessage"/> for a command its own prompt ended; it follows the prompt's reason.</summary>
    internal const string AbandonedAfterReasonMessage = "The command has not ended yet, though. " + AbandonedConsequence;

    private const string AbandonedConsequence =
        "It is no longer tracked here, but the session " +
        "stays busy until it ends; commands sent meanwhile wait behind it. Stopping the session " +
        "gives it up: queued commands fail, and the next connect starts a fresh session.";

    /// <summary>Public text for a command that ended because <c>sm.stop</c> gave its runspace up. Fixed (security rule 3).</summary>
    internal const string StoppedMessage = "The session was stopped while this command was running.";

    /// <summary>
    /// Public text for a running execution that was still unsettled when <c>sm.stop</c> /
    /// <c>sm.disconnect</c> gave its runspace up (it would not stop). Fixed (security rule 3).
    /// </summary>
    internal const string StoppedWhileStuckMessage =
        "The session was stopped while this command would not stop; it was left behind and the " +
        "session's runspace was given up.";

    /// <summary>
    /// The ONE terminal report of an execution: the transcript's Complete entry (with an error
    /// entry first, when there is one) and the matching <c>sm.error</c> / <c>sm.complete</c>.
    /// Whoever claims <see cref="SmExecutionRecord.TrySettle"/> first reports; everyone after is a
    /// no-op, and so is an <paramref name="abandoned"/> report of a command that has ended meanwhile. Never throws: a completion that cannot be written must not fault a drain loop.
    /// </summary>
    private async Task SettleAsync(SessionManagerInstance sm, SmExecutionRecord record,
        string executionId, int exitCode, string? error = null, bool cancelled = false,
        bool abandoned = false, bool refreshRepo = false, RunOutcome? outcome = null)
    {
        try
        {
            // How it ended, in the shared vocabulary (RunOutcome): decided here, rendered by the window. A command
            // that ran and failed is the command's verdict, never the terminal's failure.
            outcome ??= ExecOutcome(exitCode, record.Command, cancelled, abandoned);
            // The repository the session now stands in (B1), read BEFORE the report lock: it is
            // file I/O, and the lock is what output reports from the pipeline wait on. The cwd is
            // read once so the identity and the reported cwd describe the same directory, and the
            // sequence is taken before the read so a slower read cannot carry a later number.
            var cwd = sm.Cwd;
            var repoSeq = sm.NextRepoSeq();
            // A command that changed the folder reads the new one again: `git init` in a terminal stands in the folder it
            // makes, so a look at that program's place may have kept "no repository" for it a moment ago.
            var repo = ReadRepo(cwd, refreshRepo || !string.Equals(cwd, record.CwdBefore, StringComparison.Ordinal));
            // Where that is as a project (the terminals' rule), read with it: the tab's row names it.
            var place = PlaceWire(cwd);
            // Whether the command failed, and most specifically whether it was a folder change that left the shell where
            // it was (CommandFailureVerdict, the one rule). The command bar shows it until the next command starts.
            var commandFailure = CommandFailureVerdict.Judge(record.Command, record.CwdBefore, cwd, exitCode,
                record.ErrorReported || error is not null, cancelled, abandoned);
            // And whether the next program started from the bar is asked about first (LaunchAfterFailedCd).
            sm.LaunchGuard.Settled(executionId, CommandFailureVerdict.FailedFolderChange(record.Command, record.CwdBefore,
                cwd, exitCode, record.ErrorReported || error is not null, cancelled, abandoned), cwd);
            // Appended and SENT (started — the client's write queue is FIFO) under the record's
            // report lock, so no output the pipeline reports concurrently can follow them; awaited
            // outside it.
            var errorSent = Task.CompletedTask;
            var completeSent = Task.CompletedTask;
            if (!record.TrySettle(() =>
                {
                    // Held rows and lines go before the error and the completion (ObjectRowBatch, OutputLineBatch).
                    record.FlushHeldLocked();
                    var console = sm.Console;
                    error = Secrets.SecretText.RedactOrNull(error);
                    if (error is not null) console.AppendError(error, executionId);
                    // The rule that says a command failed says that this one did not (CommandFailureVerdict).
                    if (commandFailure is null && !cancelled && !abandoned) record.Succeeded?.Invoke();
                    console.AppendComplete(exitCode, executionId);

                    if (error is not null)
                        errorSent = sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("sm.error", new
                        {
                            sessionId = record.SessionId,
                            executionId,
                            error
                        }));

                    completeSent = sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("sm.complete", new
                    {
                        sessionId = record.SessionId,
                        executionId,
                        exitCode,
                        cwd,
                        // Additive (B1): what repository `cwd` is in, and the session's command
                        // sequence, so a client drops a delivery older than the one it holds.
                        repo,
                        repoSeq,
                        // Additive: project {key, name, branch} else folder, as a terminal's listing row says it.
                        place,
                        // Additive: an older client reads exitCode -1 as it always has.
                        cancelled,
                        abandoned,
                        // Additive: { kind: "folder-change", command, cwd, exitCode } or { kind: "failed", exitCode }
                        // when the command failed (not cancelled); null otherwise. The command bar draws it; nothing
                        // re-decides it.
                        commandFailure,
                        // Additive: { outcome, cause, cancelledBy, alerts } — what the block, the dock and the tab render.
                        outcome = outcome.Wire()
                    }));
                }, givingUp: abandoned))
            {
                return;
            }
            await errorSent;
            await completeSent;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"sm.exec: completion of {record.SessionId}/{executionId} could not be reported: " +
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The identity of the manager's current directory, with the sequence it is delivered under.
    /// Never throws: a read that fails is <c>error</c>, which says "unknown", never a guess.
    /// </summary>
    private RepoIdentity RepoOf(SessionManagerInstance sm, out long repoSeq)
    {
        var cwd = sm.Cwd;
        repoSeq = sm.RepoSeq;
        return ReadRepo(cwd, refresh: false);
    }

    private RepoIdentity ReadRepo(string? cwd, bool refresh)
    {
        try { return Repos.Get(cwd, refresh); }
        catch (Exception ex)
        {
            ServerLog.Log($"repo identity read for a session cwd failed: {ex.GetType().Name}");
            return RepoIdentity.Failed;
        }
    }

    /// <summary>What to tell when a command has finished without an error, when it is the person's own (FirstTaskRpcHandler.WatchFor); set by the server.</summary>
    internal Func<ServerClient, JsonRpcRequest, Action?>? PersonsTask { get; set; }

    /// <summary>
    /// Registers a command's terminal as a process (<see cref="ProcessRpcHandler.AdoptCommandTerminal"/>); set by the
    /// server. Null: no terminal is ever offered and programs run on pipes.
    /// </summary>
    internal Func<SessionManagerInstance, CommandTerminal, string, Action<string?>?, string?>? AdoptCommandTerminal { get; set; }

    /// <summary>
    /// Writes a command's terminal into the console timeline: a <see cref="HistoryEntryKind.Terminal"/> entry naming its
    /// process now, and — from the returned sink, called with the terminal's last screen when its process exits — that
    /// screen as the command's output. A program on the terminal writes to it and nothing else, so without these the
    /// transcript a reload rebuilds held the command line alone: no terminal while it ran (restore drew a second block
    /// for it from the terminal's own record), and no output after it had finished.
    /// </summary>
    internal static Action<string?> RecordCommandTerminal(ConsoleProcess console, string executionId, string processId)
    {
        console.AppendTerminal(processId, executionId);
        return screen =>
        {
            if (string.IsNullOrWhiteSpace(screen)) return;
            var block = new BeagleTerm.PowerShell.Types.OutputBlock
            {
                Content = screen, Stream = BeagleTerm.PowerShell.Types.OutputStream.Stdout
            };
            console.AppendOutput(Secrets.SecretText.Redact(block), executionId);
        };
    }

    /// <summary>
    /// Whether a command is queued or running, as clients were told. Its record outlives the "finished" they got: that
    /// goes out inside <see cref="SmExecutionRecord.TrySettle"/>, and the record leaves <see cref="_runningExecutions"/>
    /// only when the pipeline has returned (never, for one given up as stuck). A clear sent on that "finished" must find
    /// the command finished.
    /// </summary>
    private bool IsUnfinished(string executionId) =>
        _runningExecutions.TryGetValue(executionId, out var record) && !record.IsSettled;

    private void Forget(string executionId, SmExecutionRecord record)
    {
        _runningExecutions.TryRemove(new KeyValuePair<string, SmExecutionRecord>(executionId, record));
        record.Cts.Dispose();
        record.Rows?.Dispose();
        record.Lines?.Dispose();
    }

    /// <summary>
    /// One queued execution, run by its manager's <see cref="ExecQueue"/> drain loop (so never
    /// beside another execution for the same manager). Owns its own completion reporting, through
    /// <see cref="SettleAsync"/>.
    /// </summary>
    private async Task RunExecutionAsync(SessionManagerInstance sm, string sessionId, string executionId,
        string command, string? cwd, bool bashMode, SmExecutionRecord record, Task<bool> ackTask, bool xray = false,
        bool prompts = false, bool listingRows = false)
    {
        try
        {
            if (!await ackTask)
            {
                // The ack write failed: nobody knows this executionId, so do not run it.
                Forget(executionId, record);
                return;
            }

            // A cancel that arrived while it waited has already reported it (sm.cancel settles a
            // queued execution itself); it must never touch the runspace. Decided atomically with
            // the cancel, so "reported cancelled" and "ran anyway" cannot both happen.
            if (!record.TryStart())
            {
                Forget(executionId, record);
                return;
            }

            var console = sm.Console;
            var execCts = record.Cts;
            try
            {
                // Only the running execution is recorded in _runningExecutionBySession, so an
                // untargeted sm.cancel knows which one to stop.
                _runningExecutionBySession[sessionId] = executionId;
                try
                {
                    // What runs may differ from what was typed (EnhancedCommands). Whether a view can open is asked here, in
                    // the command's own turn, because the command before this one may have changed the folder.
                    var (line, lineIsBash, instead, note) = await RunInsteadAsync(record.Enhanced, command, bashMode,
                        string.IsNullOrEmpty(cwd) ? sm.Cwd : cwd, execCts.Token);
                    var translated = lineIsBash ? sm.TranspileBash(line) : null;
                    var effectiveCommand = translated ?? line;

                    // The boundary the transcript is rebuilt from: without this the history is a
                    // flat stream of output nobody can attribute to a command. Recorded as TYPED
                    // (the original), not as transpiled — the transcript shows what the user did.
                    console.AppendCommand(Secrets.SecretText.Redact(command), executionId, record.ConsoleSeq, record.AcceptId, instead is null ? null : Secrets.SecretText.Redact(instead));
                    if (note is not null) ReportOutput(sm, sessionId, executionId, record, note);

                    // A program of this command that needs a terminal gets one, shown inline in the command's block
                    // (sm.terminal); the command's end closes it.
                    using var terminalScope = sm.HostTerminal.Begin(executionId, terminal =>
                    {
                        // Recorded before the announcement, so a reload that rebuilds the transcript from here finds
                        // the terminal in the command's block. The exit that reads the last screen cannot come before
                        // the adoption returns: the terminal outlives its programs until the command ends.
                        Action<string?>? lastScreen = null;
                        if (AdoptCommandTerminal?.Invoke(sm, terminal, command, screen => lastScreen?.Invoke(screen))
                            is not { } processId) return null;
                        lastScreen = RecordCommandTerminal(console, executionId, processId);
                        record.TerminalProcessId = processId;
                        record.TryReport(record, static r => r.FlushHeldLocked());
                        _ = sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("sm.terminal", new
                        {
                            sessionId,
                            executionId,
                            processId
                        }));
                        return processId;
                    });

                    // Output after the execution has been settled (abandoned by the cancel
                    // watchdog) is dropped: the client has closed that block, and the transcript
                    // already says how it ended. TryReport decides that atomically with the
                    // settlement — a separate IsSettled check let a report slip in behind it.
                    // The reports pass their state rather than capture it: these run once per
                    // output line / object, and a capturing lambda here was a closure plus a
                    // delegate for every row of a listing.
                    // Where the turn starts: the client's directory when it sent one (applied inside the turn; a failed
                    // sync throws before the command runs), else where the session is. CommandFailureVerdict reads it.
                    record.CwdBefore = string.IsNullOrEmpty(cwd) ? sm.Cwd : cwd;
                    await sm.ExecuteAsync(
                        effectiveCommand,
                        output => record.TryReport((console, sm, sessionId, executionId, record, output: Secrets.SecretText.Redact(output)), static s =>
                        {
                            s.record.Rows?.FlushLocked();
                            s.console.AppendOutput(s.output, s.executionId);
                            if (s.record.Lines is { } lines)
                            {
                                lines.AddLocked(s.output);
                                return;
                            }
                            _ = s.sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("sm.output", new
                            {
                                s.sessionId,
                                s.executionId,
                                s.output
                            }));
                        }),
                        obj => record.TryReport((console, sm, sessionId, executionId, record, obj: Secrets.SecretText.Redact(obj)), static s =>
                        {
                            s.record.Lines?.FlushLocked();
                            s.console.AppendObject(s.obj, s.executionId);
                            if (s.record.Rows is { } rows)
                            {
                                rows.AddLocked(s.obj);
                                return;
                            }
                            _ = s.sm.SendNotificationAsync(ObjectRowFrames.Single(s.sessionId, s.executionId, s.obj));
                        }),
                        error => record.TryReport((console, sm, sessionId, executionId, record, error: Secrets.SecretText.Redact(error)), static s =>
                        {
                            s.record.ErrorReported = true;
                            s.record.FlushHeldLocked();
                            s.console.AppendError(s.error, s.executionId);
                            _ = s.sm.SendNotificationAsync(JsonRpcProtocol.SerializeNotification("sm.error", new
                            {
                                s.sessionId,
                                s.executionId,
                                s.error
                            }));
                        }),
                        execCts.Token,
                        syncCwd: cwd,
                        // Sent before sm.complete (SettleAsync follows this call), after every row the command
                        // emitted: the strip is drawn over a result the client already has. A translated line's stages
                        // are named as typed here, where both lines are known; Notification redacts the names.
                        onXray: xray
                            ? report => record.TryReport((sm, sessionId, executionId, record,
                                report: translated is null ? report : report.NamedAsTyped(line)), static s =>
                            {
                                s.record.FlushHeldLocked();
                                _ = s.sm.SendNotificationAsync(XrayCapture.Notification(s.sessionId, s.executionId, s.report));
                            })
                            : null,
                        // A hosted runspace runs it under this id, so a successor can find it after an upgrade.
                        executionId: executionId,
                        prompts: prompts ? PromptsFor(sm, sessionId, executionId, record) : null,
                        // Bash mode is judged by bash's status, not PowerShell's $? (BashExitStatus).
                        bashMode: lineIsBash,
                        historyLine: command,
                        listingRows: listingRows);
                }
                finally
                {
                    record.MarkEnded();
                    _runningExecutionBySession.TryRemove(
                        new KeyValuePair<string, string>(sessionId, executionId));
                }

                // Ended by its own prompt, however the pipeline came to its end (see the catch below).
                if (record.CancelReason is not null) throw new OperationCanceledException();

                // Real exit code from the runspace (bash mode: bash's status; else $? then $LASTEXITCODE), not a hardcoded 0:
                // a native command that fails nonzero without throwing (e.g. `git push`) must
                // report its actual code, while a successful cmdlet still reports 0. Read before
                // anything else can run on the runspace: the queue runs the next command only
                // after this returns.
                // A `git` command may have switched branch, added a remote, made a worktree:
                // the cached identity for this directory is not to be trusted after it.
                await SettleAsync(sm, record, executionId, sm.LastExitCode,
                    refreshRepo: RepoIdentityCache.IsGitCommand(command));
            }
            catch (Exception ex) when (ex is OperationCanceledException || record.CancelReason is not null)
            {
                // A prompt the user cancelled, or nobody answered, says so; any other cancel carries no error. The prompt
                // records its reason before it ends the pipeline, and that decides: the stop it sent travels on its own,
                // so the pipeline can be over before the engine saw it and then ends as if it had failed.
                await SettleAsync(sm, record, executionId, -1, error: record.CancelReason, cancelled: true);
            }
            catch (Exception ex)
            {
                // The user's own PowerShell error passes through; an internal fault is logged and
                // replaced (security rule 3). The transcript gets the same text as the wire: it is
                // replayed to clients by sm.getHistory.
                await SettleAsync(sm, record, executionId, 1,
                    error: PsRpcHandler.DescribeExecFault("sm.exec", ex), outcome: PsRpcHandler.ExecFaultOutcome(ex));
            }
            finally
            {
                Forget(executionId, record);
            }
        }
        catch (Exception fault)
        {
            // Never let the work item fault unobserved; the drain loop only logs.
            ServerLog.Log($"sm.exec work-item for {sessionId}/{executionId} faulted after dispatch: {fault.GetType().Name}: {fault.Message}");
        }
    }

    /// <summary>
    /// <c>sm.cancel { sessionId?, executionId? }</c> — ALWAYS a definite answer, and an execution it
    /// cancels always gets its <c>sm.complete</c>. The reply is
    /// <c>{ cancelled, executionId, state, exitCode? }</c>:
    /// <list type="bullet">
    /// <item><c>queued</c> — it had not started: it is out of the queue, will never run, and its
    /// <c>sm.complete</c> (<c>exitCode: -1, cancelled: true</c>) has been sent.</item>
    /// <item><c>running</c> — its pipeline has been told to stop; its <c>sm.complete</c>
    /// (<c>cancelled: true</c>) follows when it does, or after <see cref="CancelGrace"/> regardless —
    /// then with <c>abandoned: true</c> and an <c>sm.error</c> saying the session stays busy.</item>
    /// <item><c>completed</c> (<c>cancelled: false</c>, with <c>exitCode</c>) — it had already
    /// finished; the client missed or has not yet seen its <c>sm.complete</c>.</item>
    /// <item><c>not-found</c> (<c>cancelled: false</c>) — this manager has no such execution (or
    /// the manager itself is gone): nothing is running under that id, so the client may settle it.</item>
    /// <item><c>idle</c> (<c>cancelled: false</c>) — an untargeted cancel with nothing running.</item>
    /// </list>
    /// It used to answer <c>{ cancelled: true }</c> whatever happened, including for an id nothing
    /// knew, and a queued execution's completion waited for its turn in the queue — which, behind a
    /// command that would not stop, never came.
    /// </summary>
    private async Task HandleSmCancel(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;
        var executionId = request.GetStringParam("executionId");

        Task Reply(object result) => request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, result, cancellationToken);

        if (!_registry.TryGet(sessionId, out var target))
        {
            // The manager is gone, so nothing runs under it: the definite answer is "not found".
            await Reply(new
            {
                cancelled = false, executionId, state = "not-found",
                daemonInstanceId = SessionServer.InstanceId
            });
            return;
        }

        // Cancelling is destructive to someone's work, so it is guarded as sm.stop is: another
        // live window's manager is refused. Checked against the manager the caller NAMES (or its
        // own default), whichever form of cancel follows.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request,
            target.GuardedBy, cancellationToken)) return;

        if (string.IsNullOrEmpty(executionId))
        {
            // Untargeted: whatever is running now. An sm.exec is cancelled exactly as if named.
            if (_runningExecutionBySession.TryGetValue(sessionId, out var runningId))
            {
                executionId = runningId;
            }
            else
            {
                // Not one of ours (a ps.execute on the same runspace), or nothing at all.
                var busy = target.IsExecuting;
                if (busy) target.Cancel();
                await Reply(new { cancelled = busy, executionId = (string?)null, state = busy ? "running" : "idle" });
                return;
            }
        }

        // An execution belongs to ONE manager: an id submitted to another manager is not found
        // here, so a caller cannot cancel it by naming a manager it may act on.
        if (!_runningExecutions.TryGetValue(executionId, out var record)
            || !string.Equals(record.SessionId, sessionId, StringComparison.Ordinal)
            || record.IsSettled)
        {
            var exitCode = target.Console.CompletionOf(executionId);
            await Reply(exitCode is { } code
                ? new { cancelled = false, executionId, state = "completed", exitCode = (int?)code }
                : new { cancelled = false, executionId, state = "not-found", exitCode = (int?)null });
            return;
        }

        if (record.TryCancelQueued())
        {
            try { await record.Cts.CancelAsync(); }
            catch (ObjectDisposedException) { /* the drain loop took and forgot it meanwhile */ }
            // It will never start (RunExecutionAsync checks TryStart). Out of the queue now, so it
            // stops holding a slot and its bytes — behind a stuck command its turn never comes —
            // and its completion is reported now, not at that turn.
            if (target.ExecQueue.TryRemove(executionId))
                Forget(executionId, record);
            // else: the drain loop has just taken it; it sees the cancel and forgets itself.
            await SettleAsync(target, record, executionId, -1, cancelled: true);
            await Reply(new { cancelled = true, executionId, state = "queued" });
            return;
        }

        // Running. Stop exactly this execution's pipeline (StopRunning).
        await StopRunningAsync(record);
        _ = AbandonIfStillRunningAsync(target, record, executionId);
        await Reply(new { cancelled = true, executionId, state = "running" });
    }

    /// <summary>
    /// Stops a running execution's pipeline through its own token, which the engine (or the runspace host, by
    /// execution id) stops it on. Never <see cref="SessionManagerInstance.Cancel"/>, which stops whatever runs: this
    /// used to call it too, after checking the running id, and the next command could start in between.
    /// </summary>
    private async Task StopRunningAsync(SmExecutionRecord record)
    {
        try { await SendStop(record.Cts); }
        catch (ObjectDisposedException) { /* finished between lookup and cancel */ }
    }

    /// <summary>
    /// The backstop behind a running cancel. PowerShell's Stop cannot interrupt everything — a
    /// blocking .NET call, a native read that ignores the signal — and its <c>Stop()</c> then
    /// blocks until the call returns, so the execution's own completion may be minutes away or
    /// never. After <see cref="CancelGrace"/> the execution is reported finished anyway (cancelled,
    /// abandoned, with <see cref="AbandonedMessage"/>, or its prompt's reason first when that ended
    /// it), so the client's block settles and the user is told why the session is still busy
    /// and how to end it. The command keeps the runspace
    /// until it really ends — there is no safe way to take a runspace back from a pipeline that
    /// will not stop — and whatever it reports after this is dropped (it is settled).
    /// </summary>
    private async Task AbandonIfStillRunningAsync(SessionManagerInstance sm, SmExecutionRecord record,
        string executionId)
    {
        try
        {
            await Task.Delay(CancelGrace);
            await GiveUpAsync(sm, record, executionId);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"cancel watchdog for {executionId} faulted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The bound is over: reports the command as not ended, unless it has. One that ended right at the bound is left to
    /// its own report, which is on its way and says how it ended.
    /// </summary>
    internal async Task GiveUpAsync(SessionManagerInstance sm, SmExecutionRecord record, string executionId)
    {
        if (record.IsSettled) return;
        ServerLog.Log($"cancel: execution {record.SessionId}/{executionId} not reported ended within " +
            $"{CancelGrace.TotalSeconds:0.#}s; given up unless it ends now, session stays busy until it does");
        await SettleAsync(sm, record, executionId, -1,
            error: record.CancelReason is { } reason ? $"{reason} {AbandonedAfterReasonMessage}" : AbandonedMessage,
            cancelled: true, abandoned: true);
    }

    /// <summary>An accepted execution that has not left the registry yet, for tests that force an order.</summary>
    internal SmExecutionRecord? ExecutionOf(string executionId) => _runningExecutions.GetValueOrDefault(executionId);

    private async Task HandleSmGetHistory(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_registry.TryGet(sessionId, out var sm))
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
            executionId = e.ExecutionId,
            // The CLI order (docs/features/cli.md): absent on every entry not run for a CLI.
            consoleSeq = e.ConsoleSeq,
            acceptId = e.AcceptId,
            // The view or command that ran instead of the typed line; absent when the line ran as typed.
            enhanced = e.Enhanced,
        }).ToArray();

        // `recovered` names the cut: entries up to throughSeq came from a transcript a previous
        // daemon wrote, everything after happened here. The client draws the line; without it a
        // recovered command and one run a minute ago are indistinguishable.
        var recovery = sm.Console.Recovery;
        await client.WriteResponseAsync(request.Id, new
        {
            entries,
            // Additive: the highest seq the timeline's caps have evicted (0 = none). The daemon's
            // copy is bounded by count AND bytes (ConsoleHistoryBudget), so a long-lived pane's
            // oldest entries are gone from here; seqs are never reused, so a client keeps what it
            // already has below this and only fills gaps above it.
            evictedThroughSeq = sm.Console.EvictedThroughSeq,
            // Additive: the commands whose output the user cleared (sm.clearOutput), for recall. The output is gone.
            clearedCommands = ConsoleProcess.ClearedCommands(history),
            // Additive: the seq of an older window's last "clear" (sm.markCleared), 0 for none. Entries
            // before it are kept; a current window leaves the executions they make out, except one still running.
            clearedThroughSeq = ConsoleProcess.ViewClearedThroughSeq(history),
            // Additive: outputs an older window cleared one by one (sm.markExecutionsCleared), left out the same way.
            clearedExecutionIds = ConsoleProcess.ClearedExecutionIds(history),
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
    /// The PowerShell commands running now, counted as work a stop would cut off. The ledger records none of them: a command
    /// is not run again by itself, and the block it leaves says that it was cut off and offers its Rerun.
    /// </summary>
    internal IReadOnlyList<Shutdown.LedgerTerminal> RunningWork()
    {
        var rows = new List<Shutdown.LedgerTerminal>();
        foreach (var (executionId, record) in _runningExecutions)
        {
            if (record.IsSettled || record.Command is not { Length: > 0 } command) continue;
            rows.Add(new Shutdown.LedgerTerminal(Shutdown.LedgerKinds.ExecId(executionId), ActivityClassifier.Working, null, command)
            {
                Kind = Shutdown.LedgerKinds.Exec,
                Folder = FolderOf(record),
            });
        }
        return rows;
    }

    /// <summary>The folder a command started in, or for a queued one where its session is. Null on another computer: the path is not one of this host.</summary>
    private string? FolderOf(SmExecutionRecord record) =>
        _registry.TryGet(record.SessionId, out var sm) && !sm.IsElsewhere ? record.CwdBefore ?? sm.Cwd : null;

    /// <summary>
    /// <c>sm.clearOutput { sessionId, processIds, executionIds?, clearing? }</c> — the user cleared finished output, all of
    /// it or the outputs named: it is deleted from the timeline and the transcript (<see cref="ConsoleProcess.ClearOutput"/>)
    /// and every client is told (<c>sm.outputCleared</c>), so no window shows it again. Never a running execution, whatever
    /// is named; <c>clearing</c> is the <c>clear</c> command that asks, which goes with the rest. Answered once the
    /// transcript on disk is rewritten: a success means it cannot come back.
    ///
    /// <para>
    /// Its own method, so a daemon that does not know it refuses, rather than ignoring what it was asked. The ownership
    /// and ordering are those of <c>sm.markCleared</c>: only a caller that names the shell may clear the shell's output.
    /// </para>
    /// </summary>
    private async Task HandleSmClearOutput(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        List<string>? ids = null;
        if (request.GetParam("executionIds") is { ValueKind: not JsonValueKind.Null } && (ids = NamedExecutions(request)) is null)
        {
            await ReplyBadExecutionIdsAsync(client, request, cancellationToken);
            return;
        }
        var clearing = request.GetStringParam("clearing");
        if (clearing?.Length > MaxExecutionIdLength) clearing = null;
        if (await ClearableManagerAsync(client, request, cancellationToken) is not { } sm) return;

        ConsoleProcess.ClearedOutput cleared;
        try
        {
            cleared = sm.Console.ClearOutput(ids, clearing, IsUnfinished);
            await cleared.Persisted.WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ServerLog.Log($"!! sm.clearOutput could not delete from the transcript: {ex.GetType().Name}: {ex.Message}");
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                "The output could not be deleted from the saved history; it may come back when the session server restarts. Clear again to retry.",
                new { reason = "transcript-not-written" }, cancellationToken);
            return;
        }

        if (_clients is not null)
            await SessionServer.NotifyAllBoundedAsync(_clients.Values.ToArray(), JsonRpcProtocol.SerializeNotification("sm.outputCleared", new
            {
                sessionId = sm.Id,
                executionIds = cleared.ExecutionIds,
                all = ids is null,
                running = cleared.Running,
            }), SessionServer.ShutdownNotifyBound);
        await client.ReplyAsync(request, new { cleared = cleared.ExecutionIds.Count }, cancellationToken);
    }

    /// <summary>Sessions this daemon merged into another: a caller that missed the answer asks again and is told so.</summary>
    private readonly ConcurrentDictionary<string, byte> _mergedShells = new(StringComparer.Ordinal);

    /// <summary>
    /// <c>sm.mergeShell { sessionId, into, processIds }</c> — a spare shell of a console (docs/features/cli.md) ends, and its
    /// history joins that of the console's shell on the same machine, <c>into</c>. Only a shell nothing runs in: with
    /// anything live it answers <c>{ merged: false, busy: true }</c> and changes nothing. The history is in the other
    /// shell's transcript before the session stops, so a failure at any point leaves the spare as it was and asking again
    /// goes on. A session that is not here answers <c>found: false</c>, and <c>merged</c> only when this daemon merged it:
    /// after a restart the id is unknown while the shell's history waits in its transcript for a connect. Only a caller
    /// that names the shell and holds both.
    /// </summary>
    private async Task HandleSmMergeShell(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var spareId = request.GetStringParam("sessionId");
        var intoId = request.GetStringParam("into");
        if (string.IsNullOrEmpty(spareId) || string.IsNullOrEmpty(intoId) || spareId == intoId)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "'sessionId' and 'into' must name two sessions", null, cancellationToken);
            return;
        }
        if (!_registry.TryGet(intoId, out var into))
        {
            await ReplySessionManagerNotFoundAsync(client, request, intoId, cancellationToken);
            return;
        }
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, into.GuardedBy, cancellationToken)) return;
        if (!_registry.TryGet(spareId, out _))
        {
            await client.ReplyAsync(request, new { merged = _mergedShells.ContainsKey(spareId), found = false }, cancellationToken);
            return;
        }
        if (await ClearableManagerAsync(client, request, cancellationToken) is not { } spare) return;

        // Both locks, so that neither shell is closed while the history is between them. Always in the same order: two merges
        // the other way round would wait for each other.
        var (spareKey, intoKey) = (SessionManagerRegistry.LockKeyOf(spare), SessionManagerRegistry.LockKeyOf(into));
        var spareFirst = string.CompareOrdinal(spareKey, intoKey) < 0;
        using var firstLock = await _registry.EnterKeyLockAsync(spareFirst ? spareKey : intoKey, cancellationToken);
        using var secondLock = spareKey == intoKey ? null : await _registry.EnterKeyLockAsync(spareFirst ? intoKey : spareKey, cancellationToken);
        // Asked again under the locks: another window can have attached, or ended either, meanwhile.
        if (!_registry.TryGet(intoId, out var target) || !ReferenceEquals(target, into) || into.IsStopping)
        {
            await ReplySessionManagerNotFoundAsync(client, request, intoId, cancellationToken);
            return;
        }
        if (!_registry.TryGet(spareId, out var current) || !ReferenceEquals(current, spare))
        {
            await client.ReplyAsync(request, new { merged = _mergedShells.ContainsKey(spareId), found = false }, cancellationToken);
            return;
        }
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, spare.GuardedBy, cancellationToken)) return;
        if (!spare.HasLiveWork)
        {
            try { await into.Console.AbsorbAsync(spare.Console); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ServerLog.Log($"!! sm.mergeShell could not save the merged history: {ex.GetType().Name}: {ex.Message}");
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                    "The shell's history could not be saved with the console's; the shell is kept", new { reason = "transcript-not-written" }, cancellationToken);
                return;
            }
        }
        // After the write, which takes time: work that started meanwhile keeps the shell.
        if (spare.HasLiveWork || !spare.TryCloseAdmissionUnlessSpawning(_ => true))
        {
            await client.ReplyAsync(request, new { merged = false, busy = true }, cancellationToken);
            return;
        }
        // Its transcript goes only when all of it was taken over; an archived part is on disk alone, and stays there.
        var stop = spare.Console.HoldsAll ? StopRequest.From(request) : StopRequest.Naming([]);
        if (spare.IndexKey is { } retentionKey) ShellRetention.Forget(retentionKey);
        try { await StopAndForgetAsync(spare, stop, cancellationToken, releaseKeyLock: () => { firstLock.Release(); secondLock?.Release(); }); }
        finally { if (!_registry.TryGet(spareId, out _)) ForgetSessionState(spareId); }
        _mergedShells.TryAdd(spareId, 0);
        await client.ReplyAsync(request, new { merged = true, found = true }, cancellationToken);
    }

    /// <summary>
    /// <c>sm.markCleared { sessionId, processIds }</c> — an older window's "clear" (a current one sends
    /// <c>sm.clearOutput</c>), which told its user nothing was deleted, and so deletes nothing. Draws a line under the console timeline
    /// (<see cref="ConsoleProcess.MarkViewCleared"/>) that <c>sm.getHistory</c> reports as
    /// <c>clearedThroughSeq</c>, so a reload leaves out what lies above it. Answers <c>{ throughSeq }</c>, the marker's seq.
    ///
    /// <para>
    /// Ordering: an <c>sm.*</c> request naming a session rides that session's chain
    /// (<c>DispatchOrdering.KeyFor</c>), so the line falls between the execs submitted around it.
    /// Ownership: the rule <c>sm.exec</c> applies — it writes to the session's timeline.
    /// </para>
    /// </summary>
    private Task HandleSmMarkCleared(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
        => MarkClearedAsync(client, request, console => console.MarkViewCleared(), cancellationToken);

    /// <summary>The most executions one <c>sm.markExecutionsCleared</c> may name, and the longest id.</summary>
    internal const int MaxClearedExecutions = 1000, MaxExecutionIdLength = 128;

    /// <summary>
    /// <c>sm.markExecutionsCleared { sessionId, processIds, executionIds }</c> — single outputs cleared from the view
    /// (<see cref="ConsoleProcess.MarkExecutionsCleared"/>), reported by <c>sm.getHistory</c> as
    /// <c>clearedExecutionIds</c>. A method of its own, not a parameter of <c>sm.markCleared</c>: a daemon that does not
    /// know the parameter would ignore it and fold the whole view. Same ownership and ordering rules.
    /// </summary>
    private async Task HandleSmMarkExecutionsCleared(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (NamedExecutions(request) is not { } ids)
        {
            await ReplyBadExecutionIdsAsync(client, request, cancellationToken);
            return;
        }
        await MarkClearedAsync(client, request, console => console.MarkExecutionsCleared(ids), cancellationToken);
    }

    /// <summary>The executions a request names in <c>executionIds</c>, or null when that is not a list of 1 to <see cref="MaxClearedExecutions"/> ids.</summary>
    private static List<string>? NamedExecutions(JsonRpcRequest request)
    {
        var ids = new List<string>();
        var valid = request.GetParam("executionIds") is { ValueKind: JsonValueKind.Array } named
            && named.GetArrayLength() is > 0 and <= MaxClearedExecutions
            && named.EnumerateArray().All(e =>
            {
                if (e.ValueKind != JsonValueKind.String || e.GetString() is not { Length: > 0 and <= MaxExecutionIdLength } id) return false;
                ids.Add(id);
                return true;
            });
        return valid ? ids : null;
    }

    private static Task ReplyBadExecutionIdsAsync(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            $"'executionIds' must name 1 to {MaxClearedExecutions} executions", null, cancellationToken);

    private async Task MarkClearedAsync(ServerClient client, JsonRpcRequest request,
        Func<ConsoleProcess, HistoryEntryModel> mark, CancellationToken cancellationToken)
    {
        if (await ClearableManagerAsync(client, request, cancellationToken) is not { } sm) return;
        var marker = mark(sm.Console);
        await client.ReplyAsync(request, new { throughSeq = marker.Seq }, cancellationToken);
    }

    /// <summary>The session manager whose output this caller may clear; null once the refusal has been sent.</summary>
    private async Task<SessionManagerInstance?> ClearableManagerAsync(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_registry.TryGet(sessionId, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, sessionId, cancellationToken);
            return null;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(client, request,
            sm.GuardedBy, cancellationToken)) return null;

        // The console timeline is the SHELL's — one per manager — and a manager is not one terminal:
        // a tmux pane rides its leader's manager, a docked or moved terminal the one it was born in.
        // The caller names what is its own exactly as a stop does (StopRequest: `processIds` carrying
        // the shell's session key, or `allProcesses`). A clear of another tab's timeline would take that
        // tab's output, so a request that does not name the shell is refused and nothing changes.
        if (!StopRequest.From(request).NamesShell(sm))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "This history belongs to a shell the request did not name; nothing was cleared",
                new { reason = "shell-not-named", sessionManagerId = sm.Id }, cancellationToken);
            return null;
        }
        return sm;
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

        if (!_registry.TryGet(sessionManagerId, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, sessionManagerId, cancellationToken);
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
            shellEnvironment = ShellEnvironmentReport(config),
            cwd = info.Cwd
        }, cancellationToken);
    }

    /// <summary>
    /// Whether this session got the user's shell environment, in the shape the GUI reads
    /// (<c>sm.connect</c>, <c>sm.get-env</c>). <c>pending</c> is not a failure: the probe is still
    /// running and its answer reaches the session's children when it lands.
    /// </summary>
    private static object ShellEnvironmentReport(ShellConfig config) => new
    {
        status = config.ShellEnvironmentStatus switch
        {
            UserShellEnvironment.Status.Ready => "ready",
            UserShellEnvironment.Status.Failed => "failed",
            UserShellEnvironment.Status.Pending => "pending",
            _ => "not-applicable",
        },
        shell = config.LoginShell,
        failure = config.ShellEnvironmentFailure,
    };

        private async Task HandleSmListProcesses(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId") ?? client.Id;

        if (!_registry.TryGet(sessionId, out var sm))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        if (RetryLeft is { } retry) await retry(cancellationToken);
        if (Ledger is { } ledger) await ledger.WhenGoneAsync(request.GetParam("resumeFor"), cancellationToken);
        var left = LeftRunning?.Invoke() ?? LeftTerminals.None; // before the processes (SessionServer.LeftRunning)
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
        var now = DateTime.UtcNow;
        foreach (var managed in sm.GetAllProcesses())
        {
            processes.Add(new
            {
                id = managed.Model.Id,
                kind = managed.Model.Kind.ToString().ToLowerInvariant(),
                state = managed.Model.State.ToString().ToLowerInvariant(),
                name = managed.Model.Name,
                // Activity rides the list the GUI already polls (and forwards verbatim), so a hidden
                // pane's "needs input" needs no second request. Absent from an older daemon.
                lastOutputAt = managed.LastOutputAt?.ToString("O"),
                activity = ProcessRpcHandler.ActivityWire(managed, now),
                // B11: a pipes process's (a /claude chat's) turn state. A snapshot reads fields
                // under a lock that is never held across I/O, so this list answers at once even
                // while that process's stdin write is blocked. Absent for a PTY.
                turnState = managed.Turns?.Snapshot().ToWire(),
                secretNames = managed.SecretNames.Count > 0 ? managed.SecretNames : null,
                secretsWithheld = managed.SecretsWithheld.Count > 0 ? managed.SecretsWithheld : null,
                // OSC 1337 SetUserVar as the daemon keeps it (UserVarMap); absent when none.
                userVars = managed.UserVars(),
            });
        }

        var continuable = Shutdown.LostWorkAnswer.For(request.GetParam("resumeFor"), Ledger, RestartRecord);
        // See ProcessRpcHandler.HandleProcessList: the instance id rides on the LIST so a client
        // can tell "this session exited" from "the daemon that owned it restarted" without a
        // second, non-atomic health round trip.
        await client.WriteResponseAsync(request.Id,
            new
            {
                processes, stillRunning = StillRunningWire(left), daemonInstanceId = SessionServer.InstanceId, predecessorInstanceIds = SessionServer.PredecessorInstanceIds,
                keptTranscripts = KeptPipesTranscripts(request, left),
                // Of what is not running here, the ones that went with the PTY host: losses, never exits.
                lostWithHost = PtyHost.LostWithHost.Wire(),
                // OSC 7577: recorded terminals whose program said how to resume it (ProgramResumeStore).
                resumable = await ProgramResumeStore.ResumableAsync(_transcripts, request.GetParam("resumeFor"), cancellationToken),
                // Recorded terminals a stop or replace cut off, and what comes back by itself (Shutdown.ShutdownLedger).
                continuable,
                ended = await EndedAsync(request.GetParam("resumeFor"), sm, continuable, cancellationToken),
            },
            cancellationToken);
    }

    internal const int MaxTranscriptsFor = 256;

    /// <summary>
    /// <c>transcriptsFor</c>: of the pipes process ids a client recorded, those whose transcript this
    /// daemon still holds. A pipes chat (/claude) that EXITED keeps its transcript — only the user's
    /// Close (<c>process.transcript {forget}</c>) or kill deletes it — so restore reopens it read-only
    /// instead of forgetting it, the same verdict the ACP journal gives
    /// (<c>transcriptKept</c>). Null when not asked; bounded at <see cref="MaxTranscriptsFor"/> ids.
    /// <para>One a crash left running (<paramref name="left"/>) has a transcript too and is not among them: opened
    /// read-only it would offer to resume, beside the process that still writes the conversation.</para>
    /// </summary>
    private List<string>? KeptPipesTranscripts(JsonRpcRequest request, LeftTerminals left)
    {
        if (_transcripts is not { } store) return null;
        if (request.Params is not { ValueKind: JsonValueKind.Object } p
            || !p.TryGetProperty("transcriptsFor", out var asked)
            || asked.ValueKind != JsonValueKind.Array) return null;
        var kept = new List<string>();
        if (left.Unnamed) return kept; // some process still runs and it is not known which; a chat is never on another computer
        var seen = 0;
        foreach (var el in asked.EnumerateArray())
        {
            if (++seen > MaxTranscriptsFor) break;
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= 256 } id) continue;
            if (!left.StillRunning.Contains(id) && ChatRecord.OfClaude(store, id).Exists) kept.Add(id);
        }
        return kept;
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

        var result = await StopAsync(new SmStopSelector(key, id, processId,
                LegacyOnly: request.GetParam("legacyOnly") is { ValueKind: JsonValueKind.True }),
            StopRequest.From(request), holder => OwnershipGuard.MayAct(holder, client, request), ct, caller: client);
        if (result.RefusedHolder is { } holder)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                OwnershipGuard.IsUserHeld(holder, client) ? OwnershipGuard.UserHeldMessage : OwnershipGuard.RefusedMessage,
                OwnershipGuard.HolderData(holder, client), ct);
            return;
        }
        if (result.Invalid is { } invalid)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, invalid, ct);
            return;
        }
        object reply = processId is not null ? new { stopped = true, found = result.Found }
            : result.Retained ? new
            {
                stopped = true, found = true, retained = true,
                keptProcessIds = result.KeptProcessIds, shellKept = result.ShellKept
            }
            : new { stopped = true, found = result.Found, keylessSessionsPresent = result.KeylessSessionsPresent };
        await client.WriteResponseAsync(request.Id, reply, ct);
    }

    /// <summary>
    /// The body of <c>sm.stop</c>, for every caller that stops by key, manager id or process id:
    /// the RPC, and <c>desktop.shutdown</c> (<see cref="DesktopWorkStop"/>), which stops a
    /// desktop's recorded work through exactly this path rather than a copy of it.
    /// <paramref name="mayAct"/> answers the ownership question for a live holder
    /// (<see cref="OwnershipGuard"/>); a refusal comes back as <see cref="SmStopResult.RefusedHolder"/>.
    /// With a <paramref name="caller"/> the terminals it names are asked about too (<see cref="SessionManagerStopRule.UserHolding"/>).
    /// </summary>
    /// <summary>The processes in <paramref name="named"/> count as closed until this is disposed, whichever manager holds them.</summary>
    internal ClosingMarks MarkClosing(IEnumerable<string> named) => new(_registry.Managers.Values, named.ToHashSet(StringComparer.Ordinal));

    /// <summary>Whether this daemon holds what <paramref name="selector"/> names — no side effects.</summary>
    internal bool Holds(SmStopSelector selector)
    {
        if (selector.ProcessId is { } processId)
            return _registry.Managers.Values.Any(sm => sm.GetProcess(processId) is not null);
        if (selector.SessionKey is { } key)
            return _registry.TryGetIndexed(SessionManagerRegistry.IndexKeyFor(key, null), out _);
        return selector.SessionManagerId is { } id && _registry.TryGet(id, out _);
    }

    /// <summary>Whether <paramref name="processId"/> is a process here whose program has not ended.</summary>
    internal bool Runs(string processId)
        => _registry.Managers.Values.Any(sm => sm.GetProcess(processId) is { HasEnded: false });

    internal async Task<SmStopResult> StopAsync(SmStopSelector selector, StopRequest stop,
        Func<string?, bool> mayAct, CancellationToken ct, ServerClient? caller = null)
    {
        var (key, id, processId, legacyOnly) = selector;
        if (processId is not null)
        {
            var process = _registry.Managers.Values.Select(sm => sm.GetProcess(processId)).FirstOrDefault(p => p is not null);
            if (process is not null)
            {
                var guardedBy = process.GuardedBy;
                if (!mayAct(guardedBy)) return SmStopResult.Refused(guardedBy!);
                await process.StopAsync(ct);
                await process.DeleteTranscriptAsync(ct);
            }
            else if (_transcripts is { } store)
                await ChatRecord.OfClaude(store, processId).DeleteAsync(ct);
            return new SmStopResult(Found: process is not null);
        }

        // The key's lock, shared with sm.connect across clients: a stop cannot miss a manager
        // still being built under the same persisted key, and its transcript delete cannot land
        // beside a connect that has just bound that transcript. Taken through the registry, which
        // re-checks the lock is still the current one (this site used to skip that). An explicit
        // id that names nothing needs no lock: there is no key to race on.
        SessionManagerInstance? named = null;
        var lockKey = key is not null ? SessionManagerRegistry.IndexKeyFor(key, null)
            : _registry.TryGet(id!, out named) ? SessionManagerRegistry.LockKeyOf(named) : null;
        if (key is not null) _registry.TryGetIndexed(lockKey!, out named);
        // Not for a stop that is refused below: it must not end what another window has begun.
        using var ahead = named is { WaitingFor: not null } && !legacyOnly && mayAct(named.GuardedBy)
            && (caller is null || SessionManagerStopRule.UserHolding(named, stop, caller) is null) ? named.GiveUpConnecting() : null;
        using var keyLock = lockKey is null ? null : await _registry.EnterKeyLockAsync(lockKey, ct);
        string? stoppedId = null;
        try
        {
            SessionManagerInstance? sm = null;
            if (key is not null) _registry.TryGetIndexed(lockKey!, out sm);
            else _registry.TryGet(id!, out sm);
            var found = sm is not null;
            var legacyKey = sm?.IndexKey;
            if (legacyOnly && sm is not null
                && (legacyKey is null || !legacyKey.StartsWith("uri:", StringComparison.Ordinal)
                    || !_registry.IsIndexedAs(legacyKey, sm.Id)))
                return new SmStopResult(Found: true, Invalid: "The live binding is not a current legacy session");
            if (sm is not null)
            {
                var holder = sm.GuardedBy;
                if (!mayAct(holder)) return SmStopResult.Refused(holder!);
                if (caller is not null && SessionManagerStopRule.UserHolding(sm, stop, caller) is { } window)
                    return SmStopResult.Refused(window);
                using var closing = new ClosingMarks([sm], stop.Named);
                var outcome = await SessionManagerStopRule.ApplyAsync(sm, stop, ct);
                // Decided before forgetting anything: a loss recorded for the shell is news no
                // longer only once the user has ended that shell.
                if (!outcome.ShellKept && sm.IndexKey is { } retentionKey) ShellRetention.Forget(retentionKey);
                if (!outcome.Whole)
                    return new SmStopResult(Found: true, Retained: true,
                        KeptProcessIds: outcome.KeptProcessIds, ShellKept: outcome.ShellKept) { Starting = outcome.Starting };
                await StopAndForgetAsync(sm, stop, ct, releaseKeyLock: () => keyLock?.Release());
                stoppedId = sm.Id;
            }
            else if (key is not null && stop.NamesShell(key, null))
            {
                // No live manager: the key's console history is the shell's record, deleted only
                // when the caller named that shell (or everything) — never as a side effect.
                ShellRetention.Forget(lockKey!);
                RemoteLedger?.Forget(lockKey!);
                if (_transcripts is { } store)
                    await store.DeleteAsync(ConsoleProcess.TranscriptKind, lockKey!, ct);
            }
            // A layout with no live GUI id cannot attribute an old URI-keyed manager. Report
            // that ambiguity without stopping it or pretending the missing process key owns it.
            var keylessSessionsPresent = key is not null && !found && _registry.Managers.Values.Any(manager =>
                manager.IndexKey?.StartsWith("uri:", StringComparison.Ordinal) == true);
            return new SmStopResult(Found: found, KeylessSessionsPresent: keylessSessionsPresent);
        }
        finally
        {
            if (stoppedId is not null) ForgetSessionState(stoppedId);
        }
    }

    /// <param name="releaseKeyLock">
    /// Lets the caller's key lock go once the manager refuses new work (see the body).
    /// </param>
    private async Task StopAndForgetAsync(SessionManagerInstance sm, StopRequest stop, CancellationToken ct,
        Action? releaseKeyLock = null)
    {
        if (_failedStops.ContainsKey(sm.Id))
            ServerLog.Log($"sm stop: retrying a stop whose dispose failed earlier: {sm.Id[..Math.Min(8, sm.Id.Length)]}");
        // Start the stop so admission closes (_stopping) synchronously, then let the caller drop
        // the key's lock. A pipeline that ignores cancellation waits out the bounded exec-gate
        // timeout; holding the lock across that would hold connects for the key, which are
        // answered "stopping" at once instead — the manager stays indexed until it is forgotten
        // below, so no connect can build a replacement (and bind its transcript) before the
        // delete below has landed.
        var stopTask = sm.StopAsync(ct);
        releaseKeyLock?.Invoke();
        await stopTask;
        // The stop ended the remote session with the rest: a server started later must not look for it.
        if (sm.Remote is not null && sm.IndexKey is { } remoteKey) RemoteLedger?.Forget(remoteKey);
        // The stop gave the runspace up because a pipeline would not release it. Queued commands
        // have already failed themselves; the stuck one is still "running" here unless an
        // sm.cancel already reported it abandoned. Settle it now, while the manager can still
        // notify, or its pane stays at "Running..." after the session is gone.
        if (sm.RunspaceAbandoned)
        {
            foreach (var (executionId, record) in _runningExecutions)
            {
                if (!string.Equals(record.SessionId, sm.Id, StringComparison.Ordinal)) continue;
                if (!record.IsSettled)
                    await SettleAsync(sm, record, executionId, -1,
                        error: record.CancelReason is { } reason ? $"{reason} {StoppedWhileStuckMessage}" : StoppedWhileStuckMessage,
                        cancelled: true, abandoned: true);
                // Refused when it ended just now, after the stop had given it up: cancelled by the stop, and nothing left
                // behind. Reported here, because the manager its own report would go through is about to be disposed. Not
                // asked first whether it is reported: a report that is being made is waited for, or it would be lost too.
                await SettleAsync(sm, record, executionId, -1, error: record.CancelReason ?? StoppedMessage, cancelled: true);
                // Its pipeline may never return, and only that return used to drop these: the
                // manager is being forgotten, so nothing will look the execution up again. By
                // value, so a racing finally that already removed them is a no-op. The CTS is
                // left to that finally (Forget) — the stuck pipeline may still hold its token.
                _runningExecutions.TryRemove(new KeyValuePair<string, SmExecutionRecord>(executionId, record));
                _runningExecutionBySession.TryRemove(new KeyValuePair<string, string>(sm.Id, executionId));
            }
        }
        // Stopped-but-delete-pending stays indexed and rejects new work. A rejected OR failed
        // delete (awaited, so a locked file is an error and not a log line) therefore leaves the
        // manager indexed for a retry, instead of forgetting it while its files stay on disk.
        // Only what the caller named: an exited process it did not name, or a shell it did not
        // name (an idle keyless one the rule let go), keeps its record (SessionManagerStopRule).
        await sm.DeleteProcessTranscriptsAsync(stop.NamesProcess, ct);
        if (sm.IndexKey is { } indexKey && stop.NamesShell(sm) && _transcripts is { } store)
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
        _registry.TryRemove(sm);
    }

    /// <summary>
    /// <c>sm.disconnect { sessionManagerId }</c> — ends the session: stops and forgets the manager.
    /// Idempotent: a manager this daemon does not know (it restarted, or the manager was already
    /// stopped or swept) answers <c>{ disconnected: true, found: false }</c>, not an error. The GUI
    /// keeps a manager registered until its disconnect succeeds, so an error here left a dead id
    /// listed and emitting state forever after a daemon restart, and closing it failed every time.
    /// </summary>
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

        Task ReplyAsync(bool found) => client.WriteResponseAsync(request.Id, new
        {
            disconnected = true,
            found,
            daemonInstanceId = SessionServer.InstanceId
        }, cancellationToken);

        if (!_registry.TryGet(sessionManagerId, out var sm))
        {
            await ReplyAsync(found: false);
            return;
        }

        // Not for a disconnect that is refused below: it must not end what another window has begun.
        using var ahead = sm.WaitingFor is not null && OwnershipGuard.MayAct(sm.GuardedBy, client, request)
            && SessionManagerStopRule.UserHolding(sm, StopRequest.From(request), client) is null ? sm.GiveUpConnecting() : null;
        using var keyLock = await _registry.EnterKeyLockAsync(
            SessionManagerRegistry.LockKeyOf(sm), cancellationToken);
        var stopped = false;
        try
        {
            if (_registry.TryGet(sessionManagerId, out var current) && ReferenceEquals(current, sm))
            {
                // Destructive exactly as sm.stop is, so guarded exactly as sm.stop is: a manager
                // another live window holds is refused (its holder id in the error data, for an
                // informed `force`); a DETACHED one has no holder and stays stoppable by anyone.
                // Checked under the key lock so a reattach cannot slip in between.
                var stop = StopRequest.From(request);
                if (await OwnershipGuard.RefuseIfForeignAsync(client, request, sm.GuardedBy, cancellationToken)
                    || await OwnershipGuard.RefuseIfForeignAsync(client, request,
                        SessionManagerStopRule.UserHolding(sm, stop, client), cancellationToken)) return;
                using var closing = new ClosingMarks([sm], stop.Named);
                var outcome = await SessionManagerStopRule.ApplyAsync(sm, stop, cancellationToken);
                if (!outcome.ShellKept && sm.IndexKey is { } retentionKey) ShellRetention.Forget(retentionKey);
                if (!outcome.Whole)
                {
                    await client.WriteResponseAsync(request.Id, new
                    {
                        disconnected = true,
                        found = true,
                        retained = true,
                        keptProcessIds = outcome.KeptProcessIds,
                        shellKept = outcome.ShellKept,
                        daemonInstanceId = SessionServer.InstanceId
                    }, cancellationToken);
                    return;
                }
                await StopAndForgetAsync(sm, stop, cancellationToken, releaseKeyLock: keyLock.Release);
                stopped = true;
            }
            await ReplyAsync(found: stopped);
        }
        finally
        {
            if (stopped) ForgetSessionState(sessionManagerId);
        }
    }

    /// <summary>
    /// Drops the per-manager bookkeeping this handler keeps outside the manager itself: the
    /// failed-stop record. (The key lock retires itself when its last lease ends with nothing
    /// indexed under the key — <see cref="SessionManagerRegistry"/>; the command queue and the
    /// job-event wiring live on the manager and go with it.) Called on the success paths of
    /// <c>sm.disconnect</c> / <c>sm.stop</c> and by the abandonment sweep after it disposes a
    /// manager. Idempotent, and safe for an unknown id.
    /// </summary>
    public void ForgetSessionState(string sessionManagerId)
    {
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        _failedStops.TryRemove(sessionManagerId, out _);
    }

    /// <summary>Test seam: sizes of the per-manager state that must not grow without bound.</summary>
    internal (int ConnectGates, int FailedStops) StateCountsForTest
        => (_registry.KeyLockCount, _failedStops.Count);

    /// <summary>sm.exec executions registered (queued or running), for <c>health</c>.</summary>
    internal int TrackedExecutionCount => _runningExecutions.Count;

    private static readonly SmartCd.SmartCdPowerShellService SmartCdDisplay = new();

    /// <summary>A manager whose shell is another host's (PowerShell remoting, Mosh) is not this daemon's to complete for.</summary>
    private static bool RunsOnThisHost(SessionManagerInstance sm) => !sm.IsElsewhere;

    private async Task HandleSmGetCompletions(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId") ?? client.Id;
        var input = request.GetStringParam("input") ?? "";
        var cursorPosition = GetIntParam(request, "cursorPosition") ?? input.Length;

        if (!_registry.TryGet(sessionManagerId, out var sm))
        {
            await client.WriteResponseAsync(request.Id, new { result = (object?)null },
                cancellationToken);
            return;
        }

        // The smart cd's frecency matches for a cd / z argument (SmartCdCompletions): answered by the daemon beside the
        // runspace's completion, never behind it — so they are offered while a command holds the runspace too.
        var smartCd = SmartCd.SmartCdEngine.Current is { Enabled: true } engine && RunsOnThisHost(sm)
            && SmartCd.SmartCdCompletions.Parse(input, cursorPosition) is { } smartRequest
            ? (Request: smartRequest,
                Items: SmartCd.SmartCdCompletions.ItemsAsync(engine, smartRequest, sm.Cwd, SmartCdDisplay, cancellationToken),
                Above: SmartCd.SmartCdCompletions.AboveItemsAsync(engine, smartRequest, sm.Cwd, SmartCdDisplay, cancellationToken))
            : ((SmartCd.SmartCdCompletions.Request Request, Task<List<BeagleTerm.PowerShell.Types.TabCompletionItem>> Items,
                Task<List<BeagleTerm.PowerShell.Types.TabCompletionItem>> Above)?)null;

        // A bash-mode path is bash's to complete (BashModeCompletion): escaped names, ~, a trailing / on directories.
        // Answered from the session's cwd on this host without the runspace, so it is offered while a command runs too.
        // Any other word (a command name, a flag, a variable) goes to the runspace as in PowerShell mode.
        object? result = null;
        var bashPath = request.GetParam("bashMode")?.ValueKind == JsonValueKind.True && RunsOnThisHost(sm)
            ? BashModeCompletion.TryComplete(input, cursorPosition, sm.Cwd, BashModeCompletion.HomeFor(sm.Env.Get("HOME")))
            : (false, null);
        if (bashPath.Handled)
        {
            result = bashPath.Result;
        }
        else
        {
            // Run completions on a thread pool thread to avoid blocking the RPC handler
            result = await Task.Run(() =>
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
        }

        if (smartCd is { } frecency && result is null or BeagleTerm.PowerShell.Types.TabCompletionResult)
            result = SmartCd.SmartCdCompletions.Merge(frecency.Request, await frecency.Items.ConfigureAwait(false),
                result as BeagleTerm.PowerShell.Types.TabCompletionResult, await frecency.Above.ConfigureAwait(false));

        await client.WriteResponseAsync(request.Id, new { result }, cancellationToken);
    }

    /// <summary>
    /// <c>sm.historySearch</c>: one step of a command bar's history search over the session's history
    /// (<see cref="SessionCommandHistory"/>), decided by ps-bash's <see cref="PsBash.Core.HistorySearch"/> — the same
    /// search the ps-bash line editor runs, so the bar and the shell find the same entry for the same keys.
    /// <c>{ sessionId, mode: "prefix" | "reverse", query, from?, direction?: "backward" | "forward", shown? }</c> →
    /// <c>{ count, match: { index, command, matchStart } | null }</c>. <c>from</c> is an index into the list
    /// (<c>count</c>, the default, is the blank line past the newest entry); the caller passes back the match's index to
    /// go on from it. Read-only, on the manager's chain so it sees every line sent before it.
    /// </summary>
    internal const string HistorySearchMethod = "sm.historySearch";

    /// <summary>The longest query a search takes: a line, not a document.</summary>
    internal const int MaxHistoryQueryChars = 4096;

    private async Task HandleSmHistorySearch(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionId") ?? request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId) || !_registry.TryGet(sessionManagerId, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, sessionManagerId ?? "", cancellationToken);
            return;
        }
        var mode = request.GetStringParam("mode");
        if (mode is not ("prefix" or "reverse"))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "mode must be 'prefix' or 'reverse'", cancellationToken);
            return;
        }
        var query = request.GetStringParam("query") ?? "";
        var shown = request.GetStringParam("shown");
        if (query.Length > MaxHistoryQueryChars || shown?.Length > MaxHistoryQueryChars * 16)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "query too long", cancellationToken);
            return;
        }

        var history = sm.CommandHistory.Snapshot();
        var from = GetIntParam(request, "from") ?? history.Length;
        var match = mode == "prefix"
            ? PsBash.Core.HistorySearch.Prefix(history, query, from,
                request.GetStringParam("direction") == "forward" ? PsBash.Core.HistoryDirection.Forward : PsBash.Core.HistoryDirection.Backward,
                shown)
            : PsBash.Core.HistorySearch.Reverse(history, query, from, shown);
        await client.WriteResponseAsync(request.Id, new
        {
            count = history.Length,
            match = match is null ? null : new { index = match.Index, command = match.Command, matchStart = match.MatchStart },
        }, cancellationToken);
    }

    private async Task HandleSmCommandHelp(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId") ?? client.Id;
        var input = request.GetStringParam("input") ?? "";
        var cursorPosition = GetIntParam(request, "cursorPosition") ?? input.Length;

        if (!_registry.TryGet(sessionManagerId, out var sm))
        {
            await client.WriteResponseAsync(request.Id, new CommandHelpAtCursor(), cancellationToken);
            return;
        }

        CommandHelpAtCursor help;
        try
        {
            help = await Task.Run(() => sm.GetCommandHelp(input, cursorPosition, cancellationToken), cancellationToken);
        }
        catch (RunspaceBusyException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                RunspaceBusyException.UserMessage, cancellationToken);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A popup is advisory: a command whose metadata cannot be read gets no popup, never an
            // error that would leak a parser's or a module's internals.
            help = new CommandHelpAtCursor();
        }

        await client.WriteResponseAsync(request.Id, help, cancellationToken);
    }

    /// <summary>
    /// How <c>sm.getChildren</c> reads a folder: the session's own read. Tests replace it to make the read fail as a
    /// runspace host can (busy, an answer too large to send) without building a runspace and a folder of that size.
    /// </summary>
    internal Func<SessionManagerInstance, string, string?, object> ReadChildren { get; set; } = static (sm, path, rows) => sm.GetChildren(path, rows);

    private async Task HandleSmGetChildren(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId") ?? client.Id;
        var path = request.GetStringParam("path");
        // A file tree's expansion asks for trimmed rows (ListingRows); any other value is a full row.
        var rows = request.GetStringParam("rows") == ListingRows.Listing ? ListingRows.Listing : null;

        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'path' parameter", cancellationToken);
            return;
        }

        if (!_registry.TryGet(sessionManagerId, out var sm))
        {
            await client.WriteResponseAsync(request.Id,
                new { children = Array.Empty<object>() }, cancellationToken);
            return;
        }

        object children;
        try
        {
            children = await Task.Run(() => ReadChildren(sm, path, rows), cancellationToken);
        }
        catch (RunspaceBusyException)
        {
            // "Busy", not the runspace's own concurrency error: the file tree shows this as a
            // retryable state rather than a broken session.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                RunspaceBusyException.UserMessage, cancellationToken);
            return;
        }
        catch (RunspaceAnswerTooLargeException)
        {
            // Named, never scrubbed: the user sees why the folder did not open and what the limit is.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                RunspaceAnswerTooLargeException.UserMessage, new { code = RunspaceHostProtocol.Errors.TooLarge }, cancellationToken);
            return;
        }

        await client.WriteResponseAsync(request.Id, new { children }, cancellationToken);
    }

}
