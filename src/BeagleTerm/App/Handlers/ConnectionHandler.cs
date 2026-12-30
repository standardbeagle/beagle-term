using System.Text.Json;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

internal sealed class ConnectionHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly PtySessionManager _ptySessionManager;

    /// <summary>
    /// The by-key connection controls (reconnect, cancel, disconnect). They are addressed to the
    /// managers as a set, so this handler does not know which transport a key is on — it used to
    /// call <c>WorkspaceConnectionManager.Default</c> directly for three of the four, which made
    /// each of them an SSH-only control that silently ignored every other key.
    /// </summary>
    private readonly ITransportResolver? _transportResolver;

    public ConnectionHandler(
        MessageSender sender,
        PtySessionManager ptySessionManager,
        ITransportResolver? transportResolver = null)
    {
        _transportResolver = transportResolver;
        _sender = sender;
        _ptySessionManager = ptySessionManager;
    }

    /// <summary>The most URIs one <c>connection:resolve</c> answers for.</summary>
    internal const int MaxResolveUris = 128;

    /// <summary>
    /// <c>connection:resolve {uris}</c> → <c>{hosts: [{uri, connectionKey, hostLabel, endpoints, addressed}]}</c>: the key each
    /// URI's connection would be reported under, WITHOUT connecting. A host listed from configuration
    /// (a pinned profile, a contributed machine) has to be keyed exactly as its connection will be once
    /// it connects, or it shows twice; the page must never derive a key, so it asks. The parse is
    /// <see cref="TransportConfig.Parse(string?)"/>, the one the connect runs (SSH config included). A URI
    /// that does not parse, or names no session server, is left out of the answer.
    ///
    /// <para>
    /// <c>endpoints</c> says where it goes: the login, address and port, through the SSH config and, for a name
    /// that is still not an address, a DNS lookup. Two URIs that share one are one host — an alias and the
    /// address a connection was made at have different keys, and the page listed the machine as connected and
    /// not connected at once. <c>addressed</c> is false when no address was found, so the page may ask again.
    /// </para>
    /// </summary>
    private async Task HandleConnectionResolveAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var parsed = new List<(string Uri, string Key, TransportConfig Config)>();
        if (payload.TryGetProperty("uris", out var urisEl) && urisEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in urisEl.EnumerateArray().Take(MaxResolveUris))
            {
                if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= 512 } uri) continue;
                TransportConfig? config;
                try { config = TransportConfig.Parse(uri); }
                catch (Exception ex) when (ex is ArgumentException or FormatException or IOException)
                {
                    DiagnosticLog.Log($"[ConnectionHandler] connection:resolve could not parse a URI: {ex.GetType().Name}");
                    continue;
                }
                if (config?.ConnectionKey is not { } key) continue;
                parsed.Add((uri, key, config));
            }
        }
        var hosts = await Task.WhenAll(parsed.Select(async p =>
        {
            var addresses = await AddressesOfAsync(p.Config.DialedHost).ConfigureAwait(false);
            var named = addresses.Count > 0 || p.Config.DialedHost is null ? addresses : [p.Config.DialedHost];
            return new Dictionary<string, object?>
            {
                ["uri"] = p.Uri, ["connectionKey"] = p.Key, ["hostLabel"] = p.Config.HostLabel,
                ["endpoints"] = named.Select(p.Config.EndpointAt).OfType<string>().ToArray(),
                ["addressed"] = addresses.Count > 0 || p.Config.DialedHost is null,
            };
        })).ConfigureAwait(false);
        _sender.Reply("connection:resolve", ids, new Dictionary<string, object?> { ["hosts"] = hosts });
    }

    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(2);

    /// <summary>A dialed host's addresses: itself when it is one, else what the name resolves to; none when it does not.</summary>
    private static async Task<IReadOnlyList<string>> AddressesOfAsync(string? host)
    {
        if (string.IsNullOrEmpty(host)) return [];
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return [literal.ToString()];
        using var budget = new CancellationTokenSource(LookupBudget);
        try
        {
            return (await System.Net.Dns.GetHostAddressesAsync(host, budget.Token).ConfigureAwait(false))
                // A name for this computer says nothing about which host it is.
                .Where(a => !System.Net.IPAddress.IsLoopback(a)).Select(a => a.ToString()).Distinct().ToList();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException or ArgumentException)
        {
            return [];
        }
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("connection:reconnect", p => { HandleConnectionReconnect(p); return Task.CompletedTask; });
        register("connection:cancelReconnect", p => { HandleConnectionCancelReconnect(p); return Task.CompletedTask; });
        register("connection:replaceServer", p => { HandleReplaceOlderServer(p); return Task.CompletedTask; });
        register("connection:cancelReplace", p => { HandleCancelPendingReplace(p); return Task.CompletedTask; });
        register("connection:replacePreview", HandleReplacePreviewAsync);
        register("connection:replaceFlows", p => { HandleReplaceFlows(p); return Task.CompletedTask; });
        register("connection:drainStartNow", p => { HandleDrainStartNow(p); return Task.CompletedTask; });
        register("connection:detach", p => { HandleConnectionDetach(p); return Task.CompletedTask; });
        register("connection:disconnects", p => { HandleDisconnects(p); return Task.CompletedTask; });
        register("connection:resolve", p => Task.Run(() => HandleConnectionResolveAsync(p)));
        // DESIGN-2: Cancel an in-progress initial bootstrap. Tries both workspace
        // and WSL managers; at most one will have a live in-progress CTS for the key.
        register("workspace:cancel", p => { HandleWorkspaceCancel(p); return Task.CompletedTask; });
        register("connection:allowInstall", p => { HandleAllowInstall(p); return Task.CompletedTask; });
        register("connection:plainSsh", p => { HandlePlainSsh(p); return Task.CompletedTask; });
        // pty:reattach lives HERE rather than in PtyMessageHandler because what it drives is
        // connection lifecycle, not terminal I/O: it re-runs the bridge-level session.attach that
        // a link loss interrupted. Everything in PtyMessageHandler talks to a session that is
        // already reachable; this one is the way back when it is not.
        register("pty:reattach", HandlePtyReattachAsync);
    }

    /// <summary>
    /// How long a Retry may spend getting a bridge and completing <c>session.attach</c> before it
    /// is reported as failed. Bounded on purpose: <c>GetOrCreateBridgeAsync</c> will sit through a
    /// full connect (SSH 120 s / WSL 180 s) and the user is staring at a frozen pane meanwhile.
    /// Generous enough for a warm reconnect, short enough to answer.
    /// </summary>
    private static readonly TimeSpan ReattachDeadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// User-driven Retry for a pane frozen by <c>pty:unverified</c>.
    ///
    /// <para>The frontend could previously only send <c>pty:foreground</c>, which resolves an
    /// already-live session and cannot make a transport re-run its attach — so Retry on the one
    /// state it exists for did nothing. This asks the transport itself.</para>
    ///
    /// <para>Answers <c>pty:reattached</c> (its own name, not <c>pty:foregrounded</c>, so the
    /// frontend can tell a recovered session from a foregrounded one) or
    /// <c>pty:reattach:error</c>. A refusal is NOT an exit: the transport raises
    /// <c>SessionUnverified</c> again — arriving at the frontend as a fresh <c>pty:unverified</c>
    /// — and the session record stays exactly where it was.</para>
    /// </summary>
    private async Task HandlePtyReattachAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = payload.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;

        if (string.IsNullOrEmpty(sessionId))
        {
            _sender.ReplyError("pty:reattach", ids, "pty:reattach requires sessionId");
            return;
        }

        var session = _ptySessionManager.GetSession(sessionId);
        if (session is null)
        {
            _sender.ReplyError("pty:reattach", ids, $"PTY session not found: {sessionId}");
            return;
        }

        if (!session.SupportsReattach)
        {
            // A local PTY owns its child directly; there is no daemon to re-attach to, and
            // pretending otherwise would answer success for a no-op.
            _sender.ReplyError("pty:reattach", ids, "This session's transport cannot be re-attached");
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(ReattachDeadline);
            var reattached = await session.TryReattachAsync(cts.Token);

            if (!reattached)
            {
                DiagnosticLog.Log($"[ConnectionHandler] pty:reattach refused for {sessionId}");
                _sender.ReplyError("pty:reattach", ids,
                    "The host would not hand this session back. It may have been taken over, or have exited.");
                return;
            }

            DiagnosticLog.Log($"[ConnectionHandler] pty:reattach succeeded for {sessionId}");
            _sender.ReplyAs("pty:reattached", ids, new Dictionary<string, object?>
            {
                ["sessionId"] = session.Id,
                ["pid"] = session.Pid,
                ["host"] = session.Host,
                ["transport"] = session.TransportKind,
                ["isRunning"] = session.IsRunning
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ConnectionHandler] pty:reattach failed for {sessionId}: {ex.Message}");
            _sender.ReplyError("pty:reattach", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleConnectionReconnect(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:reconnect", RequestIds.From(payload), "connection:reconnect requires connectionKey");
            return;
        }

        // Nothing to restart is not nothing to connect: a host the user disconnected keeps no loop and, with its tabs
        // closed, no session either, and lifting the disconnect alone left it down with "nothing to reconnect".
        var triggered = _transportResolver is { } hosts
            && (hosts.TriggerReconnect(connectionKey) || hosts.ConnectAgain(connectionKey));
        if (!triggered)
        {
            DiagnosticLog.Log($"[ConnectionHandler] connection:reconnect: no manager restarted key '{connectionKey}'");
        }
        // Answered either way: the connection controls are how a user gets out of a stuck
        // connect, and a control that cannot say whether it did anything reads as one that hung.
        _sender.Reply("connection:reconnect", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey, ["triggered"] = triggered });
    }

    /// <summary>
    /// "Replace it now" on a connection that kept an older session server
    /// (<c>connection:olderServerAttached</c>). The click is the approval; the replacement runs in the
    /// background and reports through ordinary connection state. Answered either way, saying
    /// whether anything was started.
    /// </summary>
    private void HandleReplaceOlderServer(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:replaceServer", ids, "connection:replaceServer requires connectionKey");
            return;
        }

        // `when`: "idle" (the daemon waits, with no deadline, for no terminal to be working or waiting for input),
        // "now" (the daemon warns every terminal and proceeds after its grace — the default). `immediately`: the force
        // behaviour — no warning to the terminals on the host, no wait for them.
        var immediately = payload.TryGetProperty("immediately", out var imm) && imm.ValueKind == JsonValueKind.True;
        var when = payload.TryGetProperty("when", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
        var mode = immediately ? ServerReplaceMode.Immediately
            : when == "idle" ? ServerReplaceMode.WhenIdle
            : ServerReplaceMode.Warned;
        var started = _transportResolver?.ReplaceOlderServer(connectionKey, mode) ?? false;
        DiagnosticLog.Log($"[ConnectionHandler] connection:replaceServer ({mode}) for '{connectionKey}': " +
                          (started ? "replacing the older session server" : "nothing to replace"));
        _sender.Reply("connection:replaceServer", ids,
            new Dictionary<string, object?>
            {
                ["connectionKey"] = connectionKey,
                ["started"] = started,
                ["when"] = mode == ServerReplaceMode.WhenIdle ? "idle" : "now",
            });
    }

    /// <summary>"Keep older server" on a replace that is waiting for idle: the wait ends and the daemon's plan is cancelled.</summary>
    private void HandleCancelPendingReplace(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:cancelReplace", ids, "connection:cancelReplace requires connectionKey");
            return;
        }
        var planId = payload.TryGetProperty("planId", out var pi) ? pi.GetString() : null;
        var cancelled = _transportResolver?.CancelPendingReplace(connectionKey, planId) ?? false;
        DiagnosticLog.Log($"[ConnectionHandler] connection:cancelReplace for '{connectionKey}': {(cancelled ? "cancelled" : "nothing waiting")}");
        _sender.Reply("connection:cancelReplace", ids,
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey, ["cancelled"] = cancelled });
    }

    /// <summary>Where held work and replace flows live (<see cref="ReplaceFlows"/>). Process-wide; a test gives its own.</summary>
    internal ReplaceFlows Flows { get; init; } = ReplaceFlows.Default;

    /// <summary>
    /// Every replace flow still worth showing and every held request, whole: what a page that (re)loaded mid-flow renders
    /// its Drain / Replace / Continue state from. The flows and holds are the backend's; a reload loses neither.
    /// </summary>
    private void HandleReplaceFlows(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var flows = Flows.Flows();
        var byKey = flows.ToDictionary(f => f.ConnectionKey, StringComparer.Ordinal);
        _sender.Reply("connection:replaceFlows", ids, new Dictionary<string, object?>
        {
            ["flows"] = flows.Select(f => f.Wire()).ToArray(),
            ["held"] = Flows.Held().Select(h => ReplaceFlows.HeldWire(h, byKey.GetValueOrDefault(h.Key))).ToArray(),
        });
    }

    /// <summary>"Start now on the current server" on one held request: decided for that request only, by the user.</summary>
    private void HandleDrainStartNow(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("heldId", out var h) && h.ValueKind == System.Text.Json.JsonValueKind.String ? h.GetString()
            : payload.TryGetProperty("heldCorrelationId", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString() : null;
        if (string.IsNullOrEmpty(id))
        {
            _sender.ReplyError("connection:drainStartNow", ids, "connection:drainStartNow requires heldId or heldCorrelationId");
            return;
        }
        var started = Flows.StartNow(id);
        DiagnosticLog.Log($"[ConnectionHandler] connection:drainStartNow: {(started ? "starting a held request now" : "nothing held under that id")}");
        _sender.Reply("connection:drainStartNow", ids, new Dictionary<string, object?> { ["started"] = started });
    }

    /// <summary>
    /// What replacing a host's server would end, from the daemon there (<c>server.shutdownPreview</c>): every live terminal
    /// with its activity state and the counts. The window words it; the daemon is the one that knows.
    /// </summary>
    private async Task HandleReplacePreviewAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:replacePreview", ids, "connection:replacePreview requires connectionKey");
            return;
        }
        System.Text.Json.JsonElement? preview = null;
        if (_transportResolver is { } resolver)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { preview = await resolver.PreviewReplaceAsync(connectionKey, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { preview = null; }
        }
        if (preview is not { } p)
        {
            _sender.ReplyError("connection:replacePreview", ids, $"Could not ask {connectionKey} what is running on it");
            return;
        }
        var fields = MessageSenderReplyExtensions.Flatten(p);
        fields["connectionKey"] = connectionKey;
        _sender.Reply("connection:replacePreview", ids, fields);
    }

    private void HandleConnectionCancelReconnect(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:cancelReconnect", RequestIds.From(payload), "connection:cancelReconnect requires connectionKey");
            return;
        }

        _transportResolver?.CancelReconnect(connectionKey);
        _sender.Reply("connection:cancelReconnect", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey });
    }

    /// <summary>
    /// The user's yes to putting the session server on a host that has none (<c>HostSetupKind.FirstInstall</c>). It
    /// connects nothing: the window's own retry does, so every tab waiting for the host comes back the usual way.
    /// </summary>
    private void HandleAllowInstall(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:allowInstall", ids, "connection:allowInstall requires connectionKey");
            return;
        }
        var allowed = _transportResolver?.SetInstallAllowed(connectionKey, true) ?? false;
        DiagnosticLog.Log($"[ConnectionHandler] connection:allowInstall for '{connectionKey}': {(allowed ? "allowed" : "no such host")}");
        _sender.Reply("connection:allowInstall", ids,
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey, ["allowed"] = allowed });
    }

    /// <summary>
    /// Plain SSH instead: takes a yes back, ends a connect in flight (an upload stops there), and answers with the
    /// command line of the user's own <c>ssh</c> to that host, for the window to open.
    /// </summary>
    private void HandlePlainSsh(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:plainSsh", ids, "connection:plainSsh requires connectionKey");
            return;
        }
        _transportResolver?.SetInstallAllowed(connectionKey, false);
        var cancelled = _transportResolver?.CancelConnect(connectionKey) ?? false;
        // A host that was connected before is brought back by its reconnect loop, which CancelConnect does not reach.
        _transportResolver?.CancelReconnect(connectionKey);
        _sender.Reply("connection:plainSsh", ids, new Dictionary<string, object?>
        {
            ["connectionKey"] = connectionKey,
            ["cancelled"] = cancelled,
            ["terminal"] = _transportResolver?.PlainTerminal(connectionKey),
        });
    }

    private void HandleWorkspaceCancel(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("workspace:cancel", RequestIds.From(payload), "workspace:cancel requires connectionKey");
            return;
        }

        // A yes to the first install ends with the connect it was given for: the next one asks again.
        _transportResolver?.SetInstallAllowed(connectionKey, false);
        var cancelled = _transportResolver?.CancelConnect(connectionKey) ?? false;

        DiagnosticLog.Log($"[ConnectionHandler] workspace:cancel key={connectionKey} cancelled={cancelled}");
        _sender.Reply("workspace:cancel", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey, ["cancelled"] = cancelled });
    }

    private void HandleConnectionDetach(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:detach", RequestIds.From(payload), "connection:detach requires connectionKey");
            return;
        }

        DiagnosticLog.Log($"[ConnectionHandler] connection:detach: gracefully disconnecting '{connectionKey}'");

        // Graceful disconnect: closes the connection, removes it from the cache, cancels reconnect,
        // fires the Disconnected state. Does NOT trigger auto-reconnect.
        // The window names its own press, so what the user opens next can say it came after it (UserOpen).
        var disconnectId = payload.TryGetProperty("disconnectId", out var id) && UserOpen.IsId(id) ? id.GetString() : null;
        _transportResolver?.Disconnect(connectionKey, disconnectId);
        _sender.Reply("connection:detach", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey });
    }

    /// <summary>
    /// The hosts the user has disconnected, and the connected ones that keep an early build, for a window that was not
    /// there to hear it (a reload, a lost link).
    /// </summary>
    private void HandleDisconnects(JsonElement payload)
        => _sender.Reply("connection:disconnects", RequestIds.From(payload), new Dictionary<string, object?>
        {
            ["held"] = (_transportResolver?.DisconnectedByUser ?? new Dictionary<string, string>())
                .Select(h => new { connectionKey = h.Key, disconnectId = h.Value }).ToArray(),
            ["earlyBuilds"] = (_transportResolver?.EarlyBuilds ?? new Dictionary<string, BeagleTerm.Utilities.EarlyBuildMark>())
                .Select(h => new { connectionKey = h.Key, build = h.Value.Build, until = h.Value.Until.ToUnixTimeMilliseconds() }).ToArray(),
        });
}
