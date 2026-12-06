using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The new-device approval card in the desktop window (docs/design/web-client/W3-contract.md §2.2). The local
/// session server holds the open questions (<c>webdevice.*</c>, asked by the web host); this relays them to the
/// page and the user's answer back, declaring this backend's window (<see cref="Window"/>) on every request —
/// the daemon answers only a LOCAL window, so the web host's own router, a remote window, can never approve.
///
/// <list type="bullet">
/// <item><c>webdevice:pending</c> → <c>webdevice:pending:result {requests}</c> (a page that just mounted)</item>
/// <item><c>webdevice:answer {id, allow, fullTerminal?, approve?}</c> → <c>webdevice:answer:result {answered}</c>
/// (<c>fullTerminal</c>: the card's "Full terminal" box — the device may type into plain shells; <c>approve</c>: its
/// "Approve with Face ID" box — consent cards, each verified on the phone; both off by default)</item>
/// <item><c>webdevice:changed {requests}</c> — pushed whenever the daemon's open questions change</item>
/// </list>
/// </summary>
internal sealed class WebDeviceMessageHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _localBridge;
    private readonly EventSubscriptionTracker _tracker = new();
    private readonly ConcurrentDictionary<ISessionBridge, IDisposable> _wired = new(ReferenceEqualityComparer.Instance);

    public WebDeviceMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge)
    {
        _sender = sender;
        _localBridge = localBridge;
    }

    /// <summary>Which window this backend is (the desktop window: local).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("webdevice:pending", PendingAsync);
        register("webdevice:answer", AnswerAsync);
    }

    /// <summary>
    /// Subscribes to a local bridge's <c>webdevice.changed</c> once per bridge object (a daemon restart makes a
    /// new bridge), and tells the page what is open on it now.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge)
    {
        if (_wired.ContainsKey(bridge)) return;
        EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) =>
        {
            if (e.Method != "webdevice.changed" || e.Params is not { ValueKind: JsonValueKind.Object } p) return;
            _sender.Send("webdevice:changed", new Dictionary<string, object?> { ["requests"] = Requests(p) });
        };
        var subscription = _tracker.Track(
            () => bridge.NotificationReceived += onNotification,
            () => bridge.NotificationReceived -= onNotification);
        if (!_wired.TryAdd(bridge, subscription)) subscription.Dispose();
    }

    private async Task PendingAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var bridge = await _localBridge(CancellationToken.None);
            WireIfNeeded(bridge);
            var response = await bridge.SendRequestAsync("webdevice.pending", Window.Params(), CancellationToken.None);
            if (response.Error is not null || response.Result is not { ValueKind: JsonValueKind.Object } r)
            {
                _sender.Reply("webdevice:pending", ids, new Dictionary<string, object?> { ["requests"] = Array.Empty<object>() });
                return;
            }
            _sender.Reply("webdevice:pending", ids, new Dictionary<string, object?> { ["requests"] = Requests(r) });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebDevice] pending failed: {ex.GetType().Name}");
            _sender.ReplyError("webdevice:pending", ids, "The session server is not reachable.");
        }
    }

    private async Task AnswerAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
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
            var bridge = await _localBridge(CancellationToken.None);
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

    /// <summary>Only the fields the card shows, re-read rather than passed through.</summary>
    private static object[] Requests(JsonElement result)
    {
        if (!result.TryGetProperty("requests", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return list.EnumerateArray().Take(16)
            .Where(e => e.ValueKind == JsonValueKind.Object && S(e, "id") is not null)
            .Select(e => (object)new { id = S(e, "id"), label = S(e, "label"), fingerprint = S(e, "fingerprint"), expiresAt = S(e, "expiresAt") })
            .ToArray();
    }

    public void Dispose()
    {
        foreach (var s in _wired.Values) s.Dispose();
        _wired.Clear();
        _tracker.Dispose();
    }
}
