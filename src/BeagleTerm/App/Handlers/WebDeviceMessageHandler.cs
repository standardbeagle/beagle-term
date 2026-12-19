using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The new-device approval card in the desktop window (docs/design/web-client/W3-contract.md §2.2). Each session
/// server the window is attached to holds the open questions its web host asked (<c>webdevice.*</c>): this
/// computer's, and — for a web host on a computer with no desktop window, a server reached over SSH — that
/// computer's (DESIGN.md, "Pairing from another computer"). This relays them to the page, each tagged with its host,
/// and the user's answer back to the session server that asked, declaring this backend's window
/// (<see cref="Window"/>) on every request: a session server answers only a LOCAL window, so the web host's own
/// router, a remote window, can never approve — on any host.
///
/// <list type="bullet">
/// <item><c>webdevice:pending</c> → <c>webdevice:pending:result {requests}</c> (a page that just mounted)</item>
/// <item><c>webdevice:answer {id, connectionKey?, allow, fullTerminal?, approve?}</c> →
/// <c>webdevice:answer:result {answered}</c> (<c>connectionKey</c>: the host the card came from, absent for this
/// computer; <c>fullTerminal</c>: the card's "Full terminal" box — the device may type into plain shells;
/// <c>approve</c>: its "Approve with Face ID" box — consent cards, each verified on the phone; both off by default)</item>
/// <item><c>webdevice:changed {requests}</c> — pushed whenever any host's open questions change</item>
/// </list>
/// Each request is <c>{id, label, fingerprint, expiresAt, connectionKey, hostLabel}</c>; <c>hostLabel</c> is null
/// for this computer.
/// </summary>
internal sealed class WebDeviceMessageHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _localBridge;
    private readonly HostBridges? _hosts;
    private readonly EventSubscriptionTracker _tracker = new();
    private readonly ConcurrentDictionary<ISessionBridge, IDisposable> _wired = new(ReferenceEqualityComparer.Instance);
    /// <summary>The open questions per host, as each host last said; merged for the page.</summary>
    private readonly ConcurrentDictionary<string, object[]> _byHost = new(StringComparer.Ordinal);

    public WebDeviceMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge,
        HostBridges? hosts = null)
    {
        _sender = sender;
        _localBridge = localBridge;
        _hosts = hosts;
    }

    /// <summary>Which window this backend is (the desktop window: local).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("webdevice:pending", PendingAsync);
        register("webdevice:answer", AnswerAsync);
    }

    /// <summary>This computer's session server: subscribed once per bridge object (a daemon restart makes a new bridge).</summary>
    public void WireIfNeeded(ISessionBridge bridge) => Wire(bridge, TransportConfig.LocalConnectionKey, null);

    /// <summary>
    /// Another computer's session server (<see cref="HostBridges.OtherComputers"/>): subscribed once per bridge, and
    /// asked at once what is open there — a card raised before this window attached is shown too.
    /// </summary>
    public void WireHost(HostBridge host)
    {
        if (Wire(host.Bridge, host.ConnectionKey, host.HostLabel)) _ = RefreshHostAsync(host);
    }

    private bool Wire(ISessionBridge bridge, string connectionKey, string? hostLabel)
    {
        if (_wired.ContainsKey(bridge)) return false;
        EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) =>
        {
            if (e.Method != "webdevice.changed" || e.Params is not { ValueKind: JsonValueKind.Object } p) return;
            _byHost[connectionKey] = Requests(p, connectionKey, hostLabel);
            Push();
        };
        var subscription = _tracker.Track(
            () => bridge.NotificationReceived += onNotification,
            () => bridge.NotificationReceived -= onNotification);
        if (!_wired.TryAdd(bridge, subscription))
        {
            subscription.Dispose();
            return false;
        }
        return true;
    }

    private void Push() => _sender.Send("webdevice:changed", new Dictionary<string, object?> { ["requests"] = Merged() });

    private object[] Merged() => _byHost.Values.SelectMany(r => r).Take(16).ToArray();

    private async Task RefreshHostAsync(HostBridge host)
    {
        _byHost[host.ConnectionKey] = await AskAsync(host.Bridge, host.ConnectionKey, host.HostLabel).ConfigureAwait(false);
        Push();
    }

    /// <summary>What a host has open; nothing for a host that cannot say (gone, or a session server from before this).</summary>
    private async Task<object[]> AskAsync(ISessionBridge bridge, string connectionKey, string? hostLabel)
    {
        try
        {
            var response = await bridge.SendRequestAsync("webdevice.pending", Window.Params(), CancellationToken.None).ConfigureAwait(false);
            return response.Error is null && response.Result is { ValueKind: JsonValueKind.Object } r
                ? Requests(r, connectionKey, hostLabel)
                : [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebDevice] pending on {connectionKey} failed: {ex.GetType().Name}");
            return [];
        }
    }

    private async Task PendingAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        ISessionBridge local;
        try
        {
            local = await _localBridge(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebDevice] pending failed: {ex.GetType().Name}");
            _sender.ReplyError("webdevice:pending", ids, "The session server is not reachable.");
            return;
        }
        WireIfNeeded(local);
        var hosts = _hosts?.OtherComputers() ?? [];
        foreach (var h in hosts) Wire(h.Bridge, h.ConnectionKey, h.HostLabel);
        var asks = hosts.Select(h => (Key: h.ConnectionKey, Task: AskAsync(h.Bridge, h.ConnectionKey, h.HostLabel)))
            .Prepend((Key: TransportConfig.LocalConnectionKey, Task: AskAsync(local, TransportConfig.LocalConnectionKey, null)))
            .ToArray();
        await Task.WhenAll(asks.Select(a => a.Task));
        foreach (var (key, task) in asks) _byHost[key] = await task;
        // A host this window no longer reaches has nothing open that it could answer.
        foreach (var key in _byHost.Keys)
            if (!asks.Any(a => a.Key == key)) _byHost.TryRemove(key, out _);
        _sender.Reply("webdevice:pending", ids, new Dictionary<string, object?> { ["requests"] = Merged() });
    }

    private async Task AnswerAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
        var connectionKey = payload.TryGetProperty("connectionKey", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        var allow = payload.TryGetProperty("allow", out var a) && a.ValueKind == JsonValueKind.True;
        var fullTerminal = allow && payload.TryGetProperty("fullTerminal", out var f) && f.ValueKind == JsonValueKind.True;
        var approve = allow && payload.TryGetProperty("approve", out var ap) && ap.ValueKind == JsonValueKind.True;
        if (id is not { Length: > 0 and <= 64 })
        {
            _sender.ReplyError("webdevice:answer", ids, "Which request?");
            return;
        }
        try
        {
            ISessionBridge bridge;
            if (connectionKey is null or TransportConfig.LocalConnectionKey) bridge = await _localBridge(CancellationToken.None);
            else if (_hosts?.Get(connectionKey) is { } host) bridge = host.Bridge;
            else
            {
                _sender.ReplyError("webdevice:answer", ids, "That computer is not connected any more.");
                return;
            }
            var args = Window.Into(new Dictionary<string, object?> { ["id"] = id, ["allow"] = allow, ["fullTerminal"] = fullTerminal, ["approve"] = approve });
            var response = await bridge.SendRequestAsync("webdevice.answer", args, CancellationToken.None);
            if (response.Error is not null)
            {
                _sender.ReplyError("webdevice:answer", ids, "That request is no longer open.");
                return;
            }
            _sender.Reply("webdevice:answer", ids, new Dictionary<string, object?> { ["answered"] = true });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebDevice] answer failed: {ex.GetType().Name}");
            _sender.ReplyError("webdevice:answer", ids, "The session server is not reachable.");
        }
    }

    /// <summary>Only the fields the card shows, re-read rather than passed through, and the host they came from.</summary>
    private static object[] Requests(JsonElement result, string connectionKey, string? hostLabel)
    {
        if (!result.TryGetProperty("requests", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return list.EnumerateArray().Take(16)
            .Where(e => e.ValueKind == JsonValueKind.Object && S(e, "id") is not null)
            .Select(e => (object)new
            {
                id = S(e, "id"), label = S(e, "label"), fingerprint = S(e, "fingerprint"), expiresAt = S(e, "expiresAt"),
                connectionKey, hostLabel,
            })
            .ToArray();
    }

    public void Dispose()
    {
        foreach (var s in _wired.Values) s.Dispose();
        _wired.Clear();
        _tracker.Dispose();
    }
}
