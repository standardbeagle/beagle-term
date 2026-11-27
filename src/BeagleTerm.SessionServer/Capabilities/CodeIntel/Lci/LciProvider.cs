using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel.Lci;

/// <summary>
/// Code intelligence from lci (Lightning Code Index). lci keeps one index server per project root,
/// on the host the project lives on, reachable over a Unix socket (loopback TCP on Windows); this
/// adapter finds that server through lci's own registry (<c>lci servers --json</c>) — never by
/// recomputing lci's socket naming, which would be a second copy of a rule lci owns — starts one
/// with <c>lci --root &lt;root&gt; server --daemon</c> when there is none, and speaks its HTTP API.
///
/// <para>
/// Feature detection is by answer, not by version table: a route the installed lci lacks
/// (<c>/summary</c>, <c>/modules</c> before the integration API) answers 404, which becomes
/// <see cref="CodeIntelReasons.Unsupported"/> with a hint to update lci. A 503 is "still indexing".
/// lci's own error text never leaves this class: it is logged, and the caller gets an allowlisted
/// message or a typed reason.
/// </para>
/// </summary>
public sealed class LciProvider : ICodeIntelProvider
{
    public const string ProviderId = "lci";

    internal const string NotInstalledHint =
        "lci is not installed on this host. Install it (https://github.com/standardbeagle/lci) and make sure it is on PATH, or set BEAGLE_LCI_PATH.";
    internal const string NotRunningHint =
        "lci has no index server for this project yet. Ask for status with start enabled to build one.";
    internal const string StartFailedHint =
        "lci's index server for this project did not start. Run `lci --root <project> server` on the host to see why.";
    internal const string IndexingHint = "lci is still indexing this project. Try again in a moment.";
    internal const string OutdatedHint =
        "The installed lci does not offer this. Update it with `lci update`.";
    internal const string NotIndexedHint =
        "That path is not in lci's index for this project (ignored, or not a language lci indexes).";
    internal const string DeclinedHint =
        "lci has nothing to report there: the files are excluded from analysis (tests, generated, vendored) or carry no symbols.";

    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(3);
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ILciHost _host;
    private readonly TimeSpan _listenWait;
    private readonly TimeSpan _pollInterval;
    private readonly ConcurrentDictionary<string, string> _addresses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _rootLocks = new(StringComparer.Ordinal);

    public LciProvider() : this(new LciHost()) { }

    internal LciProvider(ILciHost host, TimeSpan? listenWait = null, TimeSpan? pollInterval = null)
    {
        _host = host;
        _listenWait = listenWait ?? TimeSpan.FromSeconds(30);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
    }

    public string Id => ProviderId;
    public string DisplayName => "Lightning Code Index (lci)";
    public IReadOnlyList<string> Operations => CodeIntelOperations.All;
    public IReadOnlyList<string> SearchModes { get; } = [CodeSearchModes.Literal];

    public Task<CodeIntelProbe> ProbeAsync(CodeRoot? root, CancellationToken cancellationToken)
        => Task.FromResult(_host.Executable is null
            ? CodeIntelProbe.No(CodeIntelReasons.NoProvider, NotInstalledHint)
            : CodeIntelProbe.Yes);

    // ---- operations ---------------------------------------------------------------------------

    public async Task<CodeStatusResponse> StatusAsync(CodeRoot root, bool start, CancellationToken ct)
    {
        var address = await EndpointAsync(root, start, ct).ConfigureAwait(false);
        if (address is null)
        {
            return new CodeStatusResponse
            {
                Available = false,
                Reason = CodeIntelReasons.ProviderUnavailable,
                Hint = start ? StartFailedHint : NotRunningHint,
            };
        }

        var status = await CallAsync(root, "/status", new { }, start, ct).ConfigureAwait(false);
        if (status.Answer is not { } answer)
            return Decline<CodeStatusResponse>(status);
        var ping = await CallAsync(root, "/ping", new { }, start: false, ct).ConfigureAwait(false);
        return LciMapper.Status(answer, ping.Answer);
    }

    public async Task<CodeIntelAnswer> SearchAsync(CodeRoot root, CodeSearchQuery query, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["pattern"] = query.Query,
            // One more than asked: the extra row is how "there were more" is known.
            ["max_results"] = query.Max + 1,
            ["max_context_lines"] = 3,
            ["case_insensitive"] = query.IgnoreCase,
        };
        if (query.Paths.Count > 0) body["paths"] = query.Paths;
        var outcome = await CallAsync(root, "/search", body, start: true, ct).ConfigureAwait(false);
        if (outcome.Answer is not { } answer) return Decline<CodeSearchResponse>(outcome);
        var (hits, truncated) = LciMapper.Search(answer, root, query.Max);
        return new CodeSearchResponse { Mode = query.Mode, Hits = hits, Truncated = truncated };
    }

    public async Task<CodeIntelAnswer> SymbolsAsync(CodeRoot root, CodeSymbolsQuery query, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["max"] = query.Max };
        if (query.Query is { Length: > 0 } q) body["name"] = q;
        if (query.Kind is { Length: > 0 } k) body["kind"] = k;
        var outcome = await CallAsync(root, "/list-symbols", body, start: true, ct).ConfigureAwait(false);
        return outcome.Answer is { } answer ? LciMapper.Symbols(answer, root) : Decline<CodeSymbolsResponse>(outcome);
    }

    public async Task<CodeIntelAnswer> OutlineAsync(CodeRoot root, string path, CancellationToken ct)
    {
        var outcome = await CallAsync(root, "/browse-file", new { file = path }, start: true, ct).ConfigureAwait(false);
        return outcome.Answer is { } answer ? LciMapper.Outline(answer, root, path) : Decline<CodeOutlineResponse>(outcome);
    }

    public async Task<CodeIntelAnswer> DefinitionAsync(CodeRoot root, string symbol, int max, CancellationToken ct)
    {
        var outcome = await CallAsync(root, "/definition", new { pattern = symbol, max_results = max }, start: true, ct)
            .ConfigureAwait(false);
        return outcome.Answer is { } answer
            ? LciMapper.Definitions(answer, root, symbol, max)
            : Decline<CodeDefinitionResponse>(outcome);
    }

    public async Task<CodeIntelAnswer> ReferencesAsync(CodeRoot root, string symbol, int max, CancellationToken ct)
    {
        var outcome = await CallAsync(root, "/references", new { pattern = symbol, max_results = max + 1 }, start: true, ct)
            .ConfigureAwait(false);
        return outcome.Answer is { } answer
            ? LciMapper.References(answer, root, symbol, max)
            : Decline<CodeReferencesResponse>(outcome);
    }

    public async Task<CodeIntelAnswer> SummaryAsync(CodeRoot root, CodeSummaryQuery query, CancellationToken ct)
    {
        var path = query.Path;
        var body = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(path)) body["path"] = path;
        if (query.Depth is { } depth) body["depth"] = depth;
        if (query.MaxModules is { } maxModules) body["maxModules"] = maxModules;
        var outcome = await CallAsync(root, "/summary", body, start: true, ct).ConfigureAwait(false);
        if (outcome.Answer is not { } answer) return Decline<CodeSummaryResponse>(outcome);
        if (LciMapper.Bool(answer, "available") == false) return ProviderDeclined<CodeSummaryResponse>(answer);
        return LciMapper.Summary(answer, root, path);
    }

    public async Task<CodeIntelAnswer> ModulesAsync(CodeRoot root, CodeModulesQuery query, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>();
        if (query.Depth is { } depth) body["depth"] = depth;
        if (!string.IsNullOrEmpty(query.Path)) body["path"] = query.Path;
        if (query.Kinds.Count > 0) body["kinds"] = query.Kinds;
        var outcome = await CallAsync(root, "/modules", body, start: true, ct).ConfigureAwait(false);
        if (outcome.Answer is not { } answer) return Decline<CodeModulesResponse>(outcome);
        if (LciMapper.Bool(answer, "available") == false) return ProviderDeclined<CodeModulesResponse>(answer);
        return LciMapper.Modules(answer, root);
    }

    // ---- calls --------------------------------------------------------------------------------

    /// <summary>What one call came to: an answer, or the reason there is none.</summary>
    internal readonly record struct CallOutcome(JsonElement? Answer, string? Reason, string? Hint);

    private static T Decline<T>(CallOutcome outcome) where T : CodeIntelAnswer, new()
        => new() { Available = false, Reason = outcome.Reason, Hint = outcome.Hint };

    /// <summary>
    /// lci said available:false. Its reason is passed on only when it is one of ours (a bare
    /// vocabulary word); anything else is lci's prose and becomes <see cref="CodeIntelReasons.ProviderDeclined"/>.
    /// </summary>
    private static T ProviderDeclined<T>(JsonElement answer) where T : CodeIntelAnswer, new()
    {
        var reason = LciMapper.Str(answer, "reason") ?? "";
        // lci's three (docs/INTEGRATION.md): nothing indexed under the path, everything there
        // excluded by the attribute scope, or no symbols in the files there. The first is ours.
        if (reason.StartsWith("no indexed files", StringComparison.Ordinal))
            return new T { Available = false, Reason = CodeIntelReasons.NotIndexed, Hint = NotIndexedHint };
        return CodeIntelReasons.AllowList.Contains(reason)
            ? new T { Available = false, Reason = reason, Hint = reason == CodeIntelReasons.Indexing ? IndexingHint : DeclinedHint }
            : new T { Available = false, Reason = CodeIntelReasons.ProviderDeclined, Hint = DeclinedHint };
    }

    /// <summary>
    /// POSTs to the root's index server, finding (or, when <paramref name="start"/>, starting) it
    /// first. A connection that fails — a server that exited since its address was learned — is
    /// retried once against a freshly discovered server.
    /// </summary>
    internal async Task<CallOutcome> CallAsync(CodeRoot root, string route, object body, bool start, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(body);
        for (var attempt = 0; ; attempt++)
        {
            var address = await EndpointAsync(root, start, ct).ConfigureAwait(false);
            if (address is null)
                return new(null, CodeIntelReasons.ProviderUnavailable, start ? StartFailedHint : NotRunningHint);

            LciHttpResult result;
            try
            {
                result = await _host.PostAsync(address, route, json, RequestTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException ex)
            {
                throw new CodeIntelProviderException(CodeIntelProviderException.TimedOut, ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException)
            {
                _addresses.TryRemove(root.Path, out _);
                if (attempt == 0) continue;
                RpcErrorScrub.LogFault($"lci {route}", ex);
                return new(null, CodeIntelReasons.ProviderUnavailable, start ? StartFailedHint : NotRunningHint);
            }
            return Interpret(route, result);
        }
    }

    internal static CallOutcome Interpret(string route, LciHttpResult result)
    {
        switch (result.Status)
        {
            case 404: return new(null, CodeIntelReasons.Unsupported, OutdatedHint);
            case 503: return new(null, CodeIntelReasons.Indexing, IndexingHint);
        }

        JsonElement answer;
        try
        {
            using var doc = JsonDocument.Parse(result.Body);
            answer = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            if (result.Status is >= 200 and < 300)
                throw new CodeIntelProviderException(CodeIntelProviderException.Malformed, ex);
            RpcErrorScrub.LogFault($"lci {route} HTTP {result.Status}", ex);
            throw new CodeIntelProviderException(CodeIntelProviderException.CouldNotAnswer);
        }

        if (LciMapper.Str(answer, "error") is { } error)
        {
            // The two errors that are facts about the request's path, not failures of lci.
            if (error.StartsWith("path matches no indexed file", StringComparison.Ordinal)
                || error.StartsWith("file not found", StringComparison.Ordinal))
                return new(null, CodeIntelReasons.NotIndexed, NotIndexedHint);
            if (error.StartsWith("index not ready", StringComparison.Ordinal))
                return new(null, CodeIntelReasons.Indexing, IndexingHint);
            ServerLog.Log($"lci {route} HTTP {result.Status}: {error}", "codeintel");
            throw new CodeIntelProviderException(CodeIntelProviderException.CouldNotAnswer);
        }
        if (result.Status is < 200 or >= 300)
        {
            ServerLog.Log($"lci {route} HTTP {result.Status}", "codeintel");
            throw new CodeIntelProviderException(CodeIntelProviderException.CouldNotAnswer);
        }
        return new(answer, null, null);
    }

    // ---- finding and starting the index server ------------------------------------------------

    /// <summary>
    /// The address of the root's index server: remembered, else found in lci's registry, else
    /// (when <paramref name="start"/>) started and waited for until it listens. One finder per
    /// root at a time, so a burst of first requests starts one server, not one each.
    /// </summary>
    internal async Task<string?> EndpointAsync(CodeRoot root, bool start, CancellationToken ct)
    {
        if (_addresses.TryGetValue(root.Path, out var known)) return known;
        var gate = _rootLocks.GetOrAdd(root.Path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_addresses.TryGetValue(root.Path, out known)) return known;
            if (_host.Executable is null) return null;

            var found = await DiscoverAsync(root, ct).ConfigureAwait(false);
            if (found is null && start)
            {
                var started = await _host.RunCliAsync(["--root", root.Path, "server", "--daemon"], StartTimeout, ct)
                    .ConfigureAwait(false);
                if (started.TimedOut || started.ExitCode != 0)
                {
                    ServerLog.Log($"lci server start for a project exited {started.ExitCode} (timed out: {started.TimedOut})", "codeintel");
                    return null;
                }
                var deadline = Environment.TickCount64 + (long)_listenWait.TotalMilliseconds;
                while (found is null && Environment.TickCount64 < deadline)
                {
                    await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                    found = await DiscoverAsync(root, ct).ConfigureAwait(false);
                }
            }
            if (found is not null) _addresses[root.Path] = found;
            return found;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The registered server serving exactly <paramref name="root"/>, confirmed by its own <c>/ping</c>.</summary>
    private async Task<string?> DiscoverAsync(CodeRoot root, CancellationToken ct)
    {
        // An lci with the integration API answers `status --json -r <root>` with the server's
        // address (and never starts one). An older one says only "not running"/"running" with no
        // address: fall back to its registry listing, which every 0.10.x has.
        var status = await RunJsonAsync(["status", "--json", "-r", root.Path], ct).ConfigureAwait(false);
        if (status is { } st && LciMapper.Str(st, "address") is { Length: > 0 } statusAddress)
        {
            if (LciMapper.Bool(st, "running") != true) return null;
            if (LciMapper.Str(st, "root") is { } statusRoot && !SameRoot(statusRoot, root.Path)) return null;
            return await ConfirmAsync(statusAddress, root, ct).ConfigureAwait(false) ? statusAddress : null;
        }

        if (await RunJsonAsync(["servers", "--json"], ct).ConfigureAwait(false) is not { } servers) return null;
        foreach (var (serverRoot, address) in LciMapper.Servers(servers))
        {
            if (SameRoot(serverRoot, root.Path) && await ConfirmAsync(address, root, ct).ConfigureAwait(false))
                return address;
        }
        return null;
    }

    private async Task<JsonElement?> RunJsonAsync(string[] arguments, CancellationToken ct)
    {
        var run = await _host.RunCliAsync(arguments, CliTimeout, ct).ConfigureAwait(false);
        if (run.TimedOut || run.ExitCode != 0 || string.IsNullOrWhiteSpace(run.Stdout)) return null;
        try
        {
            using var doc = JsonDocument.Parse(run.Stdout);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The address answers, and for our root. lci's socket names are a hash, so two roots can
    /// collide on one address; a server that names its root must name ours.
    /// </summary>
    private async Task<bool> ConfirmAsync(string address, CodeRoot root, CancellationToken ct)
    {
        try
        {
            var ping = await _host.PostAsync(address, "/ping", "{}", PingTimeout, ct).ConfigureAwait(false);
            if (ping.Status != 200) return false;
            using var doc = JsonDocument.Parse(ping.Body);
            return LciMapper.PingRoot(doc.RootElement) is not { } pinged || SameRoot(pinged, root.Path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException
                                       or OperationCanceledException or JsonException or ArgumentException)
        {
            return false; // registered but not answering: not the server we want
        }
    }

    internal static bool SameRoot(string a, string b)
        => string.Equals(Normalize(a), Normalize(b), PathComparison);

    private static string Normalize(string p) => p.Replace('\\', '/').TrimEnd('/');
}
