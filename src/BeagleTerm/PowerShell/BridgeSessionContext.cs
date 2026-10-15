using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.PowerShell;

/// <summary>
/// ISessionContext adapter for bridge-routed sessions (local, workspace, WSL).
/// Each method sends JSON-RPC calls through a shared <see cref="ISessionBridge"/>.
/// The bridge is lazily obtained from the manager on first use.
///
/// File, AI/Copilot, and environment variable operations are delegated to
/// <see cref="BridgeFileContext"/>, <see cref="BridgeAiContext"/>, and
/// <see cref="BridgeEnvContext"/> respectively.
/// </summary>
public sealed class BridgeSessionContext : ISessionContext
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly ISessionBridgeManager _bridgeManager;
    private readonly TransportConfig _config;
    private readonly string _sessionId;

    private readonly SemaphoreSlim _bridgeLock = new(1, 1);
    private readonly string _connectionKey;
    private readonly List<EventHandler<WorkspaceNotificationEventArgs>> _notificationHandlers = [];
    private readonly BridgeFileContext _fileContext;
    private readonly BridgeAiContext _aiContext;
    private readonly BridgeEnvContext _envContext;
    private readonly Utilities.EventSubscriptionTracker _managerSubscriptions = new(message => DiagnosticLog.Log(message));
    private ISessionBridge? _bridge;
    private bool _disposed;

    /// <summary>
    /// True once <see cref="Dispose"/> has run. A holder keyed on this instance (a channel map, a
    /// cache) can be replaced underneath by re-registration; this is how it tells a live context
    /// from one whose notification handlers are already gone.
    /// </summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// Cached session location, with a real invalidation contract rather than a hope.
    ///
    /// <para>
    /// The two halves have different lifetimes, which is why one cache is correct where a plain
    /// "remember the last cwd" was not:
    /// </para>
    /// <list type="bullet">
    /// <item><b>home / platform / shell</b> — fixed for the session's life. Fetched once.</item>
    /// <item><b>cwd</b> — changes at exactly ONE moment: a command completing. The server already
    /// reports it on every such moment (<c>sm.complete</c> and <c>ps.complete</c> both carry
    /// <c>cwd = sm.Cwd</c>), so the cache is push-updated from those notifications and cannot go
    /// stale between them. Nothing else on the host moves a session's directory: a PTY is a
    /// separate process and cannot relocate the runspace.</item>
    /// </list>
    /// <para>
    /// It replaced a field initialised to the literal <c>"~"</c> and refreshed only by
    /// <c>ps.complete</c> — which the terminal's <c>sm:exec</c> path never emits — so for any
    /// session the user actually typed in it held a directory they had since left, or a string
    /// that was not a path at all.
    /// </para>
    /// </summary>
    private SessionLocation _location = new();

    /// <summary>
    /// The connection key used to identify which bridge this session belongs to
    /// (e.g., "user@host:22" for workspace, "Ubuntu" for WSL).
    /// </summary>
    public string ConnectionKey => _connectionKey;

    /// <summary>
    /// Derive the bridge connection key for a transport config. Single source of
    /// truth shared with <see cref="SessionContextManager"/> so a registration can
    /// tell whether an existing session targets the same connection.
    /// </summary>
    public static string ComputeConnectionKey(TransportConfig config) => config.ConnectionKey ?? "unknown";

    public BridgeSessionContext(ISessionBridgeManager bridgeManager, TransportConfig config, string sessionId)
    {
        _bridgeManager = bridgeManager ?? throw new ArgumentNullException(nameof(bridgeManager));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _connectionKey = ComputeConnectionKey(config);

        _fileContext = new BridgeFileContext(GetBridgeAsync, () => WireSessionId, JsonOptions);
        _aiContext = new BridgeAiContext(GetBridgeAsync);
        _envContext = new BridgeEnvContext(GetBridgeAsync, () => WireSessionId);

        // Through the tracker (.claude/rules/event-subscriptions.md): the manager is a singleton
        // that outlives every context, so a missed unsubscribe would keep each disposed context
        // answering reconnects forever.
        _managerSubscriptions.Track(
            () => _bridgeManager.BridgeReconnected += OnBridgeReconnected,
            () => _bridgeManager.BridgeReconnected -= OnBridgeReconnected);

        // Keeps _location.Cwd current. Registered through SubscribeNotifications so it inherits
        // the existing lifecycle: attached when the bridge is first acquired, re-attached on
        // reconnect, and removed in Dispose — no separate bookkeeping, and paired removal keeps
        // it clear of .claude/rules/event-subscriptions.md.
        SubscribeNotifications(OnCwdCarryingNotification);
    }

    /// <summary>
    /// Absorbs the cwd from any notification that reports one for THIS session.
    ///
    /// <para>
    /// Deliberately keyed on the presence of a <c>cwd</c> field rather than on a list of method
    /// names. <c>sm.complete</c> and <c>ps.complete</c> both carry it today; a future completion
    /// notification that also does will update the cache without anyone remembering to add it
    /// here, which is the failure mode that left the old field tracking only one of the two.
    /// </para>
    /// </summary>
    private void OnCwdCarryingNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Params is not { } p) return;
        if (!p.TryGetProperty("cwd", out var cwdEl) || cwdEl.ValueKind != JsonValueKind.String) return;

        // Scope to this session: one bridge carries every session on that host.
        if (p.TryGetProperty("sessionId", out var sidEl)
            && sidEl.GetString() is { } sid
            && sid != WireSessionId)
        {
            return;
        }

        if (cwdEl.GetString() is { Length: > 0 } cwd)
            _location = _location with { Cwd = cwd };
    }

    public string Id => _sessionId;

    /// <summary>
    /// The bridge this context is CURRENTLY bound to, or null when it has not acquired one
    /// yet. Never connects: <see cref="GetBridgeAsync"/> would spin a bridge up, which a
    /// teardown path (closeAllSessions) must not do for a context that never used one.
    /// </summary>
    public ISessionBridge? BoundBridge => _bridge;

    /// <summary>
    /// The id the SESSION SERVER keys this session's state by — its <c>sm.*</c> identity, and the
    /// one the GUI knows sessions by.
    ///
    /// <para>
    /// Two id-spaces name one session. Remote registrations converge them on purpose
    /// (<c>WorkspaceMessageHandler</c> registers under the sessionManagerId), but a local session
    /// is registered under the in-process <c>Session.Id</c>, so <see cref="Id"/> is the session
    /// manager's id for remote sessions and something else for local ones. Callers cannot tell
    /// which they are holding, and the ones that guessed wrong failed silently: a lookup missed
    /// and they fell back to some other session's directory.
    /// </para>
    /// <para>
    /// This is the canonical answer, set once at registration. Anything addressing server-side
    /// session state — <c>sm.get-env</c>, <c>sm.exec</c> — uses THIS, never <see cref="Id"/>.
    /// </para>
    /// </summary>
    public string SessionManagerId { get; internal set; } = string.Empty;

    /// <summary>
    /// The id every <c>ps.*</c> and <c>sm.*</c> RPC must carry.
    ///
    /// <para>
    /// <c>PsRpcHandler</c> and <c>SmRpcHandler</c> are constructed with the SAME
    /// <c>_sessionManagers</c> dictionary, so <c>ps.execute</c> and <c>sm.exec</c> are not two
    /// execution engines — they are one, addressed by two ids. Where the ids agree (remote, which
    /// registers the context under the session-manager id) they drive one runspace and everything
    /// is consistent. Where they disagree (local) <c>ps.*</c> made the server mint a SECOND
    /// SessionManagerInstance with its own runspace: a session that never saw the user's
    /// <c>cd</c>, held its own cwd, and answered user aliases as unknown.
    /// </para>
    /// <para>
    /// That split is the source of the "env context is a separate runspace that never sees cd"
    /// note in CommandInput, of this type's <c>_cwd</c> drift, and of the one-off workaround that
    /// used to live in ResolveCommandAsync. Addressing both families by the canonical id collapses
    /// them onto a single runspace per session.
    /// </para>
    /// </summary>
    private string WireSessionId =>
        string.IsNullOrEmpty(SessionManagerId) ? _sessionId : SessionManagerId;

    public string? Host => FallbackHostname();

    public async Task<int> ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        var bridge = await GetBridgeAsync(cancellationToken);
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Real exit code carried by ps.complete (0 until the server reports otherwise).
        var exitCode = 0;

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;

            // Filter by sessionId so concurrent executions on the same bridge don't cross-contaminate
            if (p.TryGetProperty("sessionId", out var sidEl))
            {
                var notifSid = sidEl.GetString();
                // Must match what the REQUEST carried (WireSessionId), not _sessionId: the server
                // echoes back the id it was addressed by. Comparing the other one silently drops
                // every ps.output/ps.complete for a local session and the execution never finishes.
                if (notifSid != WireSessionId)
                {
                    DiagnosticLog.Log($"RemoteSession [{_sessionId[..8]}] ignoring {e.Method} for session {notifSid?[..Math.Min(8, notifSid.Length)]}");
                    return;
                }
            }

            DiagnosticLog.Log($"RemoteSession [{_sessionId[..8]}] received notification: {e.Method}");

            switch (e.Method)
            {
                case "ps.output":
                    if (p.TryGetProperty("output", out var outputEl))
                    {
                        var output = JsonSerializer.Deserialize<OutputBlock>(outputEl.GetRawText(), JsonOptions);
                        if (output != null)
                            onOutput(output);
                    }
                    break;

                case "ps.object":
                    if (p.TryGetProperty("data", out var dataEl))
                    {
                        var obj = JsonSerializer.Deserialize<ObjectData>(dataEl.GetRawText(), JsonOptions);
                        if (obj != null)
                            onObject(obj);
                    }
                    break;

                case "ps.error":
                    if (p.TryGetProperty("error", out var errorEl))
                    {
                        var error = errorEl.GetString() ?? "Unknown remote error";
                        onError(error);
                    }
                    break;

                case "ps.complete":
                    if (p.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String)
                    {
                        var remoteCwd = cwdEl.GetString();
                        if (!string.IsNullOrEmpty(remoteCwd))
                            _location = _location with { Cwd = remoteCwd };
                    }
                    if (p.TryGetProperty("exitCode", out var exitEl) && exitEl.ValueKind == JsonValueKind.Number)
                        exitCode = exitEl.GetInt32();
                    completeTcs.TrySetResult();
                    break;
            }
        }

        // If the bridge drops mid-command (e.g. VPN drop), no ps.complete will ever arrive.
        // Without this, the wait below would block for the full 30-minute timeout while holding
        // the per-session execution-queue slot, so every later command silently produces nothing
        // until the timeout — even after the connection is restored. Fail fast on disconnect.
        void OnDisconnected(object? sender, TransportDisconnectedEventArgs e)
            => completeTcs.TrySetException(
                new IOException($"Connection lost during execution: {e.Reason}"));

        bridge.NotificationReceived += OnNotification;
        bridge.Disconnected += OnDisconnected;

        try
        {
            DiagnosticLog.Log($"RemoteSession [{_sessionId[..8]}] sending ps.execute: {command}");
            var response = await bridge.SendRequestAsync("ps.execute",
                // No cwd. The server applies a client-sent cwd via SyncCwdFromClient ->
                // SetCurrentDirectory, so sending one MOVES the session. That was harmless while
                // ps.* addressed its own phantom runspace; now that both families share one
                // runspace it would relocate the user's real session to whatever this cache last
                // saw — and the cache is only fed by ps.complete, which the terminal's sm:exec
                // path never fires. The runspace already knows where it is.
                new { sessionId = WireSessionId, command }, cancellationToken);
            DiagnosticLog.Log($"RemoteSession [{_sessionId[..8]}] ps.execute response: error={response.IsError}");

            if (response.IsError)
            {
                onError($"Remote ps.execute failed: {response.Error!.Message} (code {response.Error.Code})");
                return exitCode;
            }

            // Wait for ps.complete with 30-minute timeout
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(30));
            timeoutCts.Token.Register(() => completeTcs.TrySetCanceled());

            try
            {
                await completeTcs.Task;
                DiagnosticLog.Log($"RemoteSession [{_sessionId[..8]}] ps.complete received");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                onError("Remote execution timed out");
            }
            catch (IOException ex)
            {
                // Bridge disconnected mid-command — surface it and release the queue slot now
                // instead of waiting out the 30-minute timeout.
                onError(ex.Message);
            }
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
            bridge.Disconnected -= OnDisconnected;
        }

        return exitCode;
    }

    public void Cancel()
    {
        if (_bridge is not { } bridge) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await bridge.SendRequestAsync("ps.cancel", new { sessionId = WireSessionId });
            }
            catch
            {
                // Best-effort cancellation
            }
        });
    }

    public TabCompletionResult? GetCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken = default)
    {
        // Bridge operations are async; block here to match the synchronous interface
        return GetCompletionsInternalAsync(input, cursorPosition, cancellationToken)
            .GetAwaiter().GetResult();
    }

    private async Task<TabCompletionResult?> GetCompletionsInternalAsync(
        string input, int cursorPosition, CancellationToken cancellationToken)
    {
        try
        {
            var bridge = await GetBridgeAsync(cancellationToken);
            var response = await bridge.SendRequestAsync("ps.getCompletions",
                new { sessionId = WireSessionId, input, cursorPosition }, cancellationToken);

            if (!response.IsError && response.Result is { } resultEl
                && resultEl.ValueKind != JsonValueKind.Null)
            {
                return resultEl.Deserialize<TabCompletionResult>(JsonOptions);
            }
        }
        catch
        {
            // Return null on any failure
        }

        return null;
    }

    /// <summary>
    /// The location as currently cached, for the cache's own tests. Not a caller-facing accessor:
    /// callers ask <see cref="GetSessionLocationAsync"/>, which fetches when the cache is
    /// incomplete and whose result carries the host's path dialect, so <c>~</c> is expanded rather
    /// than handed on. The synchronous accessor that used to sit here did neither.
    /// </summary>
    internal SessionLocation CachedLocation => _location;

    public IReadOnlyList<HistoryEntry> GetHistory()
    {
        return GetHistoryInternalAsync().GetAwaiter().GetResult();
    }

    private async Task<IReadOnlyList<HistoryEntry>> GetHistoryInternalAsync()
    {
        try
        {
            var bridge = await GetBridgeAsync();
            var response = await bridge.SendRequestAsync("ps.getHistory",
                new { sessionId = WireSessionId });

            if (!response.IsError && response.Result is { } resultEl
                && resultEl.TryGetProperty("entries", out var entriesEl)
                && entriesEl.ValueKind == JsonValueKind.Array)
            {
                return entriesEl.EnumerateArray()
                    .Select((e, i) => new HistoryEntry
                    {
                        Index = i + 1,
                        Command = e.GetString() ?? "",
                        Timestamp = DateTime.UtcNow
                    })
                    .ToList();
            }
        }
        catch
        {
            // Return empty on failure
        }

        return [];
    }

    public bool ShouldUsePty(string command)
    {
        // Bridge operations are async; block here to match the synchronous interface
        return ResolvePty(command).UsePty;
    }

    public (bool UsePty, string? ResolvedCommand) ResolvePty(string command, string? sessionManagerId = null)
    {
        return ResolvePtyInternalAsync(command, sessionManagerId).GetAwaiter().GetResult();
    }

    private async Task<(bool UsePty, string? ResolvedCommand)> ResolvePtyInternalAsync(
        string command, string? sessionManagerId)
    {
        // Fast path: avoid RPC round-trip for commands statically known to be PS-native.
        // This prevents cold-start timeouts (PS runspace init can take several seconds)
        // from incorrectly routing PS cmdlets like Write-Output to PTY mode.
        var fastResult = CommandAliasResolver.TryResolveWithoutRunspace(command);
        if (fastResult.HasValue)
            return (fastResult.Value, null);

        // No silent PTY fallback here: a swallowed error/timeout masked the ls misroute bug.
        // Throw on failure so HandlePtyResolveCommand surfaces the error to the frontend and
        // only IT applies a last-resort PTY default (with the error attached). The fast path
        // above still answers known PS-native commands without any RPC.
        //
        // No deadline of its own. A fixed 8s here covered BOTH the bridge acquisition (a cold
        // connect is 10s and more, and has its own connect budget) and the daemon's
        // ResolveCommandForPty, which deliberately WAITS up to 30s for a running command rather
        // than answer "busy". It cut both short, the routing fell through to the last-resort PTY
        // default, and the daemon's $/progress heartbeat — which exists so a slow answer is never
        // reported as a dead one — was defeated by a total-duration clock above it. What bounds
        // this now is what bounds every other bridge call: the connect deadline for acquiring the
        // bridge, and the bridge's silence deadline (restarted by each heartbeat) for the answer.
        var bridge = await GetBridgeAsync();
        // A caller-supplied sessionManagerId still wins (some callers know a manager this context
        // was not registered for); otherwise WireSessionId is already the canonical one. The
        // former local workaround here is gone: every ps.* call now addresses the same runspace.
        var resolveSessionId = string.IsNullOrEmpty(sessionManagerId) ? WireSessionId : sessionManagerId;
        var response = await bridge.SendRequestAsync("ps.resolveCommand", new { sessionId = resolveSessionId, command });

        if (response.IsError)
            throw new InvalidOperationException(
                $"ps.resolveCommand failed: {response.Error?.Message ?? "unknown error"}");

        if (response.Result is { } resultEl
            && resultEl.TryGetProperty("recommendPty", out var recEl))
        {
            var resolved = resultEl.TryGetProperty("resolvedCommand", out var resEl)
                && resEl.ValueKind == JsonValueKind.String
                    ? resEl.GetString()
                    : null;
            return (recEl.ValueKind == JsonValueKind.True, resolved);
        }

        throw new InvalidOperationException(
            "ps.resolveCommand response missing 'recommendPty' field");
    }


    public string? TranspileBash(string command)
    {
        if (_config is LocalTransportConfig)
        {
            // Local sessions on Windows need bash-to-PowerShell transpilation.
            return PowerShellHost.TranspileBashStatic(command);
        }

        // Remote sessions (SSH/WSL) run on Linux where bash is native — no transpilation needed.
        return null;
    }

    public (string editor, string[] args) ResolveEditor()
    {
        // Bridge operations are async; block here to match the synchronous interface
        return ResolveEditorInternalAsync().GetAwaiter().GetResult();
    }

    private async Task<(string editor, string[] args)> ResolveEditorInternalAsync()
    {
        try
        {
            var bridge = await GetBridgeAsync();
            var response = await bridge.SendRequestAsync("ps.resolveEditor");

            if (!response.IsError && response.Result is { } resultEl)
            {
                var editor = resultEl.TryGetProperty("editor", out var editorEl)
                    ? editorEl.GetString() ?? "nano"
                    : "nano";
                var args = resultEl.TryGetProperty("args", out var argsEl)
                    && argsEl.ValueKind == JsonValueKind.Array
                    ? argsEl.EnumerateArray().Select(a => a.GetString() ?? "").ToArray()
                    : Array.Empty<string>();
                return (editor, args);
            }
        }
        catch
        {
            // Fallback to nano on any failure
        }

        return ("nano", Array.Empty<string>());
    }

    public EnvironmentInfo GetEnvironmentInfo()
    {
        return GetEnvironmentInfoInternalAsync().GetAwaiter().GetResult();
    }

    private async Task<EnvironmentInfo> GetEnvironmentInfoInternalAsync()
    {
        try
        {
            var bridge = await GetBridgeAsync();
            var response = await bridge.SendRequestAsync("ps.getEnvironment",
                new { sessionId = WireSessionId });

            if (!response.IsError && response.Result is { } r)
            {
                var user = r.TryGetProperty("user", out var uEl) ? uEl.GetString() : null;
                var hostname = r.TryGetProperty("hostname", out var hEl) ? hEl.GetString() : null;
                var cwd = r.TryGetProperty("cwd", out var cEl) ? cEl.GetString() : null;
                var home = r.TryGetProperty("home", out var hmEl) ? hmEl.GetString() : null;
                var platform = r.TryGetProperty("platform", out var pEl) ? pEl.GetString() : null;
                var psVersion = r.TryGetProperty("psVersion", out var pvEl) ? pvEl.GetString() : null;
                var gitBranch = r.TryGetProperty("gitBranch", out var gbEl) ? gbEl.GetString() : null;
                var gitRepo = r.TryGetProperty("gitRepo", out var grEl) ? grEl.GetString() : null;
                var pythonVersion = r.TryGetProperty("pythonVersion", out var pyEl) ? pyEl.GetString() : null;

                // Populate the whole cache: home/platform are fixed for the session and are what
                // PathDialect needs to resolve an alias, so fetching them here removes the extra
                // sm.get-env round trip every cwd resolution used to make.
                _location = _location with
                {
                    Cwd = cwd ?? _location.Cwd,
                    Home = home ?? _location.Home,
                    Platform = platform ?? _location.Platform,
                };

                return new EnvironmentInfo
                {
                    User = user ?? FallbackUser(),
                    Hostname = hostname ?? FallbackHostname(),
                    Cwd = cwd ?? _location.Cwd ?? "~",
                    Home = home ?? "~",
                    GitBranch = gitBranch,
                    GitRepo = gitRepo,
                    PythonVersion = pythonVersion,
                    Platform = platform ?? "Unix",
                    PowerShellVersion = psVersion ?? "7.4"
                };
            }
        }
        catch
        {
            // Fall through to fallback
        }

        // Fallback when RPC is unavailable (e.g., old workspace server)
        return new EnvironmentInfo
        {
            User = FallbackUser(),
            Hostname = FallbackHostname(),
            Cwd = _location.Cwd ?? "~",
            Home = "~",
            Platform = "Unix",
            PowerShellVersion = "7.4"
        };
    }

    private string FallbackUser() => _config switch
    {
        WorkspaceTransportConfig ws => ws.Username ?? Environment.UserName,
        _ => Environment.UserName
    };

    // "remote" for a local bridge is historical: this context predates local sessions riding a
    // bridge, and consumers that show the label for a local session read it from elsewhere.
    private string FallbackHostname() => _config is LocalTransportConfig ? "remote" : _config.HostLabel;

    // --- File operations (delegated to BridgeFileContext) ---

    /// <summary>
    /// Serve a binary file from the remote host via the session bridge.
    /// Returns the raw bytes and MIME type, or an error message.
    /// </summary>
    public Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
        string path, CancellationToken ct = default)
        => _fileContext.ServeFileAsync(path, ct);

    /// <summary>
    /// Read a file on the remote host via the session bridge.
    /// </summary>
    public Task<(string? Content, bool IsNew, string? Error)> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default)
        => _fileContext.ReadFileAsync(path, cwd, ct);

    /// <summary>
    /// Write a file on the remote host via the session bridge.
    /// </summary>
    public Task<(bool Success, string? Path, string? Error)> WriteFileAsync(
        string path, string? cwd, string content, CancellationToken ct = default)
        => _fileContext.WriteFileAsync(path, cwd, content, ct);

    public Task<(bool Success, string? Path, string? Error)> WriteFileBytesAsync(
        string path, string? cwd, byte[] content, CancellationToken ct = default)
        => _fileContext.WriteFileBytesAsync(path, cwd, content, ct);

    /// <summary>
    /// The bridge does the moving. Local, WSL and SSH bridges each implement
    /// <see cref="Pty.Transport.ITreeUploader"/> in the way their host is reachable; this only
    /// asks whichever one the session has. No transport is named here on purpose.
    /// </summary>
    public async Task<Pty.Transport.TreeUploadResult> UploadTreeAsync(
        IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<Pty.Transport.TreeUploadProgress>? progress, CancellationToken ct = default)
    {
        var bridge = await GetBridgeAsync(ct);
        if (bridge is not Pty.Transport.ITreeUploader uploader)
            throw new NotSupportedException($"The session on {Host ?? "this host"} cannot receive uploaded trees");
        return await uploader.UploadTreeAsync(localPaths, remoteDir, progress, ct);
    }

    public async Task<(string Stdout, string Stderr, int ExitCode)> RunProcessAsync(
        string command, string arguments, string? workingDirectory = null,
        CancellationToken ct = default)
    {
        try
        {
            var bridge = await GetBridgeAsync(ct);
            var response = await bridge.SendRequestAsync("process.run",
                new { command, arguments, cwd = workingDirectory ?? _location.Cwd }, ct);

            if (response.IsError)
                return (string.Empty, response.Error!.Message, -1);

            if (response.Result is { } result)
            {
                var stdout = result.TryGetProperty("stdout", out var outEl) ? outEl.GetString() ?? "" : "";
                var stderr = result.TryGetProperty("stderr", out var errEl) ? errEl.GetString() ?? "" : "";
                var exitCode = result.TryGetProperty("exitCode", out var codeEl)
                    && codeEl.ValueKind == JsonValueKind.Number
                    ? codeEl.GetInt32() : -1;
                return (stdout, stderr, exitCode);
            }

            return (string.Empty, "Empty response from remote", -1);
        }
        catch (Exception ex)
        {
            return (string.Empty, ex.Message, -1);
        }
    }

    public List<ObjectData> GetChildren(string directoryPath)
        => _fileContext.GetChildren(directoryPath);

    // --- Environment variable operations (delegated to BridgeEnvContext) ---

    public Dictionary<string, string> GetEnvironmentVariables()
        => _envContext.GetEnvironmentVariables();

    public bool SetEnvironmentVariable(string name, string value)
        => _envContext.SetEnvironmentVariable(name, value);

    public bool DeleteEnvironmentVariable(string name)
        => _envContext.DeleteEnvironmentVariable(name);

    public void ClearScreen()
    {
        // No remote screen state to clear
    }

    // --- AI session operations (delegated to BridgeAiContext) ---

    /// <summary>
    /// Creates an AI CLI session on the remote host via the session bridge.
    /// </summary>
    public Task<int> CreateAiSessionAsync(
        string sessionId, string command, string[] args, string? cwd,
        CancellationToken ct = default)
        => _aiContext.CreateAiSessionAsync(sessionId, command, args, cwd, ct);

    /// <summary>
    /// Sends text to an AI session's stdin on the remote host.
    /// </summary>
    public Task SendAiInputAsync(string sessionId, string text, CancellationToken ct = default)
        => _aiContext.SendAiInputAsync(sessionId, text, ct);

    /// <summary>
    /// Closes an AI session on the remote host.
    /// </summary>
    public Task<bool> CloseAiSessionAsync(string sessionId, CancellationToken ct = default)
        => _aiContext.CloseAiSessionAsync(sessionId, ct);

    /// <summary>
    /// Creates a Copilot SDK session on the remote host via the session bridge.
    /// </summary>
    public Task<string> CreateCopilotSessionAsync(
        string sessionId, string? correlationId, string? model, string? systemPrompt,
        string? initialPrompt, CancellationToken ct = default, string? resumeSessionId = null,
        bool ephemeral = false)
        => _aiContext.CreateCopilotSessionAsync(sessionId, correlationId, model, systemPrompt, initialPrompt, ct,
            resumeSessionId, ephemeral);

    /// <summary>
    /// Sends a message to a Copilot session on the remote host.
    /// </summary>
    public Task SendCopilotMessageAsync(string sessionId, string content, CancellationToken ct = default)
        => _aiContext.SendCopilotMessageAsync(sessionId, content, ct);

    /// <summary>
    /// Aborts the current response in a Copilot session on the remote host.
    /// </summary>
    public Task AbortCopilotSessionAsync(string sessionId, CancellationToken ct = default)
        => _aiContext.AbortCopilotSessionAsync(sessionId, ct);

    /// <summary>
    /// Kills a Copilot session on the remote host.
    /// </summary>
    public Task KillCopilotSessionAsync(string sessionId, CancellationToken ct = default)
        => _aiContext.KillCopilotSessionAsync(sessionId, ct);

    /// <summary>
    /// Lists the Copilot sessions the remote host is still holding.
    /// </summary>
    public Task<JsonElement?> ListCopilotSessionsAsync(CancellationToken ct = default)
        => _aiContext.ListCopilotSessionsAsync(ct);

    /// <summary>
    /// Reattaches to a Copilot session that outlived the GUI; the host replays what it missed.
    /// </summary>
    public Task AttachCopilotSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
        => _aiContext.AttachCopilotSessionAsync(sessionId, correlationId, ct, takeover);

    /// <summary>
    /// Lists available Copilot models on the remote host.
    /// </summary>
    public Task<JsonElement?> ListCopilotModelsAsync(CancellationToken ct = default)
        => _aiContext.ListCopilotModelsAsync(ct);

    /// <summary>
    /// Gets auth status from Copilot on the remote host.
    /// </summary>
    public Task<JsonElement?> GetCopilotAuthStatusAsync(CancellationToken ct = default)
        => _aiContext.GetCopilotAuthStatusAsync(ct);

    /// <summary>
    /// Asks the session server for a session manager's CURRENT working directory.
    ///
    /// <para>
    /// This is the authoritative read. <c>cd</c> is not intercepted anywhere: it runs as an
    /// ordinary command inside the session's runspace, and the server re-reads the runspace's
    /// own location after every execution (<c>SessionManagerInstance.RefreshCwd</c>). So the
    /// runspace IS the state, and <c>sm.get-env</c> reports it.
    /// </para>
    /// <para>
    /// This is the only way to ask. There used to be a synchronous <c>GetCurrentDirectory()</c>
    /// beside it returning a raw cached string, and reading that is how an agent ended up in the
    /// wrong directory: it could be empty before the session had reported anything, and it was
    /// the cwd exactly as the session worded it, so the alias <c>"~"</c> reached
    /// <c>Process.Start</c> as a literal path.
    /// </para>
    /// </summary>
    /// <param name="sessionManagerId">
    /// The session manager's id — the same id the daemon keys its <c>sm.*</c> state by, and the
    /// one the GUI knows sessions by.
    /// </param>
    public async Task<SessionLocation?> GetSessionLocationAsync(
        string sessionManagerId, CancellationToken ct = default)
    {
        // Serve from cache once it is complete. This is not an optimisation bolted onto a guess:
        // cwd is push-updated by OnCwdCarryingNotification at the only moment it can change, and
        // home/platform do not change at all, so a complete cache is as correct as a fetch and
        // saves an RPC on every file open, agent start and cwd resolution — over SSH that round
        // trip is tens of milliseconds, and it sat on the critical path of opening a file.
        if (_location is { Cwd.Length: > 0, Home.Length: > 0, Platform.Length: > 0 })
            return _location;

        try
        {
            var bridge = await GetBridgeAsync(ct);
            // Parameter is `sessionManagerId`, not `sessionId` — sm.get-env looks the manager up
            // in the daemon's _sessionManagers map, which is keyed by exactly that id. Sending
            // the wrong name returns "not found" rather than a validation error naming the field.
            var response = await bridge.SendRequestAsync(
                "sm.get-env", new { sessionManagerId }, ct);

            if (response.IsError || response.Result is not { } result) return null;

            // Platform, shell and home come back in the SAME response as cwd, so the path rules
            // are always the session's own — never this process's. One round trip, no inference.
            // Seed the cache so this is the only fetch. Cwd keeps whatever a completion
            // notification may already have reported — that is fresher than this response if one
            // landed while it was in flight.
            _location = new SessionLocation
            {
                Cwd = Str(result, "cwd") ?? _location.Cwd,
                Home = Str(result, "home"),
                Platform = Str(result, "platform"),
                Shell = Str(result, "loginShell"),
            };
            return _location;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"GetSessionLocationAsync({sessionManagerId}) failed: {ex.Message}");
            return null;
        }

        static string? Str(JsonElement el, string name)
            => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
    }

    /// <summary>Creates an ACP agent session on the remote host via the session bridge.</summary>
    public Task CreateAcpSessionAsync(
        string sessionId, string? correlationId, string? command, string? cwd, string? initialPrompt,
        CancellationToken ct = default, string? resumeAgentSessionId = null)
        => _aiContext.CreateAcpSessionAsync(sessionId, correlationId, command, cwd, initialPrompt, ct, resumeAgentSessionId);

    /// <summary>Sends a message to an ACP session on the remote host.</summary>
    public Task SendAcpMessageAsync(string sessionId, string content, CancellationToken ct = default)
        => _aiContext.SendAcpMessageAsync(sessionId, content, ct);

    /// <summary>Lists the ACP sessions this host holds, attached or detached.</summary>
    public Task<JsonElement?> ListAcpSessionsAsync(CancellationToken ct = default)
        => _aiContext.ListAcpSessionsAsync(ct);

    /// <summary>Reclaims a surviving ACP session and replays what it produced while detached.</summary>
    public Task AttachAcpSessionAsync(
        string sessionId, string? correlationId, CancellationToken ct = default, string? takeover = null)
        => _aiContext.AttachAcpSessionAsync(sessionId, correlationId, ct, takeover);

    /// <summary>Closes an ACP session on the remote host.</summary>
    public Task CloseAcpSessionAsync(string sessionId, CancellationToken ct = default)
        => _aiContext.CloseAcpSessionAsync(sessionId, ct);

    /// <summary>Aborts the current turn in an ACP session on the remote host.</summary>
    public Task AbortAcpSessionAsync(string sessionId, CancellationToken ct = default)
        => _aiContext.AbortAcpSessionAsync(sessionId, ct);

    /// <summary>Answers a pending ACP permission request on the remote host.</summary>
    public Task RespondAcpPermissionAsync(
        string sessionId, string requestId, string? optionId, bool cancelled, CancellationToken ct = default)
        => _aiContext.RespondAcpPermissionAsync(sessionId, requestId, optionId, cancelled, ct);

    /// <summary>Changes a negotiated agent setting (model, mode, effort) on the remote host.</summary>
    public Task SetAcpConfigOptionAsync(
        string sessionId, string optionId, string value, CancellationToken ct = default)
        => _aiContext.SetAcpConfigOptionAsync(sessionId, optionId, value, ct);

    // --- File transfer operations (delegated to BridgeFileContext) ---

    public Task<(bool Exists, long Size, string? Error)> ProbeFileAsync(
        string path, CancellationToken ct = default)
        => _fileContext.ProbeFileAsync(path, ct);

    public Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default)
        => _fileContext.ReadFileContentAsync(path, maxSize, ct);

    // --- Notification subscription ---

    /// <summary>
    /// Subscribe to raw bridge notifications. Used by AI chat routing to forward
    /// server-side ai.output/ai.exited notifications to the frontend.
    /// The handler is attached to the current (or next) bridge instance.
    /// </summary>
    public void SubscribeNotifications(EventHandler<WorkspaceNotificationEventArgs> handler)
    {
        // One lock for "which bridge" and "which handlers" (see AdoptBridge): attaching outside
        // it let an adoption that ran between the two steps attach this handler a second time.
        lock (_notificationHandlers)
        {
            if (_bridge is { } bridge)
                bridge.NotificationReceived += handler;

            // Track the handler so it can be re-attached on reconnect and removed on unsubscribe
            _notificationHandlers.Add(handler);
        }
    }

    /// <summary>
    /// Unsubscribe a previously registered notification handler.
    /// </summary>
    public void UnsubscribeNotifications(EventHandler<WorkspaceNotificationEventArgs> handler)
    {
        lock (_notificationHandlers)
        {
            if (_bridge is { } bridge)
                bridge.NotificationReceived -= handler;

            _notificationHandlers.Remove(handler);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _managerSubscriptions.Dispose();

        lock (_notificationHandlers)
        {
            if (_bridge is { } bridge)
            {
                bridge.Disconnected -= OnBridgeDisconnected;
                foreach (var handler in _notificationHandlers)
                    bridge.NotificationReceived -= handler;
                _notificationHandlers.Clear();
            }
        }

        _bridgeLock.Dispose();
        // Do NOT dispose the bridge -- it is a shared resource managed by the bridge manager
    }

    private void OnBridgeDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        lock (_notificationHandlers)
        {
            if (sender is ISessionBridge oldBridge)
            {
                oldBridge.Disconnected -= OnBridgeDisconnected;
                foreach (var handler in _notificationHandlers)
                    oldBridge.NotificationReceived -= handler;

                // A bridge that was already replaced announcing its death must not clear its
                // successor: that left the new bridge wired but forgotten, and the next
                // GetBridgeAsync wired the same instance a second time.
                if (_bridge is not null && !ReferenceEquals(_bridge, oldBridge)) return;
            }

            // Clear cached reference so next GetBridgeAsync() fetches a fresh bridge
            _bridge = null;
        }
    }

    private void OnBridgeReconnected(object? sender, SessionBridgeReconnectedEventArgs e)
    {
        if (e.Key != _connectionKey || _disposed) return;

        // Proactively update cached bridge reference
        AdoptBridge(e.NewBridge);
    }

    /// <summary>
    /// Makes <paramref name="bridge"/> the bound bridge: detaches from the previous one, attaches
    /// <see cref="OnBridgeDisconnected"/> and every registered notification handler to the new
    /// one — exactly once per bridge instance.
    ///
    /// <para>The reconnect event and <see cref="GetBridgeAsync"/> both arrive here, and after a
    /// daemon reconnect they arrive with the SAME instance (the manager announces the bridge it
    /// then hands to the waiting caller). Each used to attach unconditionally, so every handler
    /// sat on that bridge twice and each copilot/ACP notification was delivered twice — doubled
    /// chat tokens. Adopting the bridge already bound is a no-op.</para>
    ///
    /// <para>Adoption is MONOTONIC: the manager's registry, re-read under this lock, decides
    /// which bridge is current — not the order the two callers happen to arrive in. The manager
    /// hands <see cref="GetBridgeAsync"/> the instance that was current when it answered, and
    /// nothing orders that answer's continuation against a reconnect: the bridge can drop and a
    /// replacement be announced (and adopted here) before the continuation runs, and the stale
    /// result then replaced the newer bridge with a dead one whose <c>Disconnected</c> had already
    /// fired — so it was never cleared again. A candidate the manager no longer holds is therefore
    /// swapped for the one it does hold, or — when it holds none — not bound at all, so the next
    /// acquire asks again instead of serving the corpse from cache. A manager that cannot report
    /// its connected bridge (test doubles) keeps the candidate as given.</para>
    /// </summary>
    /// <returns>The bridge the caller should use: the bound one, or the unbound candidate.</returns>
    private ISessionBridge AdoptBridge(ISessionBridge bridge)
    {
        lock (_notificationHandlers)
        {
            if (ReferenceEquals(_bridge, bridge)) return bridge;

            if (_bridgeManager.CanReportConnectedBridge)
            {
                var live = _bridgeManager.TryGetConnectedBridge(_config);
                if (live is null) return bridge;
                if (ReferenceEquals(_bridge, live)) return live;
                bridge = live;
            }

            if (_bridge is { } oldBridge)
            {
                oldBridge.Disconnected -= OnBridgeDisconnected;
                foreach (var handler in _notificationHandlers)
                    oldBridge.NotificationReceived -= handler;
            }

            _bridge = bridge;
            _bridge.Disconnected += OnBridgeDisconnected;

            foreach (var handler in _notificationHandlers)
                _bridge.NotificationReceived += handler;

            return bridge;
        }
    }

    /// <summary>
    /// Resolves the underlying <see cref="ISessionBridge"/> for capability-plane forwarders
    /// (e.g. <c>FileTreeProxy</c>) that send transport-agnostic <c>capabilities.*</c> /
    /// <c>filetree.*</c> RPCs. Transport-agnostic: local, WSL, and SSH sessions all return
    /// their own bridge, so callers never branch on connection kind.
    /// </summary>
    public Task<ISessionBridge> GetSessionBridgeAsync(CancellationToken ct = default)
        => GetBridgeAsync(ct);

    private async Task<ISessionBridge> GetBridgeAsync(CancellationToken ct = default)
    {
        if (_bridge is { } existing) return existing;

        await _bridgeLock.WaitAsync(ct);
        try
        {
            if (_bridge is { } existingAfterLock) return existingAfterLock;
            var bridge = await _bridgeManager.GetOrCreateBridgeAsync(_config, ct);

            // Attaches any notification handlers registered BEFORE the bridge existed (AI chat
            // output routing subscribes at session start; a first acquire raises no reconnect
            // event). Idempotent, because a reconnect announced during the await above has
            // already adopted this very instance through OnBridgeReconnected — and monotonic,
            // because one that announced a NEWER instance must not be undone by this older answer:
            // AdoptBridge returns the bridge that is actually current.
            return AdoptBridge(bridge);
        }
        finally
        {
            _bridgeLock.Release();
        }
    }
}
