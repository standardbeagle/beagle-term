using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's half of the smart <c>cd</c> across hosts (docs/features/smart-cd.md, "Other hosts"). A daemon cannot
/// reach another host's daemon; this window can. A daemon hands a <c>cd</c> whose words name nothing on its own host to
/// this window as <c>smartcd.forwardRequested {forwardId, words}</c>; this asks every OTHER host it holds a live bridge
/// to (<c>smartcd.lookup</c>) at once, within <see cref="SmartCdBudget"/>, and answers <c>smartcd.forwardResult</c> with
/// each host's records labelled with how this window reaches it — the key, kind and URI its console targets. A host
/// that is slow or refuses is left out, never waited on past the budget. The decision is the asking daemon's.
/// </summary>
internal sealed partial class DaemonDesktopBackend
{
    private static readonly TimeSpan SmartCdBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How this window names a host it reaches by <c>host</c> (null: this computer): its connection key, transport kind,
    /// URI and label. Set by the router from its transport resolver; null leaves every host out.
    /// </summary>
    internal Func<string?, SmartCdHostIdentity?>? DescribeHost { get; init; }

    internal sealed record SmartCdHostIdentity(string HostKey, string Kind, string? Uri, string Label);

    /// <summary>The identity of <paramref name="host"/> from a parsed transport (the router's <see cref="DescribeHost"/>).</summary>
    internal static SmartCdHostIdentity? IdentityOf(TransportConfig? config) => config switch
    {
        null => null,
        LocalTransportConfig => new SmartCdHostIdentity("local", "local", null, Environment.MachineName),
        { ConnectionKey: { } key } c => new SmartCdHostIdentity(key, c.Kind, c.Uri, c.HostLabel),
        _ => null,
    };

    private async Task PerformSmartCdForwardAsync(string? arrivedOn, ISessionBridge from, JsonElement p)
    {
        var forwardId = Str(p, "forwardId");
        if (string.IsNullOrEmpty(forwardId)) return;
        JsonNode? result = null;
        try
        {
            var words = p.TryGetProperty("words", out var w) && w.ValueKind == JsonValueKind.Array
                ? w.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(8).ToArray()
                : [];
            result = await LookupOtherHostsAsync(arrivedOn, words).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] smart cd forward failed: {ex.GetType().Name}");
        }
        try
        {
            await from.SendRequestAsync("smartcd.forwardResult", new
            {
                forwardId,
                ok = result is not null,
                result,
                reason = result is null ? "failed" : null,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] smartcd.forwardResult not delivered: {ex.GetType().Name}");
        }
    }

    /// <summary>Every other live host's <c>smartcd.lookup</c> for <paramref name="words"/>: <c>{hosts: [...]}</c>.</summary>
    internal async Task<JsonNode> LookupOtherHostsAsync(string? arrivedOn, IReadOnlyList<string> words)
    {
        List<string?> hosts;
        lock (_liveGate) hosts = _live.Keys.Select(k => k == LocalKey ? null : k).ToList();
        if (!hosts.Contains(null)) hosts.Add(null);
        var asker = arrivedOn == LocalKey ? null : arrivedOn;
        hosts.RemoveAll(h => h == asker);

        var answers = new JsonArray();
        if (words.Count == 0 || DescribeHost is not { } describe) return new JsonObject { ["hosts"] = answers };
        var askerKey = describe(asker)?.HostKey;
        var lookups = hosts
            .Select(h => (Host: h, Identity: describe(h)))
            // The same machine reached under two names is one host; the asking one is never asked about itself.
            .Where(x => x.Identity is not null && x.Identity.HostKey != askerKey)
            .DistinctBy(x => x.Identity!.HostKey)
            .Select(async x =>
            {
                var r = await MessageCallAsync(x.Host, "smartcd.lookup",
                    new Dictionary<string, object?> { ["words"] = words }).ConfigureAwait(false);
                return (x.Identity, r.Ok, r.Result);
            })
            .ToList();
        var all = Task.WhenAll(lookups);
        await Task.WhenAny(all, Task.Delay(SmartCdBudget)).ConfigureAwait(false);
        foreach (var lookup in lookups.Where(l => l.IsCompletedSuccessfully))
        {
            var (identity, ok, body) = lookup.Result;
            if (!ok || body is not { ValueKind: JsonValueKind.Object } b || identity is null) continue;
            var entry = new JsonObject
            {
                ["hostKey"] = identity.HostKey,
                ["kind"] = identity.Kind,
                ["uri"] = identity.Uri,
                ["label"] = identity.Label,
            };
            if (b.TryGetProperty("projects", out var projects)) entry["projects"] = JsonNode.Parse(projects.GetRawText());
            if (b.TryGetProperty("places", out var places)) entry["places"] = JsonNode.Parse(places.GetRawText());
            answers.Add(entry);
        }
        return new JsonObject { ["hosts"] = answers };
    }
}
