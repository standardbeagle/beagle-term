using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.CodeIntel;
using BeagleTerm.SessionServer.Capabilities.CodeIntel.Lci;

namespace BeagleTerm.Tests.CodeIntel;

/// <summary>A real temp directory to resolve a <see cref="CodeRoot"/> against. Deleted on dispose.</summary>
internal sealed class TempProject : IDisposable
{
    public TempProject()
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("beagle-codeintel-").FullName;
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Directory, "src"));
        File.WriteAllText(System.IO.Path.Combine(Directory, "src", "app.py"), "def helper(name):\n    return name\n");
        Root = CodeRoot.Resolve(Directory);
    }

    public string Directory { get; }
    public CodeRoot Root { get; }

    /// <summary>An absolute path inside the root, spelled the way lci spells it ('/' separators).</summary>
    public string Abs(string relative) => Root.Path.Replace('\\', '/').TrimEnd('/') + "/" + relative;

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// An lci host with no lci: <c>servers --json</c> answers from <see cref="Servers"/>, a start
/// registers <see cref="StartedServer"/>, and each route answers from <see cref="Routes"/> (404
/// when absent — the answer an lci without that route gives).
/// </summary>
internal sealed class FakeLciHost : ILciHost
{
    public const string Address = "/run/fake/lci-1.sock";

    public string? Executable { get; set; } = "/usr/local/bin/lci";
    public List<(string Root, string Address)> Servers { get; } = [];
    public (string Root, string Address)? StartedServer { get; set; }
    public string? PingRoot { get; set; }
    public ConcurrentDictionary<string, LciHttpResult> Routes { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string[]> CliCalls { get; } = new();
    public ConcurrentQueue<(string Route, string Body)> Posts { get; } = new();
    public Exception? PostThrows { get; set; }
    /// <summary>What `lci status --json -r` prints; null is an lci too old to name an address.</summary>
    public object? StatusJson { get; set; }

    public void Answer(string route, object body, int status = 200)
        => Routes[route] = new LciHttpResult(status, body as string ?? JsonSerializer.Serialize(body));

    public Task<LciCliResult> RunCliAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        CliCalls.Enqueue([.. arguments]);
        if (arguments is ["servers", "--json"])
        {
            var rows = Servers.Select(s => new { address = s.Address, root = s.Root, root_exists = true, pid = 1, idle_seconds = 0 });
            return Task.FromResult(new LciCliResult(JsonSerializer.Serialize(rows), 0, false));
        }
        if (arguments is ["status", "--json", "-r", _])
            return Task.FromResult(new LciCliResult(StatusJson is null ? "" : JsonSerializer.Serialize(StatusJson), 0, false));
        if (arguments.Contains("server") && StartedServer is { } started)
            Servers.Add(started);
        return Task.FromResult(new LciCliResult("", 0, false));
    }

    public Task<LciHttpResult> PostAsync(string address, string route, string jsonBody, TimeSpan timeout, CancellationToken ct)
    {
        if (PostThrows is { } ex) throw ex;
        if (route == "/ping" && !Routes.ContainsKey("/ping"))
        {
            var root = PingRoot ?? Servers.FirstOrDefault(s => s.Address == address).Root;
            return Task.FromResult(new LciHttpResult(200, JsonSerializer.Serialize(new { root, version = "0.10.5", build_id = "x" })));
        }
        Posts.Enqueue((route, jsonBody));
        return Task.FromResult(Routes.TryGetValue(route, out var r) ? r : new LciHttpResult(404, "404 Not Found"));
    }
}

/// <summary>A provider whose answers and verdict are set by the test, and which counts its calls.</summary>
internal sealed class FakeProvider(string id, CodeIntelProbe? probe = null) : ICodeIntelProvider
{
    public int Calls;
    public string Id => id;
    public string DisplayName => id.ToUpperInvariant();
    public IReadOnlyList<string> Operations { get; init; } = CodeIntelOperations.All;
    public IReadOnlyList<string> SearchModes { get; init; } = [CodeSearchModes.Literal];
    public CodeIntelProbe Probe { get; set; } = probe ?? CodeIntelProbe.Yes;
    public Func<CodeIntelAnswer>? Answer { get; set; }

    public Task<CodeIntelProbe> ProbeAsync(CodeRoot? root, CancellationToken cancellationToken) => Task.FromResult(Probe);

    public Task<CodeStatusResponse> StatusAsync(CodeRoot root, bool start, CancellationToken ct)
        => Task.FromResult(new CodeStatusResponse { Ready = true, Files = 3 });

    private Task<CodeIntelAnswer> Next()
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(Answer?.Invoke() ?? new CodeSearchResponse { Hits = [] });
    }

    public Task<CodeIntelAnswer> SearchAsync(CodeRoot root, CodeSearchQuery query, CancellationToken ct) => Next();
    public Task<CodeIntelAnswer> SymbolsAsync(CodeRoot root, CodeSymbolsQuery query, CancellationToken ct) => Next();
    public Task<CodeIntelAnswer> OutlineAsync(CodeRoot root, string path, CancellationToken ct) => Next();
    public Task<CodeIntelAnswer> DefinitionAsync(CodeRoot root, string symbol, int max, CancellationToken ct) => Next();
    public Task<CodeIntelAnswer> ReferencesAsync(CodeRoot root, string symbol, int max, CancellationToken ct) => Next();
    public Task<CodeIntelAnswer> SummaryAsync(CodeRoot root, CodeSummaryQuery query, CancellationToken ct) => Next();
    public Task<CodeIntelAnswer> ModulesAsync(CodeRoot root, CodeModulesQuery query, CancellationToken ct) => Next();
}
