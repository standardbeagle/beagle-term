using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Mosh;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Pty.Transport.Mosh;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>sm:connect</c>: opens (or reattaches) a session manager on the host a URI names, records
/// which transport serves it, and answers <c>sm:connected</c> — riding the manager's reconnect
/// when the bridge it was handed dies under the request. Split out of <see cref="SmHandler"/>,
/// whose other routes are plain relays; this one owns the dead-bridge retry.
/// </summary>
internal sealed class SmConnectHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly ITransportResolver _transportResolver;
    private readonly SessionTransportRegistry _registry;
    private readonly SessionManagerBridgeResolver _routes;
    private readonly SessionStore? _store;
    private readonly Action<ISessionBridge, string?> _wire;
    // Asks the user for a password a connect needs (psremote credential=prompt). Its pending
    // questions live in the process-wide CredentialPromptState, so auth:response reaches it.
    private readonly CredentialPromptService _credentials;

    /// <summary>How many times one connect asks for a password before giving up.</summary>
    internal const int MaxCredentialPrompts = 3;

    public SmConnectHandler(MessageSender sender, ITransportResolver transportResolver,
        SessionTransportRegistry registry, SessionManagerBridgeResolver routes, SessionStore? store,
        Action<ISessionBridge, string?> wire)
    {
        _sender = sender;
        _transportResolver = transportResolver;
        _registry = registry;
        _routes = routes;
        _store = store;
        _wire = wire;
        _credentials = new CredentialPromptService(sender);
    }

    /// <summary>What this backend is to a session server, said with every connect: the daemon knows a returning window's session by it.</summary>
    internal WindowDeclaration Window { get; set; } = WindowDeclaration.Local;

    /// <summary>Starts a mosh-server on a host. A test names its own.</summary>
    internal Func<MoshTransportConfig, string?, IProgress<ConnectionProgress>?, CancellationToken, Task<MoshStart>> StartMosh { get; set; } = MoshStarter.StartAsync;

    public void Register(Action<string, Func<JsonElement, Task>> register)
        => register("sm:connect", HandleSmConnectAsync);

    /// <summary>
    /// How long a connect that landed on a dying bridge waits for the manager to reconnect it
    /// before re-acquiring on its own. Generous: a WSL redeploy is measured at ~10s and the
    /// reconnect loop backs off between attempts; the request's own heartbeat keeps the
    /// frontend's silence deadline alive throughout. Internal so tests can shorten it.
    /// </summary>
    internal TimeSpan DeadBridgeReconnectWait { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How often a daemon that still has terminals to take over is asked again about a manager (its own tries are 5 s apart).</summary>
    internal TimeSpan AskAgainEvery { get; set; } = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, byte> _asking = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopped = new();

    public void Dispose() => _stopped.Cancel();

    /// <summary>The window's Claude Code renderer setting (settings.svelte.ts KEY_CLAUDE_TUI).</summary>
    internal const string ClaudeTuiKey = "settings.claude.tui";
    /// <summary>What a /claude chat does with waiting messages that look separate, where the project has no choice of its own.</summary>
    internal const string ClaudeThreadsKey = "settings.claude.threads";
    /// <summary>The smart cd setting's preference key (settings.svelte.ts KEY_SMART_CD): on / off / zoxide.</summary>
    internal const string SmartCdKey = "settings.console.smartCd";

    /// <summary>
    /// Reads the user's default-.psbashrc setting from the store and resolves its content on
    /// this (GUI) host. Returns null when no store is wired or no default is configured.
    /// </summary>
    private (string? Content, string? Mode) ResolveDefaultPsBashRc()
    {
        if (_store is null) return (null, null);
        var mode = _store.GetUiPreference(PsBashRcDefaults.ModeKey);
        var path = _store.GetUiPreference(PsBashRcDefaults.PathKey);
        return (PsBashRcDefaults.ResolveContent(mode, path), mode);
    }

    private async Task HandleSmConnectAsync(JsonElement payload)
    {
        var connectionKind = payload.TryGetProperty("connectionKind", out var ckEl)
            ? ckEl.GetString() : null;
        var connectionUri = payload.TryGetProperty("connectionUri", out var cuEl)
            ? cuEl.GetString() : null;
        var requestedCwd = payload.TryGetProperty("requestedCwd", out var cwdEl)
            ? cwdEl.GetString() : null;
        var sessionKey = payload.TryGetProperty("sessionKey", out var skEl)
            ? skEl.GetString() : null;
        var profileId = payload.TryGetProperty("profileId", out var pidEl) && pidEl.ValueKind == JsonValueKind.String
            ? pidEl.GetString() : null;
        if (string.IsNullOrEmpty(profileId)) profileId = null;
        // One parse, one echo policy: every sm:connect failure goes out on the same scope.
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.On(_sender, "sm:error", ids, resultType: "sm:connected");
        var correlationId = ids.CorrelationId;
        var connectWatch = System.Diagnostics.Stopwatch.StartNew();

        // Determine the transport config. A connect that names a saved profile is served by the
        // PROFILE, not by its URI: the URI is a lossy summary (no auth policy, no identity files,
        // no alias provenance), and reparsing it is what turned every saved key-file or
        // password-only profile into an agent connect to the resolved address. The URI the page
        // also sends is display and fallback for records written before the id was carried.
        TransportConfig? transportConfig;
        if (profileId is not null)
        {
            transportConfig = ResolveProfileConfig(profileId, out var refusal);
            if (refusal is not null)
            {
                scope.Error(refusal);
                DiagnosticLog.Log($"sm:connect refused for profile {profileId}: {refusal}");
                return;
            }
        }
        else
        {
            transportConfig = connectionKind?.ToLowerInvariant() switch
            {
                "local" => new LocalTransportConfig(),
                _ when !string.IsNullOrEmpty(connectionUri) &&
                       _transportResolver.TryParse(connectionUri, out var parsedConfig)
                    => parsedConfig,
                _ => new LocalTransportConfig()
            };
        }

        // A URI that explicitly names a remote host must never end up local. Two ways it used
        // to: the URI failed to parse and fell through to the LocalTransportConfig default
        // above, or it parsed to a transport with no bridge manager (SshTransportConfig — the
        // `ssh://` scheme has no session server, unlike `workspace://`). Either way the user asked
        // for another machine and silently got their own, with the UI still showing connected.
        // Everything downstream then runs in the wrong place: /acp and /claude spawn agents
        // locally, tool calls touch the local filesystem. (A profile-served connect was checked
        // against its own config in ResolveProfileConfig.)
        if (profileId is null
            && !string.IsNullOrEmpty(connectionUri)
            && !connectionUri.StartsWith("local", StringComparison.OrdinalIgnoreCase)
            && (transportConfig is LocalTransportConfig or null
                || _routes.ManagerFor(transportConfig) is null))
        {
            var reason = _transportResolver.TryParse(connectionUri, out _)
                ? $"'{connectionUri}' names a transport with no session server. " +
                  "Use workspace:// (SSH + session server) or wsl:// — ssh:// and docker:// have none."
                : $"'{connectionUri}' is not a recognized connection URI.";

            scope.Error(reason);
            DiagnosticLog.Log($"sm:connect refused: {reason}");
            return;
        }

        // The config's own connection key rides on every progress report and every failure from
        // here on, beside the URI the page asked with. The page keys a process that has not
        // connected yet — or whose connect failed — by its URI, and only the backend knows what
        // that URI resolves to (the default user, the default port, an alias): `workspace://u@h`
        // is `u@h:22` here. Re-deriving it from the URI meant a tile's connecting and failed
        // states were reported under a key nothing on the page matched, so the tile said nothing.
        var connectingKey = transportConfig?.ConnectionKey;
        // And the host's label (an SSH-config alias for an address typed by hand): a host whose
        // connect fails has never answered sm:connected, so this is the only time the page hears
        // the name the user knows it by — without it the host reads as its address or its system
        // name for as long as it is down.
        var connectingLabel = transportConfig?.HostLabel;
        if (connectingKey is not null)
            scope = scope.WithErrorContext("connectionKey", connectingKey)
                .WithErrorContext("connectionUri", connectionUri)
                .WithErrorContext("hostLabel", connectingLabel);
        void SendConnecting(string stage, string? message) => _sender.Send("sm:connecting",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["correlationId"] = correlationId,
                ["stage"] = stage,
                ["message"] = message,
                ["connectionKey"] = connectingKey,
                ["connectionUri"] = connectionUri,
                ["hostLabel"] = connectingLabel,
            });

        // Get the appropriate bridge for the connection.
        // Note: do NOT wire here — we wire after the sm.connect response so we can pass the
        // sessionManagerId for DESIGN-1a correlation tuple injection.
        //
        // A local function, because it may have to run TWICE. The bridge a shared connection
        // hands out can be dying: another client's daemon was just killed (a redeploy, a
        // `--stop-local`, a reset), and for the ~10s until the health watchdog notices, the
        // manager still answers with the old connection. A connect that arrived in that window
        // got its `sm.connect` failed with "Session bridge disconnected" — and the dispatcher's
        // catch-all answered on a channel the connect request does not listen on, so the tab
        // sat out its whole silence deadline and then reported a failure that the very next
        // attempt would not have had. Re-acquiring goes through the manager's connect lock,
        // which the reconnect loop holds, so the retry lands on the NEW daemon.
        ISessionBridgeManager? managerUsed = null;
        async Task<ISessionBridge?> AcquireBridgeAsync()
        {
            // One path for every transport: the config names its manager, and the manager reports
            // whatever progress its connect has (the local one has none to report).
            var manager = transportConfig is null ? null : _routes.ManagerFor(transportConfig);
            if (manager == null)
            {
                scope.Error($"No bridge manager available for {connectionKind} connections");
                return null;
            }

            try
            {
                var progress = correlationId is not null
                    ? new SyncProgress<ConnectionProgress>(p => SendConnecting(p.Stage, p.Message))
                    : (IProgress<ConnectionProgress>?)null;
                managerUsed = manager;
                UserOpen.Tell(payload, manager, transportConfig!.ConnectionKey);
                if (transportConfig!.ConnectionKey is { } askedKey) manager.AskedFor(askedKey);
                return await manager.GetOrCreateBridgeAsync(transportConfig!, progress: progress);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[SmHandler] sm:connect bridge failed ({transportConfig!.Kind}): {ex}");
                DiagnosticLog.Log($"[SmHandler] sm:connect bridge failed ({transportConfig.Kind}): {ex}");
                // A cancellation is a connect that did not finish — an inner stage deadline (SSH
                // connect), this request's budget, or the user's cancel — and this handler cannot
                // tell which (see the same reasoning in WorkspaceMessageHandler). Say that, with
                // the host: the generic text read "Session bridge not available: The request was
                // cancelled or timed out", which named neither the host nor what was being done,
                // while connection:stateChanged carried the precise cause for the same failure.
                scope.WithErrorContext("setup", (ex as ConnectionFailedException)?.Setup?.ForClient()).Error(ex is OperationCanceledException
                    ? $"Connection to {transportConfig.HostLabel} was cancelled or timed out while connecting"
                    // A composed sentence (a classified connection failure, the local server's start failure)
                    // already says which component failed and what to do; a prefix only buries it.
                    : ex is ConnectionFailedException or LocalServerUnavailableException
                        ? ErrorSanitizer.ForClient(ex)
                        : $"Session bridge not available: {ErrorSanitizer.ForClient(ex)}");
                return null;
            }
        }

        var bridge = await AcquireBridgeAsync();
        if (bridge is null) return;

        var rpcParams = Window.Params();
        // When routing through a remote bridge (workspace/WSL), the bridge itself
        // is the remote connection. Ask the remote session server for a local session.
        if (_transportResolver.IsRemoteDaemon(transportConfig))
        {
            rpcParams["connectionKind"] = "local";
        }
        else if (transportConfig is { ServedByLocalDaemon: true, Uri: { } servedUri }
                 && transportConfig.ConnectionKey != TransportConfig.LocalConnectionKey)
        {
            // A remote runspace the local daemon opens (psremote://): it is told the config's own
            // kind and canonical URI — the profile's options included — never the page's spelling.
            rpcParams["connectionKind"] = transportConfig.Kind;
            rpcParams["connectionUri"] = servedUri;
        }
        else
        {
            if (connectionKind is not null) rpcParams["connectionKind"] = connectionKind;
            if (connectionUri is not null) rpcParams["connectionUri"] = connectionUri;
        }
        if (requestedCwd is not null) rpcParams["requestedCwd"] = requestedCwd;
        // Per-desktop local isolation: a unique sessionKey makes the server create
        // a fresh runspace instead of reattaching to the shared local://localhost one.
        if (sessionKey is not null) rpcParams["sessionKey"] = sessionKey;
        // Only a STRING naming the holder to displace: the
        // daemon refuses a reconnect onto a shell another live client holds unless it is named.
        if (payload.TryGetProperty("takeover", out var takeoverEl)
            && takeoverEl.ValueKind == JsonValueKind.String
            && takeoverEl.GetString() is { Length: > 0 } takeoverHolder)
            rpcParams["force"] = takeoverHolder;

        // Push the configured default .psbashrc content so a session opened on a machine that
        // has no ~/.psbashrc of its own still gets the user's default. Resolved here on the GUI
        // host (the only place the config + the source file live); the target machine's own
        // file always wins on the far side. Null when no default is configured.
        var (defaultRc, defaultRcMode) = ResolveDefaultPsBashRc();
        if (defaultRc is not null)
        {
            rpcParams["defaultPsBashRc"] = defaultRc;
            // Where it came from, so the HOST decides whether it applies there
            // (PsBashRcDefaults.ForHost): this machine's own rc is not run on a different platform.
            rpcParams["defaultPsBashRcOrigin"] = defaultRcMode;
            rpcParams["defaultPsBashRcPlatform"] = PsBashRcDefaults.CurrentPlatform;
        }

        // The user's Claude Code renderer choice (Settings > Shell). The daemon owns what it means
        // (ClaudeRendererEnvironment); this only carries it. Nothing stored: the daemon's default.
        if (_store?.GetUiPreference(ClaudeTuiKey) is { Length: > 0 } claudeTui)
            rpcParams["claudeTui"] = claudeTui;
        if (_store?.GetUiPreference(ClaudeThreadsKey) is { Length: > 0 } claudeThreads)
            rpcParams["claudeThreads"] = claudeThreads;
        // The smart cd choice (Settings > Shell > Console): the daemon owns what it means (SmartCdEngine).
        if (_store?.GetUiPreference(SmartCdKey) is { Length: > 0 } smartCd)
            rpcParams["smartCd"] = smartCd;

        JsonRpcResponse response;
        try
        {
            response = await bridge.SendRequestAsync("sm.connect", rpcParams);
        }
        catch (IOException ex)
        {
            // The bridge died under us — see AcquireBridgeAsync. Ride the manager's reconnect
            // rather than re-acquiring at once: the read loop reports the death a few
            // milliseconds before the manager has processed it, and an immediate re-acquire
            // (measured: 40ms later) was handed the SAME dead connection. Then the request is
            // answered on the connect's own error channel either way; never left to the
            // dispatcher's catch-all, which the frontend cannot match to this request.
            DiagnosticLog.Log($"[SmHandler] sm.connect hit a dead bridge; riding the reconnect: {ex.Message}");
            SendConnecting("bridge:reacquire", "The session server went away; reconnecting");
            bridge = await WaitForReplacementBridgeAsync(managerUsed, transportConfig!, bridge) ?? await AcquireBridgeAsync();
            if (bridge is null) return;
            try
            {
                response = await bridge.SendRequestAsync("sm.connect", rpcParams);
            }
            catch (IOException retryEx)
            {
                DiagnosticLog.Log($"[SmHandler] sm.connect failed again after re-acquire: {retryEx}");
                scope.Error("The session server went away while connecting; try again");
                return;
            }
        }

        // A connect that needs a password the profile does not keep (psremote credential=prompt):
        // ask the user through the same dialog SSH uses, and connect again with it. A refused
        // password is asked for again, a few times; a dismissed dialog ends the connect.
        for (var asked = 0; response.IsError && response.Error?.Code == JsonRpcProtocol.CredentialRequired
                            && transportConfig is not null && asked < MaxCredentialPrompts; asked++)
        {
            string password;
            try
            {
                password = await _credentials.PromptAsync(response.Error.Message, CredentialHost.Of(transportConfig));
            }
            catch (OperationCanceledException)
            {
                scope.Error($"Connecting to {transportConfig.HostLabel} was cancelled: no password was given");
                return;
            }
            rpcParams["credential"] = new Dictionary<string, object?> { ["password"] = password };
            try
            {
                response = await bridge.SendRequestAsync("sm.connect", rpcParams);
            }
            catch (IOException)
            {
                scope.Error("The session server went away while connecting; try again");
                return;
            }
            finally
            {
                // Held no longer than the request that carried it.
                rpcParams.Remove("credential");
            }
        }

        // A Mosh session that is not open yet: the daemon says it needs a mosh-server, and only this window can sign in to start one.
        if (response.Error?.Code == JsonRpcProtocol.MoshStartRequired && transportConfig is MoshTransportConfig mosh)
        {
            try
            {
                using var start = await StartMosh(mosh, null, new SyncProgress<ConnectionProgress>(p => SendConnecting(p.Stage, p.Message)), CancellationToken.None);
                SendConnecting("mosh:connect", $"Waiting for {mosh.HostLabel} over UDP");
                rpcParams[MoshStart.Param] = start.ToParams();
                response = await bridge.SendRequestAsync("sm.connect", rpcParams);
            }
            catch (IOException)
            {
                scope.Error("The session server went away while connecting; try again");
                return;
            }
            catch (Exception ex) when (ex is ConnectionFailedException or OperationCanceledException)
            {
                DiagnosticLog.Log($"[SmHandler] mosh start failed: {(ex as ConnectionFailedException)?.Detail ?? ex.GetType().Name}");
                scope.WithErrorContext("setup", (ex as ConnectionFailedException)?.Setup?.ForClient()).Error(ex is ConnectionFailedException
                    ? ErrorSanitizer.ForClient(ex) : $"Connecting to {mosh.HostLabel} was cancelled");
                return;
            }
            finally { rpcParams.Remove(MoshStart.Param); } // the key goes with the one request
        }

        if (response.IsError)
        {
            // A live holder is "held elsewhere": the shell is alive in another window, and the
            // refusal carries the holder so a deliberate takeover can name it.
            if (BridgeRefusals.HolderClientId(response.Error) is { } holder)
            {
                scope.WithErrorContext("code", BridgeRefusals.HeldElsewhereCode)
                    .WithErrorContext("holderClientId", holder)
                    .Error(response.Error?.Message ?? "sm.connect refused");
                return;
            }
            // What the host needs (psremote): the daemon composed it, the window shows the command and Try again.
            var setup = response.Error?.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("setup", out var s)
                && s.ValueKind == JsonValueKind.Object ? s.Clone() : (JsonElement?)null;
            scope.WithErrorContext("setup", setup).Error(response.Error?.Message ?? "sm.connect failed");
            return;
        }

        if (response.Result is not { } result)
        {
            // A shape the handler did not anticipate must not be indistinguishable from silence:
            // sending nothing left the caller waiting out its silence deadline and reporting a
            // connect failure that never happened.
            scope.Error(BridgeRefusals.NoResult("sm.connect"));
            return;
        }

        // Track default session manager ID for backward-compat routing.
        // Wire the bridge with the sessionManagerId so DESIGN-1a correlation
        // tuple injection fires on all subsequent sm.output / sm.object notifications.
        string? connectedSmId = null;
        if (result.TryGetProperty("sessionManagerId", out var smIdEl))
        {
            connectedSmId = smIdEl.GetString();
            if (connectedSmId is not null)
            {
                var daemonInstanceId = BridgeRefusals.DaemonInstanceId(result);
                // Which daemons this one took over by live upgrade, before anything compares instance ids
                // (RetireSuperseded below): a successor is not a restart.
                _registry.Lineage.NoteFrom(result);
                // The key the daemon indexes this manager under: the request's sessionKey, else
                // (a shared, URI-keyed manager) the URI it was asked for.
                _registry.Register(connectedSmId, transportConfig ?? new LocalTransportConfig(),
                    sessionKey ?? "uri:" + (connectionUri ?? connectionKind ?? ""), daemonInstanceId);
                // The daemon these sessions were started under, so a later reconcile can tell
                // that daemon restarting from a session ending (SessionReconciler).
                _registry.Daemons.Note((transportConfig ?? new LocalTransportConfig()).ConnectionKey,
                    daemonInstanceId);
                // Which connection of ours the host knows us by, so that after a drop the next one can
                // tell the host the old one is dead (EventBridge: client.supersede).
                _registry.BridgeClients.Note((transportConfig ?? new LocalTransportConfig()).ConnectionKey,
                    bridge.ClientId);
                // Those it replaced are of its own connection (SessionTransportRegistry.Supersession), so on its own computer.
                RetireSuperseded(bridge, connectedSmId, LeftRunning.Read(result, transportConfig ?? new LocalTransportConfig()));
                // DESIGN-1a: wire with session ID so every forwarded notification carries it.
                _wire(bridge, connectedSmId);
            }
        }

        var merged = MessageSenderReplyExtensions.Flatten(result);
        // The config's own answers. The page used to re-derive both from the URI it had sent,
        // which cannot know what the backend filled in: a default-distro wsl:// keyed as local,
        // and a workspace URI without a port or user never matched its connection's state.
        var connectedConfig = transportConfig ?? new LocalTransportConfig();
        merged["connectionKey"] = connectedConfig.ConnectionKey;
        merged["hostLabel"] = connectedConfig.HostLabel;
        // The computer's name, decided here from what its daemon said it is called (ComputerName).
        // Remembered per key so sm:active-list names an adopted manager's host the same way.
        var computerName = connectedConfig.ComputerNameFor(ReportedHostName(result));
        merged["computerName"] = computerName;
        _registry.ComputerNames.Note(connectedConfig.ConnectionKey, computerName);
        if (profileId is not null) merged["profileId"] = profileId;

        // The request's ids (correlation id among them) so the frontend can match the answer.
        scope.Result(merged);

        // Usage statistics: which kind of session, and how long the connect took, as ranges (a no-op without consent).
        var sessionKind = SessionKindOf(connectedConfig.Kind);
        Telemetry.AppTelemetry.Count("session." + sessionKind);
        Telemetry.AppTelemetry.Time("connect." + sessionKind, connectWatch.Elapsed);

        // Capability plane: on connect success the GUI negotiates the host's advertised
        // set so feature UI can enable/disable per session (tmux-style, survives reconnect).
        // NegotiateCapabilitiesAsync rethrows OperationCanceledException so the reconnect
        // loop can observe cancellation; the initial connect path has no such loop, so catch
        // it here to avoid an unobserved task exception if the connect is cancelled
        // mid-negotiation (consistent with the logged-not-fatal policy above).
        try
        {
            await NegotiateCapabilitiesAsync(_sender, bridge, connectedSmId);
        }
        catch (OperationCanceledException)
        {
            DiagnosticLog.Log($"[SmHandler] capability negotiation cancelled for {connectedSmId}");
        }
    }

    /// <summary>The statistics word for a transport kind: local, wsl, ssh (SSH workspaces included) or other.</summary>
    internal static string SessionKindOf(string? kind) => kind switch
    {
        LocalTransportConfig.LocalKind => "local",
        "wsl" => "wsl",
        "workspace" or "ssh" => "ssh",
        MoshTransportConfig.Scheme => "mosh",
        _ => "other",
    };

    /// <summary>
    /// The host name the daemon reported in an <c>sm.connect</c> reply: <c>hostName</c>, else an
    /// older daemon's <c>env.hostname</c> (its machine name). Null when it said neither.
    /// </summary>
    internal static string? ReportedHostName(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        if (result.TryGetProperty("hostName", out var h) && h.ValueKind == JsonValueKind.String) return h.GetString();
        if (result.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object
            && env.TryGetProperty("hostname", out var eh) && eh.ValueKind == JsonValueKind.String)
            return eh.GetString();
        return null;
    }

    /// <summary>
    /// Retires the managers <paramref name="connectedSmId"/> replaced (see
    /// <see cref="SessionTransportRegistry.Supersession"/>). One answered by a different daemon
    /// instance on the same connection is gone with that daemon and is retired at once; one that
    /// merely shares this manager's key on the same daemon is asked about first
    /// (<see cref="SessionManagerRetirement.RetireIfGoneAsync"/>), in the background so the probe
    /// never delays <c>sm:connected</c>.
    /// <para>
    /// A daemon that replaced a crashed one and has terminals of it still to take over (<paramref name="left"/>) proves
    /// nothing about the crashed one's managers yet. They are asked about too, until it has them all: told at once, the
    /// page marked running terminals as lost and offered to start them a second time.
    /// </para>
    /// </summary>
    private void RetireSuperseded(ISessionBridge bridge, string connectedSmId, LeftRunning left)
    {
        var (retired, suspects) = _registry.Supersession(connectedSmId);
        if (!left.Any)
            foreach (var id in retired) RetireReplaced(id, connectedSmId);
        var asked = suspects.Select(id => (Id: id, Retire: (Action<string>)_registry.Unregister))
            .Concat(left.Any ? retired.Select(id => (Id: id, Retire: (Action<string>)(gone => RetireReplaced(gone, connectedSmId)))) : [])
            .Where(a => _asking.TryAdd(a.Id, 0)).ToList();
        if (asked.Count > 0) _ = Task.Run(() => AskUntilSettledAsync(bridge, asked));
    }

    private async Task AskUntilSettledAsync(ISessionBridge bridge, List<(string Id, Action<string> Retire)> asked)
    {
        try
        {
            while (asked.Count > 0)
            {
                var again = new List<(string, Action<string>)>();
                foreach (var a in asked)
                    if (await SessionManagerRetirement.AskAsync(_registry, bridge, a.Id, a.Retire, _stopped.Token).ConfigureAwait(false)
                        == SessionManagerRetirement.Answer.AskAgain) again.Add(a);
                    else _asking.TryRemove(a.Id, out _);
                asked = again;
                if (asked.Count > 0) await Task.Delay(AskAgainEvery, _stopped.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { } // the window's handler is gone
        finally { foreach (var a in asked) _asking.TryRemove(a.Id, out _); }
    }

    private void RetireReplaced(string id, string successor)
    {
        DiagnosticLog.Log($"[SmHandler] retiring {id[..Math.Min(8, id.Length)]}: its daemon was replaced");
        if (_registry.RetireWithDaemon(id, successor) is not { } retirement) return;
        // The page's panes still name this id. Told once, here, that its processes died with the
        // daemon, they become tombstones with Restart (and, after the user's own Replace, are
        // restarted) — instead of live-looking terminals whose every key is refused.
        _sender.Send("sm:retired", new
        {
            sessionManagerId = id,
            reason = BridgeRefusals.DaemonRestartedCode,
            connectionKey = retirement.ConnectionKey,
            previousDaemonInstanceId = retirement.DaemonInstanceId,
        });
    }

    /// <summary>
    /// The transport config a saved profile connects through —
    /// <see cref="TransportConfigProfileFactory.FromProfile"/>, the one profile→config mapping —
    /// or the reason it cannot, as text for the user. Never falls back to the URI: a profile that
    /// is gone or cannot connect is reported as that, because connecting the URI instead would
    /// quietly drop exactly the policy the profile was saved to carry.
    /// </summary>
    private TransportConfig? ResolveProfileConfig(string profileId, out string? refusal)
    {
        refusal = null;
        if (_store is null)
        {
            refusal = "Saved connection profiles are not available in this session.";
            return null;
        }

        ConnectionProfile? profile;
        try
        {
            profile = _store.GetConnectionProfile(profileId);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SmConnectHandler] reading profile {profileId} failed: {ex}");
            refusal = $"The saved connection could not be read: {ErrorSanitizer.ForClient(ex)}";
            return null;
        }

        if (profile is null)
        {
            refusal = "The saved connection this tab was opened from no longer exists. Open the connection again from the connection picker.";
            return null;
        }

        TransportConfig config;
        try
        {
            config = TransportConfigProfileFactory.FromProfile(profile) ?? new LocalTransportConfig();
        }
        catch (ArgumentException ex)
        {
            // The factory's own messages ("SSH profile requires a hostname") — composed for the user.
            refusal = $"The saved connection '{profile.Name}' cannot connect: {ErrorSanitizer.ForClient(ex)}";
            return null;
        }

        if (config is not LocalTransportConfig && _routes.ManagerFor(config) is null)
        {
            // Docker today: a container has no session server, and nothing yet opens a terminal
            // in one from a profile (the `/docker` command's host is not honoured either), so the
            // honest answer is that it cannot be opened — not "unrecognized URI", which is what
            // its docker:// reparse produced.
            refusal = $"'{profile.Name}' is a {profile.TransportKind} connection. Containers have no BeagleTerm " +
                      "session server, so saved container connections cannot be opened yet; run " +
                      "`docker exec -it <container> sh` in a terminal instead.";
            return null;
        }

        return config;
    }

    /// <summary>
    /// Negotiates the capability plane for a session and forwards the advertised set to the
    /// frontend as <c>capabilities:listed</c>. Failures are logged, not fatal — a session
    /// with no negotiated capabilities simply greys every plane feature. Shared with the
    /// reconnect path (tmux detach/reattach re-negotiates).
    /// </summary>
    internal static async Task NegotiateCapabilitiesAsync(MessageSender sender, ISessionBridge bridge,
        string? sessionManagerId)
    {
        if (sessionManagerId is null) return;

        try
        {
            var caps = await new CapabilityProxy(bridge).ListAsync();
            sender.Send("capabilities:listed", new
            {
                sessionManagerId,
                capabilities = caps.Capabilities
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SmHandler] capability negotiation failed for {sessionManagerId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Waits for <paramref name="manager"/> to announce a replacement for <paramref name="dead"/>
    /// (matched by host), or for it to give up. Returns null on give-up or timeout so the caller
    /// falls back to a plain re-acquire — the reconnect may also have finished before this
    /// subscribed, which the probe after subscribing catches: without it, a reconnect that landed
    /// in the window between the IOException and the subscription stalled the connect for the
    /// whole <see cref="DeadBridgeReconnectWait"/>.
    /// </summary>
    private async Task<ISessionBridge?> WaitForReplacementBridgeAsync(
        ISessionBridgeManager? manager, TransportConfig config, ISessionBridge dead)
    {
        if (manager is null) return null;

        var replaced = new TaskCompletionSource<ISessionBridge?>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<SessionBridgeReconnectedEventArgs> onReconnected = (_, e) =>
        {
            if (string.Equals(e.NewBridge.Host, dead.Host, StringComparison.Ordinal))
                replaced.TrySetResult(e.NewBridge);
        };
        EventHandler<SessionBridgeReconnectFailedEventArgs> onFailed = (_, _) => replaced.TrySetResult(null);

        using var tracker = new EventSubscriptionTracker();
        tracker.Track(() => manager.BridgeReconnected += onReconnected, () => manager.BridgeReconnected -= onReconnected);
        tracker.Track(() => manager.BridgeReconnectFailed += onFailed, () => manager.BridgeReconnectFailed -= onFailed);

        // The probe — AFTER subscribing, so a reconnect cannot slip between the two: either it
        // published before this line (the probe sees it) or after the subscription (the event
        // does). Never initiates a connect; a manager that cannot answer returns null.
        if (manager.TryGetConnectedBridge(config) is { } live
            && !ReferenceEquals(live, dead)
            && string.Equals(live.Host, dead.Host, StringComparison.Ordinal))
            return live;

        var completed = await Task.WhenAny(replaced.Task, Task.Delay(DeadBridgeReconnectWait));
        if (completed == replaced.Task) return await replaced.Task;

        DiagnosticLog.Log($"[SmHandler] no reconnect announced for {dead.Host} within {DeadBridgeReconnectWait.TotalSeconds:F0}s; re-acquiring");
        return null;
    }
}
