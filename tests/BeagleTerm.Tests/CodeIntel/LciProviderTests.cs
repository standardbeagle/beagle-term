using System.Net.Http;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.CodeIntel;
using BeagleTerm.SessionServer.Capabilities.CodeIntel.Lci;
using Xunit;

namespace BeagleTerm.Tests.CodeIntel;

/// <summary>
/// lci's JSON, as a real 0.10.x server and the integration API (docs/INTEGRATION.md, api_version 1)
/// answer it, mapped to BeagleTerm's shapes — and lci's lifecycle (find through its registry, start
/// when absent, 404 = this lci lacks the route, 503 = indexing). No lci is run.
/// </summary>
public sealed class LciProviderTests : IDisposable
{
    private readonly TempProject _project = new();
    private readonly FakeLciHost _host = new();
    private readonly LciProvider _provider;

    public LciProviderTests()
    {
        _host.Servers.Add((_project.Root.Path, FakeLciHost.Address));
        _provider = new LciProvider(_host, listenWait: TimeSpan.FromSeconds(5), pollInterval: TimeSpan.FromMilliseconds(1));
    }

    public void Dispose() => _project.Dispose();

    private static CancellationToken None => CancellationToken.None;

    [Fact]
    public async Task Probe_WithoutLci_IsNoProvider_WithAnInstallHint()
    {
        _host.Executable = null;

        var probe = await _provider.ProbeAsync(_project.Root, None);

        Assert.False(probe.Available);
        Assert.Equal(CodeIntelReasons.NoProvider, probe.Reason);
        Assert.Contains("BEAGLE_LCI_PATH", probe.Hint);
    }

    [Fact]
    public async Task Search_MapsHitsRootRelative_DropsOutOfRootRows_AndKnowsWhenThereWereMore()
    {
        _host.Answer("/search", new
        {
            results = new object[]
            {
                new
                {
                    column = 4, file_id = 1, line = 7, match = "helper", path = _project.Abs("src/app.py"), score = 393.0,
                    context = new { block_name = "helper", block_type = "function", end_line = 7, is_complete = true,
                        lines = new[] { "def helper(name):" }, match_count = 1, matched_lines = new[] { 7 }, start_line = 7 },
                },
                new { column = 15, line = 5, match = "helper", path = "/elsewhere/other.py", score = 10.0 },
                new { column = 1, line = 9, match = "helper", path = _project.Abs("src/util.go"), score = 5.0 },
            },
        });

        var answer = Assert.IsType<CodeSearchResponse>(await _provider.SearchAsync(_project.Root,
            new CodeSearchQuery("helper", CodeSearchModes.Literal, [], 1, false), None));

        var hit = Assert.Single(answer.Hits);
        Assert.Equal("src/app.py", hit.Path);
        Assert.Equal(7, hit.Line);
        Assert.Equal(4, hit.Column);
        Assert.Equal("function", hit.Context!.BlockType);
        Assert.Equal(["def helper(name):"], hit.Context.Lines);
        Assert.True(answer.Truncated);
        // One more than asked: the extra row is how "there were more" is known.
        Assert.Contains("\"max_results\":2", _host.Posts.Single(p => p.Route == "/search").Body);
    }

    [Fact]
    public async Task Symbols_MapListSymbols()
    {
        _host.Answer("/list-symbols", new
        {
            has_more = false, showing = 2, total = 2,
            symbols = new object[]
            {
                new { file = _project.Abs("src/app.py"), incoming_refs = 3, is_exported = true, line = 3, name = "Greeter", object_id = "B", outgoing_refs = 1, type = "class" },
                new { complexity = 1, file = _project.Abs("src/app.py"), incoming_refs = 1, is_exported = true, line = 4, name = "greet", object_id = "C", outgoing_refs = 6, parameter_count = 2, receiver_type = "Greeter", type = "method" },
            },
        });

        var answer = Assert.IsType<CodeSymbolsResponse>(await _provider.SymbolsAsync(_project.Root, new CodeSymbolsQuery("greet", null, 50), None));

        Assert.Equal(2, answer.Total);
        Assert.False(answer.Truncated);
        var greet = answer.Symbols[1];
        Assert.Equal(("greet", "method", "src/app.py", 4, "Greeter"), (greet.Name, greet.Kind, greet.Path, greet.Line, greet.Container));
        Assert.Equal(6, greet.OutgoingRefs);
    }

    [Fact]
    public async Task Outline_MapsBrowseFile_AndAFileLciDoesNotKnowIsNotIndexed()
    {
        _host.Answer("/browse-file", new
        {
            file = new { file_id = 1, language = "python", path = _project.Abs("src/app.py") },
            symbols = new object[] { new { end_line = 5, line = 3, name = "Greeter", type = "class" } },
            total = 1,
        });

        var outline = Assert.IsType<CodeOutlineResponse>(await _provider.OutlineAsync(_project.Root, "src/app.py", None));
        Assert.Equal("python", outline.Language);
        var symbol = Assert.Single(outline.Symbols);
        Assert.Equal(("Greeter", "src/app.py", 5), (symbol.Name, symbol.Path, symbol.EndLine));

        _host.Answer("/browse-file", new { error = "file not found: nope.py" });
        var missing = await _provider.OutlineAsync(_project.Root, "nope.py", None);
        Assert.False(missing.Available);
        Assert.Equal(CodeIntelReasons.NotIndexed, missing.Reason);
    }

    [Fact]
    public async Task DefinitionAndReferences_Map()
    {
        _host.Answer("/definition", new
        {
            definitions = new object[] { new { column = 4, file_path = _project.Abs("src/app.py"), line = 7, name = "helper", signature = "def helper(name):", type = "function" } },
        });
        _host.Answer("/references", new
        {
            references = new object[]
            {
                new { column = 15, context = "        return helper(name)", file_path = _project.Abs("src/app.py"), line = 5, match = "helper" },
                new { column = 1, context = "helper()", file_path = _project.Abs("src/b.py"), line = 2, match = "helper" },
            },
        });

        var defs = Assert.IsType<CodeDefinitionResponse>(await _provider.DefinitionAsync(_project.Root, "helper", 10, None));
        var def = Assert.Single(defs.Definitions);
        Assert.Equal(("helper", "function", "src/app.py", 7, "def helper(name):"), (def.Name, def.Kind, def.Path, def.Line, def.Signature));

        var refs = Assert.IsType<CodeReferencesResponse>(await _provider.ReferencesAsync(_project.Root, "helper", 1, None));
        var r = Assert.Single(refs.References);
        Assert.Equal(("src/app.py", 5, 15), (r.Path, r.Line, r.Column));
        Assert.True(refs.Truncated);
    }

    [Fact]
    public async Task Summary_OnAnLciWithoutTheRoute_IsUnsupported_WithAnUpdateHint()
    {
        var answer = await _provider.SummaryAsync(_project.Root, new CodeSummaryQuery(null), None); // no /summary route: 404

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.Unsupported, answer.Reason);
        Assert.Contains("lci update", answer.Hint);
    }

    [Fact]
    public async Task Summary_MapsTheIntegrationShape()
    {
        _host.Answer("/summary", """
            { "available": true, "root": "R", "path": ".", "attributes": "shipping",
              "files": 42, "indexedFiles": 57, "symbols": 913, "loc": 12034,
              "languages": [ { "name": "cpp", "files": 40, "loc": 11800 } ],
              "entryPointConfidence": "heuristic",
              "entryPoints": [ { "name": "main", "path": "src/cli/main.cpp", "line": 30, "kind": "main" } ],
              "modules": [ { "path": "src/server", "name": "server", "language": "cpp", "files": 9, "symbols": 210, "loc": 4100,
                             "summary": "9 cpp files" } ],
              "moduleCount": 14, "excluded": [], "text": "lci-cpp: 42 files" }
            """);

        var s = Assert.IsType<CodeSummaryResponse>(await _provider.SummaryAsync(_project.Root, new CodeSummaryQuery(null), None));

        Assert.Null(s.Path);
        Assert.Equal((42L, 913L, 12034L), (s.Files, s.Symbols, s.Loc));
        Assert.Equal(new CodeLanguageStat("cpp", 40, 11800), Assert.Single(s.Languages));
        Assert.Equal(new CodeEntryPoint("main", "src/cli/main.cpp", 30, "main"), Assert.Single(s.EntryPoints));
        var module = Assert.Single(s.Modules);
        Assert.Equal(("src/server", "server", "cpp", 9L), (module.Path, module.Name, module.Language, module.Files));
        Assert.Equal("lci-cpp: 42 files", s.Text);
        Assert.Equal(14, s.ModuleCount);
        Assert.Equal("heuristic", s.EntryPointConfidence);
    }

    [Fact]
    public async Task Summary_NothingIndexedUnderThePath_IsNotIndexed_AndLcisProseIsNotPassedOn()
    {
        _host.Answer("/summary", new { available = false, reason = "no indexed files under 'nope'", root = "R", path = "nope" });

        var answer = await _provider.SummaryAsync(_project.Root, new CodeSummaryQuery("nope"), None);

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.NotIndexed, answer.Reason);
        Assert.DoesNotContain("nope", answer.Hint);
    }

    [Fact]
    public async Task Modules_MapNodesAndEdges_IncludingTheRootModule()
    {
        _host.Answer("/modules", """
            { "available": true, "root": "R", "path": ".", "depth": 2, "kinds": ["import", "call"],
              "nodes": [
                { "id": ".", "path": ".", "name": "(root)", "language": "", "files": 1, "symbols": 2, "loc": 30 },
                { "id": "src/cli", "path": "src/cli", "name": "cli", "language": "cpp", "files": 2, "symbols": 5, "loc": 80 },
                { "id": "src/server", "path": "src/server", "name": "server", "language": "cpp", "files": 9, "symbols": 210, "loc": 4100 } ],
              "edges": [
                { "from": "src/cli", "to": "src/server", "kind": "call", "weight": 37 },
                { "from": "src/cli", "to": "src/server", "kind": "import", "weight": 12 },
                { "from": "src/cli", "to": "gone", "kind": "import", "weight": 1 } ] }
            """);

        var m = Assert.IsType<CodeModulesResponse>(await _provider.ModulesAsync(_project.Root,
            new CodeModulesQuery(2, null, ["import", "call"]), None));

        Assert.Equal([".", "src/cli", "src/server"], m.Nodes.Select(n => n.Id));
        Assert.Equal("", m.Nodes[0].Path);
        Assert.Equal("(root)", m.Nodes[0].Name);
        Assert.Null(m.Nodes[0].Language);
        Assert.Equal(2, m.Edges.Count); // the edge to an unknown node is dropped, not left dangling
        Assert.Equal(new CodeModuleEdge("src/cli", "src/server", "call", 37), m.Edges[0]);
        Assert.Contains("\"kinds\":[\"import\",\"call\"]", _host.Posts.Single(p => p.Route == "/modules").Body);
    }

    [Fact]
    public async Task StillIndexing_IsTheIndexingReason()
    {
        _host.Answer("/search", new { error = "index not ready - still indexing" }, status: 503);

        var answer = await _provider.SearchAsync(_project.Root, new CodeSearchQuery("x", CodeSearchModes.Literal, [], 10, false), None);

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.Indexing, answer.Reason);
    }

    [Fact]
    public async Task AnUnexpectedLciError_IsAProviderFailure_WithoutLcisText()
    {
        _host.Answer("/search", new { error = "internal: /home/me/secret exploded" }, status: 500);

        var ex = await Assert.ThrowsAsync<CodeIntelProviderException>(() =>
            _provider.SearchAsync(_project.Root, new CodeSearchQuery("x", CodeSearchModes.Literal, [], 10, false), None));

        Assert.Equal(CodeIntelProviderException.CouldNotAnswer, ex.Message);
    }

    [Fact]
    public async Task Status_MapsTheIndexState_AndTheApiVersion()
    {
        _host.Answer("/status", new
        {
            file_count = 2, indexing_active = false, progress = 1.0, ready = true, symbol_count = 5, api_version = 1,
            indexing_progress = new { elapsed_ms = 0, files_scanned = 0, files_total = 0, percent_complete = 0, phase = "idle" },
        });

        var status = await _provider.StatusAsync(_project.Root, start: false, None);

        Assert.True(status.Available);
        Assert.True(status.Ready);
        Assert.Equal((2L, 5L), (status.Files, status.Symbols));
        Assert.Equal(1, status.ApiVersion);
        Assert.Equal("0.10.5", status.ProviderVersion);
        Assert.Null(status.Indexing);
    }

    [Fact]
    public async Task NoServerForTheRoot_IsStarted_ThenFoundInLcisRegistry()
    {
        _host.Servers.Clear();
        _host.StartedServer = (_project.Root.Path, FakeLciHost.Address);
        _host.Answer("/status", new { ready = false, file_count = 0, symbol_count = 0 });

        var status = await _provider.StatusAsync(_project.Root, start: true, None);

        Assert.True(status.Available);
        Assert.Contains(_host.CliCalls, c => c.SequenceEqual(new[] { "--root", _project.Root.Path, "server", "--daemon" }));
    }

    [Fact]
    public async Task NoServer_AndNoStart_IsProviderUnavailable_AndStartsNothing()
    {
        _host.Servers.Clear();

        var status = await _provider.StatusAsync(_project.Root, start: false, None);

        Assert.False(status.Available);
        Assert.Equal(CodeIntelReasons.ProviderUnavailable, status.Reason);
        Assert.DoesNotContain(_host.CliCalls, c => c.Contains("server"));
    }

    [Fact]
    public async Task AnIntegrationApiLci_IsFoundThroughStatus_WithoutTheRegistryListing()
    {
        _host.Servers.Clear();
        _host.PingRoot = _project.Root.Path;
        _host.StatusJson = new { status = "running", running = true, ready = true, address = "/run/lci/x.sock", root = _project.Root.Path, api_version = 1 };

        var address = await _provider.EndpointAsync(_project.Root, start: false, None);

        Assert.Equal("/run/lci/x.sock", address);
        Assert.DoesNotContain(_host.CliCalls, c => c.SequenceEqual(new[] { "servers", "--json" }));
    }

    [Fact]
    public async Task AStatusSayingNotRunning_IsNotRunning_EvenThoughItNamesAnAddress()
    {
        _host.StatusJson = new { status = "not running", running = false, ready = false, address = "/run/lci/x.sock", root = _project.Root.Path };

        Assert.Null(await _provider.EndpointAsync(_project.Root, start: false, None));
    }

    [Fact]
    public async Task AServerWhosePingNamesAnotherRoot_IsNotUsed()
    {
        _host.PingRoot = "/some/other/root";

        var address = await _provider.EndpointAsync(_project.Root, start: false, None);

        Assert.Null(address);
    }

    [Fact]
    public async Task AServerThatStoppedAnswering_IsRediscoveredOnce_ThenReportedUnavailable()
    {
        // The rediscovery finds no live server and ends by waiting out the listen budget, so this
        // test pays all of it: a short one, since what is asserted is the answer after giving up.
        // (It was the class's 5s, the longest test in the gate's parallel phase.)
        var provider = new LciProvider(_host, listenWait: TimeSpan.FromMilliseconds(200), pollInterval: TimeSpan.FromMilliseconds(1));
        _host.Answer("/search", new { results = Array.Empty<object>() });
        Assert.True((await provider.SearchAsync(_project.Root, new CodeSearchQuery("x", CodeSearchModes.Literal, [], 10, false), None)).Available);

        _host.PostThrows = new HttpRequestException("connection refused");
        var answer = await provider.SearchAsync(_project.Root, new CodeSearchQuery("x", CodeSearchModes.Literal, [], 10, false), None);

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.ProviderUnavailable, answer.Reason);
    }

    [Theory]
    [InlineData("/run/user/1000/lci/lci-1000-1a2b.sock", true)]
    [InlineData("127.0.0.1:7123", false)]
    public void ParseAddress_AcceptsASocketPathOrLoopbackTcp(string address, bool isSocket)
    {
        var (socket, uri) = LciHost.ParseAddress(address);
        Assert.Equal(isSocket, socket is not null);
        Assert.NotNull(uri);
    }

    [Theory]
    [InlineData("10.0.0.5:7123")]
    [InlineData("example.com:80")]
    [InlineData("nonsense")]
    public void ParseAddress_RefusesAnythingOffTheHost(string address)
        => Assert.Throws<ArgumentException>(() => LciHost.ParseAddress(address));

    [Fact]
    public void FindExecutable_PrefersTheOverride_ThenPath_ThenTheInstallDirectories()
    {
        var bin = Path.Combine(_project.Directory, "bin");
        var home = Path.Combine(_project.Directory, "home");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(Path.Combine(home, ".local", "bin"));
        var name = OperatingSystem.IsWindows() ? "lci.exe" : "lci";
        var onPath = Path.Combine(bin, name);
        var installed = Path.Combine(home, ".local", "bin", name);
        File.WriteAllText(installed, "");

        Assert.Equal(installed, LciHost.FindExecutable(null, bin, home));
        File.WriteAllText(onPath, "");
        Assert.Equal(onPath, LciHost.FindExecutable(null, bin, home));
        Assert.Equal(installed, LciHost.FindExecutable(installed, bin, home));
        Assert.Null(LciHost.FindExecutable(Path.Combine(bin, "missing"), bin, home));
    }
}
