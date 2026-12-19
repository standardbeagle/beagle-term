using System.Text.Json;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>
/// <c>smartcd.*</c> — the smart <c>cd</c> across hosts (docs/features/smart-cd.md, "Other hosts").
/// <list type="bullet">
/// <item><c>smartcd.lookup {words}</c> → <c>{projects: [{name, key, roots: [{path, score, lastActive}]}], places:
/// [{path, score}]}</c>: what THIS host's records say the words could mean — its projects whose name or checkouts match,
/// and its frecency matches. Read-only, bounded.</item>
/// <item><c>smartcd.forwardResult {forwardId, ok, result?, reason?}</c> — a window answering a forwarded lookup.</item>
/// </list>
/// <b>Through the window, never daemon to daemon</b> (<see cref="WindowRequests"/>): a <c>cd</c> whose words name nothing
/// here is handed to ONE window as <c>smartcd.forwardRequested {forwardId, words}</c>; the window asks every other host
/// it holds a live bridge to (<c>smartcd.lookup</c>) and answers with each host's records, labelled with how it reaches
/// that host. The decision stays here (<see cref="SmartCdResolver"/>), over this host's records and those.
/// </summary>
internal sealed class SmartCdRpcHandler : RpcHandlerBase
{
    internal const int MaxPending = 16;
    internal const int MaxResultBytes = 256 * 1024;
    internal const int MaxWords = 8;
    internal const int MaxWordChars = 256;
    internal const int MaxProjects = 16;
    internal const int MaxHosts = 32;

    /// <summary>How long a cd waits for the other hosts: a slow host is skipped, never waited on.</summary>
    internal static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(4);

    private static readonly HashSet<string> Reasons = ["timeout", "window-gone", "busy", "failed", "unsupported"];

    private readonly Func<SmartCdEngine?> _engine;
    private WindowRequests? _forwards;

    /// <summary>The windows a lookup is relayed through; null relays nothing.</summary>
    internal DesktopChangeFeed? Feed
    {
        set => _forwards = value is null ? null : new WindowRequests(value, MaxPending);
    }

    /// <param name="engine">This daemon's engine; null (a test daemon) answers every lookup with nothing.</param>
    public SmartCdRpcHandler(Func<SmartCdEngine?> engine)
    {
        _engine = engine;
        Register("smartcd.lookup", RpcWork.Plumbing, HandleLookup);
        Register("smartcd.forwardResult", RpcWork.Plumbing, HandleForwardResult);
        Feature("smartcd");
    }

    public void CleanupClient(string clientId) => _forwards?.ForgetWindow(clientId);

    private async Task HandleLookup(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var words = WordsOf(request.GetParam("words"));
        if (words is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid words", ct);
            return;
        }
        object answer = _engine() is { } engine
            ? await engine.LookupForOtherHostAsync(words, ct).ConfigureAwait(false)
            : new { projects = Array.Empty<object>(), places = Array.Empty<object>() };
        await client.WriteResponseAsync(request.Id, answer, ct).ConfigureAwait(false);
    }

    internal static IReadOnlyList<string>? WordsOf(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Array } array) return null;
        var words = new List<string>();
        foreach (var w in array.EnumerateArray())
        {
            if (w.ValueKind != JsonValueKind.String || w.GetString() is not { Length: > 0 and <= MaxWordChars } s
                || s.Any(char.IsControl)) return null;
            words.Add(s);
            if (words.Count > MaxWords) return null;
        }
        return words;
    }

    /// <summary>Asks the window for every other host's records for <paramref name="words"/>; empty when it cannot.</summary>
    internal async Task<IReadOnlyList<SmartCdRemoteHost>> ForwardLookupAsync(IReadOnlyList<string> words, CancellationToken ct)
    {
        if (_forwards is null) return [];
        var answer = await _forwards.SendAsync("smartcd.forwardRequested", id => new { forwardId = id, words },
            ForwardTimeout, preferWindow: null, ct).ConfigureAwait(false);
        if (answer is not { Ok: true, Result: { } result }) return [];
        try { return SmartCdRemoteHost.Parse(result); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            ServerLog.Log($"smart cd: a window's answer could not be read: {ex.GetType().Name}");
            return [];
        }
    }

    private async Task HandleForwardResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var forwardId = request.GetStringParam("forwardId");
        var result = request.GetParam("result");
        var reason = request.GetStringParam("reason");
        if (string.IsNullOrEmpty(forwardId) || forwardId.Length > 64
            || (result is { } re && re.GetRawText().Length > MaxResultBytes)
            || (reason is not null && !Reasons.Contains(reason)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid forward result", ct);
            return;
        }
        var settled = _forwards?.Complete(client.Id, forwardId, new WindowRequests.Answer(
            request.GetParam("ok") is { ValueKind: JsonValueKind.True }, result?.Clone(), reason)) ?? false;
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }
}

/// <summary>One other host's records, as the window relayed them, and how the window reaches that host.</summary>
/// <param name="HostKey">The window's connection key for the host (what its console targets).</param>
/// <param name="Kind">The transport kind (<c>wsl</c>, <c>workspace</c>, <c>local</c>).</param>
/// <param name="Uri">The URI the window connects it by.</param>
/// <param name="Label">What the user calls it.</param>
internal sealed record SmartCdRemoteHost(
    string HostKey,
    string Kind,
    string? Uri,
    string Label,
    IReadOnlyList<(ProjectEntry Entry, IReadOnlyDictionary<string, double> Scores)> Projects,
    IReadOnlyList<FrecencyMatch> Places)
{
    internal static IReadOnlyList<SmartCdRemoteHost> Parse(JsonElement result)
    {
        var hosts = new List<SmartCdRemoteHost>();
        if (!result.TryGetProperty("hosts", out var array) || array.ValueKind != JsonValueKind.Array) return hosts;
        foreach (var h in array.EnumerateArray().Take(SmartCdRpcHandler.MaxHosts))
        {
            if (Str(h, "hostKey") is not { } key || Str(h, "kind") is not { } kind) continue;
            var label = Str(h, "label") ?? key;
            var projects = new List<(ProjectEntry, IReadOnlyDictionary<string, double>)>();
            if (h.TryGetProperty("projects", out var ps) && ps.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in ps.EnumerateArray().Take(SmartCdRpcHandler.MaxProjects))
                {
                    if (Str(p, "name") is not { } name) continue;
                    var scores = new Dictionary<string, double>(StringComparer.Ordinal);
                    var checkouts = new List<ProjectCheckout>();
                    if (p.TryGetProperty("roots", out var roots) && roots.ValueKind == JsonValueKind.Array)
                        foreach (var r in roots.EnumerateArray().Take(ProjectRegistry.MaxCheckouts))
                        {
                            if (Str(r, "path") is not { } path) continue;
                            var lastActive = r.TryGetProperty("lastActive", out var la) && la.ValueKind == JsonValueKind.String
                                && la.TryGetDateTime(out var at) ? at : DateTime.MinValue;
                            checkouts.Add(new ProjectCheckout(path, null, null, false, false, lastActive));
                            scores[path] = Num(r, "score");
                        }
                    if (checkouts.Count == 0) continue;
                    projects.Add((new ProjectEntry(Str(p, "key") ?? name, ProjectRegistry.KindGit, name, null, null, null,
                        checkouts, DateTime.MinValue, DateTime.MinValue, false), scores));
                }
            }
            var places = new List<FrecencyMatch>();
            if (h.TryGetProperty("places", out var pl) && pl.ValueKind == JsonValueKind.Array)
                foreach (var p in pl.EnumerateArray().Take(SmartCdResolver.MaxChoices))
                    if (Str(p, "path") is { } path) places.Add(new FrecencyMatch(path, Num(p, "score")));
            hosts.Add(new SmartCdRemoteHost(key, kind, Str(h, "uri"), label, projects, places));
        }
        return hosts;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 and <= 4096 } s
            && !s.Any(char.IsControl) ? s : null;

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d is >= 0 and < 1e9 ? d : 0;
}
