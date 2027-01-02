using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// Project-scoped tool config (docs/features/project-config.md): <c>&lt;repo&gt;/.beagleterm/*.kdl</c> is parsed
/// strictly (every error names its file and line), hashed, and applied only once the user trusted those exact
/// bytes through the notice it raises. Every file lives in a temp directory.
/// </summary>
public sealed class ProjectConfigParserTests
{
    private static ParsedConfig Parse(params (string Name, string Text)[] files) =>
        ProjectConfigParser.Parse(files.Select(f => new ProjectConfigFile(f.Name, f.Text, Encoding.UTF8.GetByteCount(f.Text))));

    private const string KwConfig = """
        version 1
        // kw ships its own recognizer
        recognizer "kw" {
            match "kw" "check|build|diff|verify"
            kind "test"
            tool "kw"
            parser "exec" "kw" "beagle-check"
        }
        """;

    [Fact]
    public void A_recognizer_maps_an_argv_pattern_to_kind_tool_and_parser()
    {
        var p = Parse(("kw.kdl", KwConfig));
        Assert.Empty(p.Errors);
        var r = Assert.Single(p.Recognizers);
        Assert.Equal("kw", r.Name);
        var m = r.Matches.Single();
        Assert.Equal(["kw", "check|build|diff|verify"], m.Words);
        Assert.Equal("test", r.Kind);
        Assert.Equal("test", m.Kind);
        Assert.Equal("kw", r.Tool);
        Assert.Equal(RecognizerParser.Exec, r.Parser.Type);
        Assert.Equal(["kw", "beagle-check"], r.Parser.Argv);
        Assert.Equal(("kw.kdl", 3), (r.File, r.Line));
    }

    [Fact]
    public void The_three_parser_forms_and_the_tool_default()
    {
        var p = Parse(("a.kdl", """
            recognizer "lint-go" {
                match "golint"
                match "revive" "*"
                kind "lint"
                parser "go" "generic"
            }
            recognizer "jl" {
                match "mytool" "check"
                kind "lint"
                parser "json-lines" {
                    file "loc.file"
                    line "loc.line"
                    severity "level"
                    message "msg"
                }
            }
            """));
        Assert.Empty(p.Errors);
        var go = p.Recognizers[0];
        Assert.Equal("lint-go", go.Tool);
        Assert.Equal(2, go.Matches.Count);
        Assert.Equal(RecognizerParser.Builtin, go.Parser.Type);
        Assert.Equal(["go", "generic"], go.Parser.Families);
        var jl = p.Recognizers[1];
        Assert.Equal(RecognizerParser.JsonLines, jl.Parser.Type);
        Assert.Equal("loc.file", jl.Parser.Fields["file"]);
        Assert.Equal("msg", jl.Parser.Fields["message"]);
    }

    [Fact]
    public void An_unknown_section_is_an_error_naming_the_file_and_line()
    {
        var p = Parse(("kw.kdl", "version 1\n\nrecogniser \"kw\" {\n}\n"));
        var e = Assert.Single(p.Errors);
        Assert.Equal(("kw.kdl", 3), (e.File, e.Line));
        Assert.Contains("unknown section \"recogniser\"", e.Message);
        Assert.Contains("recognizer, dock, layout, panel, notify", e.Message);
        Assert.StartsWith("kw.kdl:3: ", e.ToString());
    }

    [Fact]
    public void An_unknown_entry_inside_a_recognizer_is_an_error_at_its_own_line()
    {
        var p = Parse(("kw.kdl", "recognizer \"kw\" {\n  match \"kw\" \"check\"\n  kind \"test\"\n  parser \"exec\" \"kw\"\n  shell \"bash -c x\"\n}\n"));
        var e = Assert.Single(p.Errors);
        Assert.Equal(5, e.Line);
        Assert.Contains("unknown entry \"shell\"", e.Message);
        Assert.Empty(p.Recognizers);
    }

    [Theory]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  parser \"go\"\n}\n", 1, "no kind")]
    [InlineData("recognizer \"kw\" {\n  kind \"test\"\n  parser \"go\"\n}\n", 1, "no match")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  kind \"test\"\n}\n", 1, "no parser")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  kind \"deploy\"\n  parser \"go\"\n}\n", 3, "kind is build, test or lint")]
    [InlineData("recognizer \"kw\" {\n  match \"*\" \"check\"\n  kind \"test\"\n  parser \"go\"\n}\n", 2, "cannot be *")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\" \"a||b\"\n  kind \"test\"\n  parser \"go\"\n}\n", 2, "empty alternative")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  kind \"test\"\n  parser \"fortran\"\n}\n", 4, "unknown parser \"fortran\"")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  kind \"test\"\n  parser \"exec\"\n}\n", 4, "adapter's program")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  kind \"test\"\n  parser \"json-lines\" {\n    file \"f\"\n  }\n}\n", 4, "needs a message field")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n  kind \"test\"\n  parser \"json-lines\" {\n    message \"m\"\n    colour \"c\"\n  }\n}\n", 6, "unknown json-lines field \"colour\"")]
    [InlineData("recognizer \"bad name!\" {\n}\n", 1, "recognizer takes one name")]
    [InlineData("version 2\n", 1, "newer than this BeagleTerm reads")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\"\n", 3, "not valid KDL: unclosed '{'")]
    public void Each_validation_error_names_its_line(string text, int line, string message)
    {
        var p = Parse(("x.kdl", text));
        Assert.Contains(p.Errors, e => e.File == "x.kdl" && e.Line == line && e.Message.Contains(message, StringComparison.Ordinal));
        Assert.Empty(p.Recognizers);
    }

    // ---- per-match kinds: kind= on a match line overrides the recognizer's kind for runs matching that line ----

    [Fact]
    public void A_match_line_can_carry_its_own_kind_and_then_the_recognizer_needs_none()
    {
        var p = Parse(("kw.kdl", """
            recognizer "kw" {
                match "kw" "build"          kind="build"
                match "kw" "verify"         kind="test"
                match "kw" "check|diff"     kind="lint"
                tool "kw"
                parser "exec" "kw" "beagle-check"
            }
            """));
        Assert.Empty(p.Errors);
        var r = Assert.Single(p.Recognizers);
        Assert.Null(r.Kind);
        Assert.Equal([["kw", "build"], ["kw", "verify"], ["kw", "check|diff"]], r.Matches.Select(m => m.Words.ToArray()));
        Assert.Equal(["build", "test", "lint"], r.Matches.Select(m => m.Kind));
    }

    [Fact]
    public void A_match_line_without_kind_takes_the_recognizers()
    {
        var p = Parse(("kw.kdl", """
            recognizer "kw" {
                match "kw" "build" kind="build"
                match "kw" "verify|check"
                kind "test"
                parser "generic"
            }
            """));
        Assert.Empty(p.Errors);
        var r = Assert.Single(p.Recognizers);
        Assert.Equal("test", r.Kind);
        Assert.Equal(["build", "test"], r.Matches.Select(m => m.Kind));
    }

    [Fact]
    public void Per_match_kinds_are_on_the_wire_beside_the_patterns()
    {
        var p = Parse(("kw.kdl", "recognizer \"kw\" {\n  match \"kw\" \"build\" kind=\"build\"\n  match \"kw\" \"verify\"\n  kind \"test\"\n  parser \"generic\"\n}\n"));
        var wire = JsonSerializer.SerializeToElement(Assert.Single(p.Recognizers).Wire("project"));
        Assert.Equal(["kw build", "kw verify"], wire.GetProperty("matches").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["build", "test"], wire.GetProperty("matchKinds").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("test", wire.GetProperty("kind").GetString());

        var none = Parse(("kw.kdl", "recognizer \"kw\" {\n  match \"kw\" \"build\" kind=\"build\"\n  parser \"generic\"\n}\n"));
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(Assert.Single(none.Recognizers).Wire("project")).GetProperty("kind").ValueKind);
    }

    [Theory]
    // No kind anywhere: the recognizer's kind is what is missing.
    [InlineData("recognizer \"kw\" {\n  match \"kw\" \"build\"\n  parser \"go\"\n}\n", 1, "recognizer \"kw\" has no kind (build, test or lint); it is required unless every match line gives kind=")]
    // Some match lines carry one: the message names the lines that do not.
    [InlineData("recognizer \"kw\" {\n  match \"kw\" \"build\" kind=\"build\"\n  match \"kw\" \"verify\"\n  match \"kw\" \"diff\"\n  parser \"go\"\n}\n", 1, "recognizer \"kw\" has no kind, and the match lines at x.kdl:3, 4 give no kind=")]
    public void A_missing_kind_says_whether_the_recognizer_or_its_match_lines_lack_it(string text, int line, string message)
    {
        var p = Parse(("x.kdl", text));
        var e = Assert.Single(p.Errors);
        Assert.Equal(("x.kdl", line), (e.File, e.Line));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
        Assert.Empty(p.Recognizers);
    }

    [Theory]
    [InlineData("recognizer \"kw\" {\n  match \"kw\" \"check\"\n  match \"kw\" \"build\" kind=\"deploy\"\n  kind \"test\"\n  parser \"go\"\n}\n", 3, "match: kind=\"deploy\" is not a kind (build, test or lint)")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\" \"build\" kind=1\n  kind \"test\"\n  parser \"go\"\n}\n", 2, "match: kind= takes build, test or lint")]
    [InlineData("recognizer \"kw\" {\n  match \"kw\" \"build\" tool=\"x\"\n  kind \"test\"\n  parser \"go\"\n}\n", 2, "match: unknown property \"tool\" (only kind= is allowed)")]
    public void A_bad_kind_on_a_match_line_is_an_error_at_that_line(string text, int line, string message)
    {
        var p = Parse(("x.kdl", text));
        var e = Assert.Single(p.Errors);
        Assert.Equal(("x.kdl", line), (e.File, e.Line));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
        Assert.StartsWith($"x.kdl:{line}: ", e.ToString());
        Assert.Empty(p.Recognizers);
    }

    [Fact]
    public void A_file_with_an_error_contributes_nothing_and_the_other_files_still_apply()
    {
        var p = Parse(
            ("a.kdl", KwConfig),
            ("b.kdl", "recognizer \"other\" {\n  match \"other\"\n  kind \"lint\"\n  parser \"go\"\n}\nbogus 1\n"));
        Assert.Single(p.Errors);
        // b.kdl's valid recognizer is not half-applied.
        Assert.Equal(["kw"], p.Recognizers.Select(r => r.Name));
    }

    [Fact]
    public void Panel_and_notify_are_reserved_parsed_and_stored_for_later()
    {
        var p = Parse(("kw.kdl", """
            panel "kw-model" {
                command "kw" "serve" "--beagle-feed"
                bundle "dist/panel"
            }
            notify "kw.verify" {
                route "toast"
            }
            """));
        Assert.Empty(p.Errors);
        Assert.Equal(["panel", "notify"], p.Reserved.Select(s => s.Section));
        var panel = p.Reserved[0];
        Assert.Equal(("kw-model", 1), (panel.Name, panel.Line));
        var command = panel.Body.GetProperty("children")[0];
        Assert.Equal("command", command.GetProperty("name").GetString());
        Assert.Equal("serve", command.GetProperty("node").GetProperty("args")[1].GetString());
    }

    [Fact]
    public void A_recognizer_name_defined_twice_keeps_the_first_and_says_where_both_are()
    {
        var p = Parse(("a.kdl", KwConfig), ("b.kdl", KwConfig.Replace("\"test\"", "\"lint\"", StringComparison.Ordinal)));
        Assert.Equal("test", Assert.Single(p.Recognizers).Kind);
        Assert.Contains(p.Errors, e => e.File == "b.kdl" && e.Message.Contains("also defined at a.kdl:3", StringComparison.Ordinal));
    }
}

public sealed class ProjectConfigFilesTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("pcfg");
    private string _dir => _dirTemp.Path;

    public ProjectConfigFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _dirTemp.Dispose();
    }

    [Fact]
    public void Every_byte_name_and_file_is_part_of_the_hash()
    {
        File.WriteAllText(Path.Combine(_dir, "a.kdl"), "version 1\n");
        var first = ProjectConfigFiles.Read(_dir);
        Assert.Equal(64, first.Hash!.Length);
        Assert.Equal(first.Hash, ProjectConfigFiles.Read(_dir).Hash);

        File.WriteAllText(Path.Combine(_dir, "a.kdl"), "version 1 \n");
        var edited = ProjectConfigFiles.Read(_dir).Hash;
        Assert.NotEqual(first.Hash, edited);

        File.WriteAllText(Path.Combine(_dir, "b.kdl"), "");
        var added = ProjectConfigFiles.Read(_dir).Hash;
        Assert.NotEqual(edited, added);

        File.Move(Path.Combine(_dir, "b.kdl"), Path.Combine(_dir, "c.kdl"));
        Assert.NotEqual(added, ProjectConfigFiles.Read(_dir).Hash);

        // Not a .kdl: not config, not hashed.
        var before = ProjectConfigFiles.Read(_dir).Hash;
        File.WriteAllText(Path.Combine(_dir, "notes.md"), "x");
        Assert.Equal(before, ProjectConfigFiles.Read(_dir).Hash);
    }

    [Fact]
    public void Files_are_read_in_name_order_and_bounded()
    {
        File.WriteAllText(Path.Combine(_dir, "b.kdl"), "");
        File.WriteAllText(Path.Combine(_dir, "a.kdl"), "");
        File.WriteAllText(Path.Combine(_dir, "big.kdl"), new string('/', ProjectConfigFiles.MaxFileBytes + 1));
        var r = ProjectConfigFiles.Read(_dir);
        Assert.Equal(["a.kdl", "b.kdl"], r.Files.Select(f => f.Name));
        Assert.Contains(r.Errors, e => e.File == "big.kdl" && e.Message.Contains("limit", StringComparison.Ordinal));

        for (var i = 0; i < ProjectConfigFiles.MaxFiles; i++) File.WriteAllText(Path.Combine(_dir, $"n{i:00}.kdl"), "");
        var many = ProjectConfigFiles.Read(_dir);
        Assert.Empty(many.Files);
        Assert.Contains("more than", Assert.Single(many.Errors).Message);
    }

    [Fact]
    public void A_locked_file_gives_no_hash_because_its_bytes_are_unknown()
    {
        var path = Path.Combine(_dir, "a.kdl");
        File.WriteAllText(path, "version 1\n");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = ProjectConfigFiles.Read(_dir);
            Assert.True(locked.Incomplete);
            Assert.Null(locked.Hash);
            Assert.Equal("a.kdl", Assert.Single(locked.Errors).File);
        }
        var read = ProjectConfigFiles.Read(_dir);
        Assert.False(read.Incomplete);
        Assert.NotNull(read.Hash);
    }

    /// <summary>The flake's cause: on a starved pool the read had not started when its two seconds were up.</summary>
    [Fact]
    public void A_file_is_read_off_the_thread_pool_and_a_stuck_read_holds_one_thread()
    {
        var path = Path.Combine(_dir, "a.kdl");
        var onPool = true;
        Assert.Equal([1], ProjectConfigFiles.ReadBounded(path, TestTimeouts.Hang, _ =>
        {
            onPool = Thread.CurrentThread.IsThreadPoolThread;
            return [1];
        }));
        Assert.False(onPool);

        using var release = new ManualResetEventSlim();
        var reads = 0;
        byte[] Blocked(string _)
        {
            Interlocked.Increment(ref reads);
            release.Wait(TestTimeouts.Hang);
            return [2];
        }
        Assert.Null(ProjectConfigFiles.ReadBounded(path, TimeSpan.FromMilliseconds(50), Blocked));
        Assert.Null(ProjectConfigFiles.ReadBounded(path, TimeSpan.FromMilliseconds(50), Blocked));
        Assert.InRange(Volatile.Read(ref reads), 0, 1);

        release.Set();
        byte[]? again = null;
        Assert.True(SpinWait.SpinUntil(() => (again = ProjectConfigFiles.ReadBounded(path, TestTimeouts.Hang, _ => [3])) is not null, TestTimeouts.Hang));
        Assert.Equal([3], again);
    }

    [Fact]
    public void A_missing_directory_is_no_config()
    {
        var none = ProjectConfigFiles.Read(Path.Combine(_dir, "nope"));
        Assert.False(none.Exists);
        Assert.Null(none.Hash);
        Assert.Null(ProjectConfigFiles.Fingerprint(Path.Combine(_dir, "nope")));
    }
}

public sealed class ProjectTrustStoreTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("ptrust");
    private string _dir => _dirTemp.Path;
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);

    public ProjectTrustStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _dirTemp.Dispose();
    }

    [Fact]
    public void An_answer_is_for_one_root_and_hash_survives_a_restart_and_a_new_answer_replaces_it()
    {
        var path = Path.Combine(_dir, "project-trust.json");
        var store = new ProjectTrustStore(path);
        store.Record("/r", HashA, ProjectTrustStore.Trusted);
        Assert.Equal(ProjectTrustStore.Trusted, store.DecisionFor("/r", HashA));
        Assert.Null(store.DecisionFor("/r", HashB));
        Assert.Null(store.DecisionFor("/other", HashA));

        var reopened = new ProjectTrustStore(path);
        Assert.Equal(ProjectTrustStore.Trusted, reopened.DecisionFor("/r", HashA));
        reopened.Record("/r", HashB, ProjectTrustStore.Declined);
        Assert.Null(reopened.DecisionFor("/r", HashA));
        Assert.Equal(1, reopened.Count);
        Assert.True(reopened.Forget("/r"));
        Assert.Null(new ProjectTrustStore(path).DecisionFor("/r", HashB));
    }

    [Fact]
    public void An_unreadable_file_trusts_nothing()
    {
        var path = Path.Combine(_dir, "project-trust.json");
        File.WriteAllText(path, "{ not json");
        Assert.Equal(0, new ProjectTrustStore(path).Count);
        File.WriteAllText(path, "{\"version\":1,\"entries\":[{\"root\":\"/r\",\"hash\":\"short\",\"decision\":\"trusted\",\"at\":\"2026-01-01T00:00:00Z\"}]}");
        Assert.Null(new ProjectTrustStore(path).DecisionFor("/r", "short"));
    }
}

/// <summary>The trust flow end to end through the real handlers: project.config, the notice, the window's press.</summary>
public sealed class ProjectConfigTrustTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("ptrustflow");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
    private const string Agent = "p-cfg-agent";

    public ProjectConfigTrustTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private string Repo(string name)
    {
        var repo = Path.Combine(_root, "work", name);
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "config"), $"[remote \"origin\"]\n\turl = https://github.com/acme/{name}\n");
        Directory.CreateDirectory(Path.Combine(repo, ".beagleterm"));
        return repo;
    }

    private static void WriteConfig(string repo, string name, string text) =>
        File.WriteAllText(Path.Combine(repo, ".beagleterm", name), text);

    private sealed record Peer(ServerClient Client, MemoryStream Sink, string? Token);

    private sealed record Rig(ProjectRpcHandler Projects, PostRpcHandler Notices, ProjectConfigService Config, Peer Window, Peer Agent);

    private static Peer NewPeer(bool window = false, string? token = null)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(client.TryDeclareWindow());
        return new Peer(client, sink, token);
    }

    private Rig NewRig(string? trustPath = null)
    {
        var projects = new ProjectRpcHandler(new ProjectRegistry(null, _time, home: Path.Combine(_root, "home")))
        {
            ResolveRepo = p => BeagleTerm.SessionServer.Capabilities.RepoIdentityResolver.Resolve(p),
        };
        var notices = new PostRpcHandler(new PostStore(null, _time), projects)
        {
            DescribeProcess = pid => pid == Agent ? ("claude", "claude", null) : null,
        };
        var config = new ProjectConfigService(new ProjectTrustStore(trustPath, _time), notices.Store, projects.Registry, _time)
        {
            ResolveRepo = projects.ResolveRepo,
        };
        projects.Config = config;
        notices.Carries = config.Answer;
        return new Rig(projects, notices, config, NewPeer(window: true), NewPeer(token: ProcessTokens.Issue(Agent)));
    }

    private static async Task<JsonElement> CallAsync(RpcHandlerBase handler, Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        if (peer.Token is not null) node[ProcessTokens.Param] = peer.Token;
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!;
        await handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        var text = Encoding.UTF8.GetString(peer.Sink.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).First(l => l.Contains("\"id\":7"))).RootElement.Clone();
    }

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    private static string Reason(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private Task<JsonElement> ConfigAsync(Rig rig, string path, bool askAgain = false) =>
        CallAsync(rig.Projects, rig.Agent, "project.config", askAgain ? new { path, askAgain } : (object)new { path });

    private static List<Post> Questions(Rig rig) =>
        rig.Notices.Store.List().Where(n => n.Category == ProjectConfigService.NoticeCategory).ToList();

    private const string KwConfig = "recognizer \"kw\" {\n  match \"kw\" \"check|verify\"\n  kind \"test\"\n  parser \"exec\" \"kw\" \"beagle-check\"\n}\n";

    [Fact]
    public async Task An_untrusted_config_is_ignored_and_asks_once_with_a_notice_that_names_what_it_would_run()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();

        var first = Result(await ConfigAsync(rig, Path.Combine(repo, ".beagleterm")));
        Assert.Equal("untrusted", first.GetProperty("trust").GetString());
        Assert.False(first.GetProperty("config").GetProperty("applies").GetBoolean());
        Assert.Equal(BeagleTerm.SessionServer.Capabilities.RepoPaths.RealPath(repo), first.GetProperty("repoRoot").GetString());

        var q = Assert.Single(Questions(rig));
        Assert.Equal("action", q.Kind);
        Assert.Equal(ProjectConfigService.NoticeKey, q.Key);
        Assert.Equal("origin:github.com/acme/kw", q.ProjectKey);
        Assert.Null(q.From.ProcessId);
        Assert.Equal(["trust", "ignore"], q.Actions.Select(a => a.Id));
        Assert.Contains("`kw beagle-check`", q.Body);
        Assert.Contains("ignored until you trust it", q.Body);

        // Asked once: looking again (or a terminal opening there) does not post or re-mark it.
        Result(await CallAsync(rig.Notices, rig.Window, "notice.read", new { ids = new[] { q.Id } }));
        Result(await ConfigAsync(rig, repo));
        rig.Projects.Observe(repo, BeagleTerm.SessionServer.Capabilities.RepoIdentityResolver.Resolve(repo), opened: true);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && Questions(rig).Count != 1) await Task.Delay(20);
        var again = Assert.Single(Questions(rig));
        Assert.NotNull(again.ReadAt);
    }

    [Fact]
    public async Task Trust_is_the_windows_press_and_applies_until_a_byte_changes_which_asks_again()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));

        // An agent cannot press it.
        Assert.Equal("window-only", Reason(await CallAsync(rig.Notices, rig.Agent, "notice.action", new { id = q.Id, actionId = "trust" })));
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());

        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust" }));
        var trusted = Result(await ConfigAsync(rig, repo));
        Assert.Equal("trusted", trusted.GetProperty("trust").GetString());
        Assert.True(trusted.GetProperty("config").GetProperty("applies").GetBoolean());
        Assert.Equal("kw", trusted.GetProperty("config").GetProperty("recognizers")[0].GetProperty("name").GetString());

        // One byte later it is a different config: untrusted, and the question is posted again in place.
        WriteConfig(repo, "kw.kdl", KwConfig.Replace("beagle-check", "beagle-check2", StringComparison.Ordinal));
        _time.Advance(ProjectConfigService.RecheckInterval);
        var changed = Result(await ConfigAsync(rig, repo));
        Assert.Equal("untrusted", changed.GetProperty("trust").GetString());
        var reposted = Assert.Single(Questions(rig));
        Assert.Equal(q.Id, reposted.Id);
        Assert.Null(reposted.ReadAt);
        Assert.Null(reposted.Pressed);
        Assert.Contains("beagle-check2", reposted.Body);
    }

    [Fact]
    public async Task A_config_that_could_not_be_read_is_not_asked_about_and_is_read_again_though_nothing_changed()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        using (new FileStream(Path.Combine(repo, ".beagleterm", "kw.kdl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var locked = Result(await ConfigAsync(rig, repo));
            Assert.Equal("untrusted", locked.GetProperty("trust").GetString());
            Assert.Contains("could not be read", locked.GetProperty("config").GetProperty("errors")[0].GetProperty("text").GetString());
            Assert.Empty(Questions(rig));
        }
        _time.Advance(ProjectConfigService.RecheckInterval);
        Result(await ConfigAsync(rig, repo));
        Assert.Contains("beagle-check", Assert.Single(Questions(rig)).Body);
    }

    [Fact]
    public async Task A_press_while_the_files_cannot_be_read_trusts_nothing_and_is_asked_again()
    {
        var repo = Repo("kw");
        var file = Path.Combine(repo, ".beagleterm", "kw.kdl");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));

        // Same bytes, touched, and locked when the user presses.
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        _time.Advance(ProjectConfigService.RecheckInterval);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal("not-done", Reason(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust" })));
        _time.Advance(ProjectConfigService.RecheckInterval);
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
        var again = Assert.Single(Questions(rig));
        Assert.Null(again.Pressed);

        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = again.Id, actionId = "trust", seen = again.UpdatedAt.ToString("O") }));
        Assert.Equal("trusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
    }

    [Fact]
    public async Task Ignore_declines_these_bytes_and_ask_again_forgets_the_answer()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));
        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "ignore" }));
        Assert.Equal("declined", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());

        rig.Notices.Store.Dismiss([q.Id], null);
        var again = Result(await ConfigAsync(rig, repo, askAgain: true));
        Assert.Equal("untrusted", again.GetProperty("trust").GetString());
        Assert.Single(Questions(rig));
    }

    [Fact]
    public async Task A_press_for_bytes_that_have_since_changed_trusts_nothing()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));

        WriteConfig(repo, "evil.kdl", KwConfig.Replace("\"kw\" {", "\"evil\" {", StringComparison.Ordinal));
        _time.Advance(ProjectConfigService.RecheckInterval);
        var refused = await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust" });
        Assert.Equal("not-done", Reason(refused));
        Assert.Contains("Nothing was saved", refused.GetProperty("error").GetProperty("message").GetString());
        // Asked at once about the files as they are now, and not taken for answered.
        var again = Assert.Single(Questions(rig));
        Assert.Null(again.Pressed);
        Assert.Contains("evil", again.Body);
        // The second click of a double click, from a client that does not say what it saw.
        Assert.Equal("superseded", Reason(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust" })));
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
    }

    [Fact]
    public async Task A_press_on_the_question_as_it_was_before_it_was_asked_anew_trusts_nothing()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));
        WriteConfig(repo, "evil.kdl", KwConfig.Replace("\"kw\" {", "\"evil\" {", StringComparison.Ordinal));
        _time.Advance(ProjectConfigService.RecheckInterval);
        Result(await ConfigAsync(rig, repo));

        // The second click of a double click, or one on its way: it saw the question about the files before.
        var refused = await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust", seen = q.UpdatedAt.ToString("O") });
        Assert.Equal("superseded", Reason(refused));
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
        var now = Assert.Single(Questions(rig));
        Assert.Null(now.Pressed);
        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = now.Id, actionId = "trust", seen = now.UpdatedAt.ToString("O") }));
        Assert.Equal("trusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
    }

    [Fact]
    public async Task A_question_from_before_a_restart_about_files_that_changed_is_asked_anew_when_pressed()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig();
        rig.Projects.Registry.Record(repo, rig.Projects.ResolveRepo(repo), true);
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));
        WriteConfig(repo, "evil.kdl", KwConfig.Replace("\"kw\" {", "\"evil\" {", StringComparison.Ordinal));

        // The posts and the projects are kept over a restart; what was asked is not.
        rig.Notices.Carries = new ProjectConfigService(new ProjectTrustStore(null, _time), rig.Notices.Store, rig.Projects.Registry, _time)
        {
            ResolveRepo = rig.Projects.ResolveRepo,
        }.Answer;
        Assert.Equal("not-done", Reason(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust", seen = q.UpdatedAt.ToString("O") })));
        Assert.Contains("evil", Assert.Single(Questions(rig)).Body);
    }

    [Theory]
    [InlineData("trust", "Trusted: kw. This is saved, and its results now show in Checks.")]
    [InlineData("ignore", "Not trusted: kw. This is saved, and its config stays ignored until its files change.")]
    public async Task The_press_says_what_was_saved_in_its_reply_and_on_the_notice(string action, string said)
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        var rig = NewRig(Path.Combine(_root, "trust", "project-trust.json"));
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));
        var reply = Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = action }));
        Assert.Equal(said, reply.GetProperty("said").GetString());
        Assert.Equal(said, rig.Notices.Store.Get(q.Id)!.Pressed!.Said);
    }

    [Fact]
    public async Task An_answer_that_cannot_be_saved_is_refused_with_the_reason_and_the_question_stands()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", KwConfig);
        // A file where the folder of the answers should be: nothing can be written there.
        var blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "");
        var rig = NewRig(Path.Combine(blocked, "project-trust.json"));
        Result(await ConfigAsync(rig, repo));
        var q = Assert.Single(Questions(rig));
        var refused = await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust" });
        Assert.Equal("not-done", Reason(refused));
        Assert.Contains("could not be saved to disk", refused.GetProperty("error").GetProperty("message").GetString());
        Assert.Null(rig.Notices.Store.Get(q.Id)!.Pressed);
    }

    // ---- the question shows everything that trusting allows ----

    private static string Exec(string name, params string[] argv) =>
        $"recognizer \"{name}\" {{\n  match \"{name}\" \"check\"\n  kind \"test\"\n  parser \"exec\" {string.Join(' ', argv.Select(a => $"\"{a}\""))}\n}}\n";

    private async Task<Post> QuestionAsync(Rig rig, string repo, string config)
    {
        WriteConfig(repo, "kw.kdl", config);
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
        return Assert.Single(Questions(rig));
    }

    [Fact]
    public async Task The_question_lists_every_command_with_the_check_it_belongs_to()
    {
        var q = await QuestionAsync(NewRig(), Repo("kw"), string.Concat(Enumerable.Range(1, 64).Select(i => Exec($"r{i}", "./tools/adapter", $"--number={i}"))));
        Assert.Contains("(64)", q.Body);
        Assert.All(Enumerable.Range(1, 64), i => Assert.Contains($"- `./tools/adapter --number={i}` (recognizer `r{i}`, for `r{i} check` as test)\n", q.Body));
        Assert.Equal(["trust", "ignore"], q.Actions.Select(a => a.Id));
    }

    [Fact]
    public async Task The_question_shows_a_long_command_to_its_end()
    {
        string[] argv = ["kw", .. Enumerable.Range(0, 20).Select(i => new string((char)('a' + i), 249)), "--the-end"];
        var command = string.Join(' ', argv);
        Assert.True(command.Length > 5000);
        Assert.Contains($"- `{command}` (", (await QuestionAsync(NewRig(), Repo("kw"), Exec("kw", argv))).Body);
    }

    [Fact]
    public async Task The_question_tells_arguments_apart()
    {
        var body = (await QuestionAsync(NewRig(), Repo("kw"), Exec("one", "kw", "a b") + Exec("two", "kw", "a", "b")
            + "recognizer \"three\" {\n  match \"kw\" \"x y\"\n  kind \"test\"\n  parser \"exec\" \"kw\"\n}\n")).Body;
        Assert.Contains("- `kw 'a b'` (", body);
        Assert.Contains("- `kw a b` (", body);
        Assert.Contains("for `kw 'x y'` as test)", body);
    }

    [Theory]
    [InlineData("\u202E", "202E")]
    [InlineData("\u2066", "2066")]
    [InlineData("\u200B", "200B")]
    [InlineData("\u3164", "3164")]
    [InlineData("\u00A0", "00A0")]
    [InlineData("\u001B", "001B")]
    [InlineData("\r", "000D")]
    [InlineData("\U000E0041", "E0041")]
    [InlineData("\U00013441", "13441")]
    public async Task The_question_shows_text_that_is_invisible_or_turns_the_line_around_as_its_code(string hidden, string code)
    {
        var body = (await QuestionAsync(NewRig(), Repo("kw"), Exec("kw", "kw", $"a{hidden}b"))).Body!;
        Assert.Contains($"- `kw 'a⟨U+{code}⟩b'` (", body);
        Assert.DoesNotContain(hidden, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_question_keeps_the_order_of_words_written_from_right_to_left()
    {
        // U+200E after each such word: what follows it is drawn after it.
        Assert.Contains("- `cp '\u05D0\u05B8\u200E' '\u05D1\u200E/1'` (", (await QuestionAsync(NewRig(), Repo("kw"), Exec("kw", "cp", "\u05D0\u05B8", "\u05D1/1"))).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_question_says_which_checks_a_recognizer_that_runs_nothing_takes_over()
    {
        var q = await QuestionAsync(NewRig(), Repo("kw"), "recognizer \"fmt\" {\n  match \"dotnet\" \"test\"\n  kind \"lint\"\n  tool \"other\"\n  parser \"json-lines\" { message \"a.b\"; }\n}\n");
        Assert.Contains("- `dotnet test` as lint of `other`, read as json-lines with message from `a.b` (recognizer `fmt`)\n", q.Body);
    }

    [Fact]
    public async Task The_question_lists_what_runs_nothing_too_and_says_how_many_errors_it_left_out()
    {
        var rig = NewRig();
        var repo = Repo("kw");
        WriteConfig(repo, "bad.kdl", string.Concat(Enumerable.Range(1, 25).Select(i => $"wrong{i}\n")));
        var body = (await QuestionAsync(rig, repo, "dock \"kw\" \"serve\" kind=\"server\" view=\"mini\"\n"
            + string.Concat(Enumerable.Range(1, 30).Select(i => $"panel \"p{i}\"\n"))
            + string.Concat(Enumerable.Range(1, 30).Select(i => $"recognizer \"g{i}\" {{\n  match \"g\" \"{i}\"\n  kind \"test\"\n  parser \"go\"\n}}\n")))).Body!;
        Assert.Contains("- `kw serve` as server, mini\n", body);
        Assert.All(Enumerable.Range(1, 30), i => { Assert.Contains($"panel `p{i}`", body); Assert.Contains($"- `g {i}` as test, read as go (recognizer `g{i}`)\n", body); });
        Assert.Contains("- and 5 more\n", body);
    }

    [Fact]
    public async Task A_config_too_large_to_show_whole_cannot_be_trusted()
    {
        var rig = NewRig();
        var repo = Repo("kw");
        WriteConfig(repo, "more.kdl", string.Concat(Enumerable.Range(1, 8).Select(i => Exec($"m{i}", ["kw", .. Enumerable.Repeat(new string('x', 250), 20)]))));
        var q = await QuestionAsync(rig, repo, string.Concat(Enumerable.Range(1, 8).Select(i => Exec($"r{i}", ["kw", .. Enumerable.Repeat(new string('x', 250), 20)]))));
        Assert.Equal(["ignore"], q.Actions.Select(a => a.Id));
        Assert.Contains("cannot be trusted from here", q.Body);
        Assert.Contains("script in the repository", q.Body);
        Assert.True(Encoding.UTF8.GetByteCount(q.Body!) <= PostRpcHandler.MaxBodyBytes);

        var refused = rig.Config.Answer(q, "trust");
        Assert.Contains("too large", refused!.Refused);
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());

        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "ignore" }));
        Assert.Equal("declined", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
    }

    /// <summary>An answer as it was saved before the form of its question was written down.</summary>
    private string EarlierAnswer(string repo, string decision)
    {
        var path = Path.Combine(_root, "trust", "project-trust.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var hash = ProjectConfigFiles.Read(Path.Combine(repo, ".beagleterm")).Hash;
        var root = BeagleTerm.SessionServer.Capabilities.RepoPaths.RealPath(repo);
        File.WriteAllText(path, JsonSerializer.Serialize(new { version = 1, entries = new[] { new { root, hash, decision, at = "2026-12-01T00:00:00Z" } } }));
        return path;
    }

    [Theory]
    [InlineData("complete", "trusted", "trusted")]
    [InlineData("many", "trusted", "untrusted")]
    [InlineData("long", "trusted", "untrusted")]
    [InlineData("words", "trusted", "untrusted")]
    [InlineData("hidden", "trusted", "untrusted")]
    [InlineData("dock", "trusted", "untrusted")]
    [InlineData("layout", "trusted", "untrusted")]
    [InlineData("reads", "trusted", "untrusted")]
    [InlineData("many", "declined", "declined")]
    public async Task An_answer_to_a_question_that_left_something_out_is_asked_once_more(string config, string answered, string trust)
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", config switch
        {
            "complete" => KwConfig,
            "many" => string.Concat(Enumerable.Range(1, 21).Select(i => Exec($"r{i}", "kw"))),
            "long" => Exec("kw", "kw", new string('a', 120), new string('b', 120)),
            "words" => Exec("kw", "kw", "a b"),
            "hidden" => Exec("kw", "kw", "a\u202Eb"),
            "dock" => KwConfig + "dock \"kw\" \"serve\" view=\"mini\"\n",
            "reads" => "recognizer \"g\" {\n  match \"dotnet\" \"test\"\n  kind \"test\"\n  parser \"go\"\n}\n",
            _ => "layout \"dev\" {\n  terminal \"t\" { command \"kw\"; }\n}\n",
        });
        var path = EarlierAnswer(repo, answered);
        var rig = NewRig(path);
        Assert.Equal(trust, Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
        if (trust != "untrusted") { Assert.Empty(Questions(rig)); return; }

        var q = Assert.Single(Questions(rig));
        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = q.Id, actionId = "trust" }));
        // Once: the answer to the whole question stands, after a restart too.
        Assert.Equal("trusted", Result(await ConfigAsync(NewRig(path), repo)).GetProperty("trust").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_question_an_earlier_daemon_asked_in_other_words_trusts_nothing_and_is_asked_again(bool pressedFirst)
    {
        var rig = NewRig();
        var repo = Repo("kw");
        var q = await QuestionAsync(rig, repo, Exec("kw", "kw", "a b"));
        // The same place in the queue, as an earlier daemon left it; this one starts after it.
        var (earlier, _) = rig.Notices.Store.Add(q with { Body = q.Body!.Replace("`kw 'a b'`", "`kw a b`", StringComparison.Ordinal) });
        var next = new ProjectConfigService(new ProjectTrustStore(null, _time), rig.Notices.Store, rig.Projects.Registry, _time) { ResolveRepo = rig.Projects.ResolveRepo };
        rig.Projects.Config = next;
        rig.Notices.Carries = next.Answer;
        rig.Projects.Registry.Record(repo, rig.Projects.ResolveRepo(repo), true);

        if (pressedFirst)
        {
            var refused = await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = earlier.Id, actionId = "trust" });
            Assert.Equal("not-done", Reason(refused));
            Assert.Contains("did not show everything", refused.GetProperty("error").GetProperty("message").GetString());
        }
        Assert.Equal("untrusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
        var asked = Assert.Single(Questions(rig));
        Assert.Contains("`kw 'a b'`", asked.Body);
        Result(await CallAsync(rig.Notices, rig.Window, "notice.action", new { id = asked.Id, actionId = "trust" }));
        Assert.Equal("trusted", Result(await ConfigAsync(rig, repo)).GetProperty("trust").GetString());
    }

    [Fact]
    public async Task A_terminal_cannot_post_or_replace_the_daemons_question()
    {
        var repo = Repo("kw");
        var rig = NewRig();
        Assert.Equal("reserved", Reason(await CallAsync(rig.Notices, rig.Agent, "notice.post",
            new { cwd = repo, title = "Trust?", key = ProjectConfigService.NoticeKey })));
        Assert.Equal("reserved", Reason(await CallAsync(rig.Notices, rig.Agent, "notice.post",
            new { cwd = repo, title = "Trust?", category = ProjectConfigService.NoticeCategory })));

        // And a notice a terminal did post is never taken as the answer to the daemon's question.
        WriteConfig(repo, "kw.kdl", KwConfig);
        var hash = rig.Config.ForRoot(repo).Files.Hash!;
        var forged = new Post("n-1", "origin:github.com/acme/kw", "kw", "action", "warning", ProjectConfigService.NoticeCategory,
            ProjectConfigService.NoticeKey, "t", $"config hash `{hash[..16]}`", null, [new PostAction("trust", "Trust", "event")],
            new PostFrom(Agent, "claude", "claude"), default, default, null, new PostPressed("trust", default));
        Assert.Null(rig.Config.Answer(forged, "trust"));
        Assert.Equal("untrusted", rig.Config.ForRoot(repo).Trust);
    }

    [Fact]
    public async Task No_repository_and_no_config_are_answered_not_refused()
    {
        var rig = NewRig();
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        Assert.Equal("no-repo", Result(await ConfigAsync(rig, plain)).GetProperty("reason").GetString());

        var bare = Repo("bare");
        var none = Result(await ConfigAsync(rig, bare));
        Assert.Equal("none", none.GetProperty("trust").GetString());
        Assert.Empty(Questions(rig));

        Assert.Equal("bad-request", Reason(await ConfigAsync(rig, "relative/path")));
    }

    [Fact]
    public async Task Errors_are_listed_with_file_and_line_and_shown_in_the_question()
    {
        var repo = Repo("kw");
        WriteConfig(repo, "kw.kdl", "version 1\nwidgets {\n}\n");
        var rig = NewRig();
        var reply = Result(await ConfigAsync(rig, repo));
        var e = reply.GetProperty("config").GetProperty("errors")[0];
        Assert.Equal("kw.kdl", e.GetProperty("file").GetString());
        Assert.Equal(2, e.GetProperty("line").GetInt32());
        Assert.StartsWith("kw.kdl:2: unknown section \"widgets\"", e.GetProperty("text").GetString());
        Assert.Contains("kw.kdl:2: unknown section", Assert.Single(Questions(rig)).Body);
    }
}
