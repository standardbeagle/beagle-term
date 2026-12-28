using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's half of provenance (docs/features/provenance.md). A daemon cannot reach another host's daemon; this
/// window can. A daemon hands a lookup it cannot answer itself to this window as
/// <c>provenance.forwardRequested {forwardId, op, params}</c>, and this answers <c>provenance.forwardResult</c> on the
/// bridge it came from:
/// <list type="bullet">
/// <item><c>describe</c> / <c>bySocket</c> — asked of every OTHER host this window holds a live bridge to, at once; the
/// first that found it wins, labelled with <c>hostKey</c>, the name this window reaches that host by (the host half of a
/// message address). A host never connected is not connected for this.</item>
/// <item><c>of</c> — asked of the daemon beside this window (the one that reads the machine inventory), marked
/// <c>relayed</c> so it is never forwarded again.</item>
/// </list>
/// Failures are a word from the daemon's fixed set, never free text.
/// </summary>
internal sealed partial class DaemonDesktopBackend
{
    private static readonly TimeSpan ProvenanceBudget = TimeSpan.FromSeconds(20);

    private async Task PerformProvenanceForwardAsync(string? arrivedOn, ISessionBridge from, JsonElement p)
    {
        var forwardId = Str(p, "forwardId");
        if (string.IsNullOrEmpty(forwardId)) return;
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (p.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object)
            foreach (var prop in ps.EnumerateObject())
                if (prop.Name is not ("relayed" or "window" or "callerToken")) args[prop.Name] = prop.Value.Clone();
        (bool Ok, JsonNode? Result, string? Reason) answer;
        try
        {
            answer = Str(p, "op") switch
            {
                "of" => await ProvenanceOfAsync(args).ConfigureAwait(false),
                "describe" => await FirstFoundAsync(arrivedOn, "provenance.describe", args).ConfigureAwait(false),
                "bySocket" => await FirstFoundAsync(arrivedOn, "provenance.bySocket", args).ConfigureAwait(false),
                _ => (false, null, "failed"),
            };
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] provenance forward failed: {ex.GetType().Name}");
            answer = (false, null, "failed");
        }
        try
        {
            await from.SendRequestAsync("provenance.forwardResult", new
            {
                forwardId,
                ok = answer.Ok,
                result = answer.Ok ? answer.Result : null,
                reason = answer.Ok ? null : answer.Reason,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] provenance.forwardResult not delivered: {ex.GetType().Name}");
        }
    }

    /// <summary>The id of the session server on <paramref name="host"/> (null: this computer) as its courier learned it; null when unknown.</summary>
    private string? HostIdOf(string? host)
    {
        lock (_liveGate) return _courier?.HostIdOf(host == LocalKey ? null : host);
    }

    private async Task<(bool, JsonNode?, string?)> ProvenanceOfAsync(Dictionary<string, object?> args)
    {
        args["relayed"] = true;
        var r = await MessageCallAsync(null, "provenance.of", args).ConfigureAwait(false);
        if (!r.Ok || r.Result is not { ValueKind: JsonValueKind.Object } result) return (false, null, r.Reason == "unsupported" ? "unsupported" : "failed");
        return (true, JsonNode.Parse(result.GetRawText()), null);
    }

    /// <summary>
    /// Every other live host at once; the first <c>found</c> answer, with the host it came from. Where the question names a host, that one's
    /// answer goes first: an older daemon finds every terminal its desktops show, wherever it runs.
    /// </summary>
    private async Task<(bool, JsonNode?, string?)> FirstFoundAsync(string? arrivedOn, string method, Dictionary<string, object?> args)
    {
        List<string?> hosts;
        lock (_liveGate) hosts = _live.Keys.Select(k => k == LocalKey ? null : k).ToList();
        if (!hosts.Contains(null)) hosts.Add(null);
        var asker = SameHostKey(arrivedOn);
        hosts = [.. hosts.Where(h => SameHostKey(h) != asker).DistinctBy(SameHostKey, StringComparer.Ordinal)];

        var pending = hosts.Select(async h =>
        {
            var r = await MessageCallAsync(h, method, new Dictionary<string, object?>(args)).ConfigureAwait(false);
            return (Host: h, r.Ok, r.Result);
        }).ToList();
        var named = args.GetValueOrDefault("host") is JsonElement { ValueKind: JsonValueKind.String } n ? n.GetString() : null;
        JsonNode? otherwise = null;
        using var budget = new CancellationTokenSource(ProvenanceBudget);
        while (pending.Count > 0)
        {
            Task<(string? Host, bool Ok, JsonElement? Result)> done;
            try { done = await Task.WhenAny(pending).WaitAsync(budget.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; } // the rest are too slow to count as found
            pending.Remove(done);
            var (h, ok, result) = await done.ConfigureAwait(false);
            if (!ok || result is not { ValueKind: JsonValueKind.Object } found
                || !found.TryGetProperty("found", out var f) || f.ValueKind != JsonValueKind.True) continue;
            if (JsonNode.Parse(found.GetRawText()) is not JsonObject node) continue;
            var key = MessageHosts.Label(h, MachineName);
            // Which host it is is this window's to say, over anything the answer says of itself.
            var id = HostIdOf(h);
            foreach (var part in new[] { node, node["terminal"] as JsonObject })
                if (part is not null) (part["hostKey"], part["hostId"]) = (key, id);
            if (named is null || (found.TryGetProperty("host", out var says) && says.ValueKind == JsonValueKind.String
                    && string.Equals(says.GetString(), named, StringComparison.OrdinalIgnoreCase))) return (true, node, null);
            otherwise ??= node;
        }
        return (true, otherwise ?? new JsonObject { ["found"] = false }, null);
    }
}
