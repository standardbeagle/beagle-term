using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's half of the mailbox across hosts (docs/features/process-messaging.md, "Across hosts"). A
/// daemon cannot reach another host's daemon; this window can. A daemon hands a request it cannot answer
/// itself to this window as <c>msg.forwardRequested {forwardId, op, host?, params, from?}</c>, and this answers
/// <c>msg.forwardResult</c> on the bridge it came from:
/// <list type="bullet">
/// <item><c>send</c> — asked only by a daemon too old to keep a message for another host itself (a newer one's are carried by
/// <see cref="DeliveryCourier"/>): resolves <c>host</c> (<see cref="MessageHosts"/>) and has that host's daemon enqueue the
/// message (<c>msg.relay</c>). The sender is what the asking daemon proved (<c>from</c>), with the host set HERE,
/// from the bridge the request ARRIVED on — never a host the request names.</item>
/// <item><c>status</c> — asks that host's daemon <c>msg.status</c> for message ids it issued.</item>
/// <item><c>directory</c> — every host's <c>msg.directory</c>, each labelled, the asking host marked <c>self</c>.</item>
/// </list>
/// Failures are a word from the daemon's fixed set (<c>MessageRpcHandler.RemoteReasons</c>), never free text.
/// </summary>
internal sealed partial class DaemonDesktopBackend
{
    /// <summary>The reasons a target daemon's refusal may be passed back as; anything else is <c>refused</c>.</summary>
    private static readonly HashSet<string> MessageRelayReasons =
        ["no-recipient", "ambiguous", "mailbox-full", "store-full", "too-large", "remote-address", "bad-sender", "bad-label", "bad-ids"];

    private static readonly TimeSpan MessageRelayBudget = TimeSpan.FromSeconds(20);

    /// <summary>This computer's name in message addresses. Test seam.</summary>
    internal string MachineName { get; init; } = Environment.MachineName;

    private DeliveryCourier? _courier;

    /// <summary>
    /// Carries messages between the connected hosts; null in a remote window: the web host's is <see cref="RemoteAccess.PhoneCourier"/>.
    /// Read under <see cref="_liveGate"/>.
    /// </summary>
    private DeliveryCourier? Courier => Window.IsRemote ? null : _courier ??= new DeliveryCourier(Window, MachineName, CourierTime, CourierKey);

    /// <summary>The key this computer's phone service is known by (<see cref="Messaging.CourierProof"/>); null tells no host of one.</summary>
    internal Func<string?>? CourierKey { get; init; }

    /// <summary>The clock of the courier's retries. Test seam.</summary>
    internal TimeProvider CourierTime { get; init; } = TimeProvider.System;

    /// <summary>Every host this window can reach now: this computer, each subscribed bridge, each desktop's owner.</summary>
    private List<string?> MessageHostCandidates()
    {
        var hosts = new HashSet<string?> { null };
        foreach (var h in _desktopHost.Values) hosts.Add(h);
        lock (_liveGate) foreach (var k in _live.Keys) hosts.Add(k == LocalKey ? null : k);
        return [.. hosts];
    }

    private async Task PerformMessageForwardAsync(string? host, ISessionBridge from, JsonElement p)
    {
        var forwardId = Str(p, "forwardId");
        if (string.IsNullOrEmpty(forwardId)) return;
        (bool Ok, object? Result, string? Reason, string? Detail) answer;
        try
        {
            answer = Str(p, "op") switch
            {
                "send" => await RelaySendAsync(host, p).ConfigureAwait(false),
                "status" => await RelayStatusAsync(p).ConfigureAwait(false),
                "directory" => (true, await AllDirectoriesAsync(host).ConfigureAwait(false), null, null),
                _ => (false, null, "refused", null),
            };
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] message forward failed: {ex.GetType().Name}");
            answer = (false, null, "refused", null);
        }
        try
        {
            await from.SendRequestAsync("msg.forwardResult", new
            {
                forwardId,
                ok = answer.Ok,
                result = answer.Ok ? answer.Result : null,
                reason = answer.Ok ? null : answer.Reason,
                detail = answer.Ok ? null : answer.Detail,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] msg.forwardResult not delivered: {ex.GetType().Name}");
        }
    }

    private (string? Host, string? Reason) ResolveMessageHost(string? reference) =>
        string.IsNullOrEmpty(reference)
            ? (null, "no-host")
            : MessageHosts.Resolve(MessageHostCandidates(), reference, MachineName) switch
            {
                (MessageHosts.Match.One, var h) => (h, null),
                (MessageHosts.Match.Many, _) => (null, "ambiguous-host"),
                _ => (null, "no-host"),
            };

    /// <summary>One request to a host's daemon, its refusal reduced to a word from <see cref="MessageRelayReasons"/>.</summary>
    private async Task<(bool Ok, JsonElement? Result, string? Reason, string? Detail)> MessageCallAsync(string? host, string method,
        Dictionary<string, object?> args)
    {
        using var cts = new CancellationTokenSource(MessageRelayBudget);
        ISessionBridge bridge;
        try { bridge = await _acquire(host, cts.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] {method}: {host ?? LocalKey} unreachable: {ex.GetType().Name}");
            return (false, null, "unreachable", null);
        }
        EnsureLive(host, bridge);
        Window.Into(args);
        JsonRpcResponse r;
        try { r = await bridge.SendRequestAsync(method, args, cts.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] {method} on {host ?? LocalKey} failed: {ex.GetType().Name}");
            return (false, null, "unreachable", null);
        }
        if (r.Error is { } error)
        {
            if (error.Code == -32601) return (false, null, "unsupported", null);
            var why = error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var w)
                && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            // Candidates of an ambiguous name are addresses the target daemon chose to show; pass them on as detail.
            var detail = error.Data is { ValueKind: JsonValueKind.Object } d2 && d2.TryGetProperty("candidates", out var c)
                && c.ValueKind == JsonValueKind.Array
                ? string.Join(", ", c.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Take(16).Select(e => e.GetString()))
                : null;
            return (false, null, why is not null && MessageRelayReasons.Contains(why) ? why : "refused", detail);
        }
        return (true, r.Result, null, null);
    }

    private async Task<(bool, object?, string?, string?)> RelaySendAsync(string? arrivedOn, JsonElement p)
    {
        var (target, why) = ResolveMessageHost(Str(p, "host"));
        if (why is not null) return (false, null, why, null);
        if (!p.TryGetProperty("params", out var ps) || ps.ValueKind != JsonValueKind.Object
            || !p.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.Object)
            return (false, null, "refused", null);

        // The sender as the asking daemon proved it; its host is the bridge this ARRIVED on.
        var sender = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var name in new[] { "address", "processId", "paneId", "name" })
            if (Str(from, name) is { } v) sender[name] = v;
        sender["verified"] = from.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.True;
        sender["host"] = MessageHosts.Label(arrivedOn, MachineName);

        var args = new Dictionary<string, object?>(StringComparer.Ordinal) { ["from"] = sender };
        foreach (var name in new[] { "to", "text", "thread", "label" })
            if (Str(ps, name) is { } v) args[name] = v;
        var (ok, result, reason, detail) = await MessageCallAsync(target, "msg.relay", args).ConfigureAwait(false);
        if (!ok || result is not { ValueKind: JsonValueKind.Object } res) return (false, null, reason, detail);
        var node = JsonNode.Parse(res.GetRawText())!.AsObject();
        node["host"] = MessageHosts.Label(target, MachineName);
        return (true, node, null, null);
    }

    private async Task<(bool, object?, string?, string?)> RelayStatusAsync(JsonElement p)
    {
        var (target, why) = ResolveMessageHost(Str(p, "host"));
        if (why is not null) return (false, null, why, null);
        if (!p.TryGetProperty("params", out var ps) || !ps.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
            return (false, null, "refused", null);
        var (ok, result, reason, detail) = await MessageCallAsync(target, "msg.status",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["ids"] = ids.Clone() }).ConfigureAwait(false);
        return (ok, result, reason, detail);
    }

    /// <summary>Every reachable host's processes, labelled; a host that cannot be asked says why instead.</summary>
    private async Task<object> AllDirectoriesAsync(string? arrivedOn)
    {
        var self = arrivedOn is null || arrivedOn == LocalKey ? null : arrivedOn;
        var tasks = MessageHostCandidates().Select(async host =>
        {
            var row = new JsonObject
            {
                ["host"] = MessageHosts.Label(host, MachineName),
                ["label"] = host is null ? MachineName : TryHostLabel(host),
                ["self"] = host == self,
            };
            var (ok, result, reason, _) = await MessageCallAsync(host, "msg.directory", new Dictionary<string, object?>(StringComparer.Ordinal))
                .ConfigureAwait(false);
            if (ok && result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("processes", out var ps))
                row["processes"] = JsonNode.Parse(ps.GetRawText());
            else row["reason"] = reason ?? "refused";
            return row;
        });
        var hosts = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new { hosts = new JsonArray(hosts.Cast<JsonNode>().ToArray()) };
    }

    private static string TryHostLabel(string host)
    {
        try { return MessageHosts.ShortName(TransportConfig.Parse(host)?.ConnectionKey) ?? host; }
        catch (Exception) { return host; }
    }
}
