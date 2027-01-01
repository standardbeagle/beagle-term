using System.Text;
using BeagleTerm.SessionServer.Checks;
using BeagleTerm.SessionServer.Projects;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Checks;

/// <summary>
/// Check recognizers from config (docs/features/project-config.md, docs/features/checks.md): a configured argv
/// pattern names a check's kind, tool and parser; a trusted project's config is asked before the user's, and both
/// before the built-in table; an exec adapter's record is validated exactly as <c>check.report</c>'s, and it runs
/// bounded, from an argv, and only from trusted config.
/// </summary>
public sealed class ConfigRecognizerTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("cfgrec");
    private string _root => _rootTemp.Path;

    public ConfigRecognizerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private static List<ConfiguredRecognizer> Recognizers(string source, string kdl, string baseDir = "/base")
    {
        var parsed = ProjectConfigParser.Parse([new ProjectConfigFile("t.kdl", kdl, Encoding.UTF8.GetByteCount(kdl))]);
        Assert.Empty(parsed.Errors);
        return parsed.Recognizers.Select(r => new ConfiguredRecognizer(r, source, baseDir)).ToList();
    }

    private static CheckRecognizer.Recognition? Recognize(string line, IReadOnlyList<ConfiguredRecognizer> configured)
        => CheckRecognizer.RecognizeLine(line, configured);

    private const string Kw = """
        recognizer "kw" {
            match "kw" "check|build|diff|verify"
            kind "test"
            parser "exec" "kw" "beagle-check"
        }
        """;

    // ---- matching and precedence ----

    [Theory]
    [InlineData("kw check")]
    [InlineData("kw verify --json src/")]
    [InlineData("kw --quiet diff")]
    [InlineData("/usr/local/bin/kw build")]
    [InlineData("KW.exe check")]
    [InlineData("CI=1 env FOO=bar time kw check")]
    public void A_configured_pattern_recognises_its_commands(string line)
    {
        var r = Recognize(line, Recognizers("project", Kw));
        Assert.NotNull(r);
        Assert.Equal(("test", "kw"), (r!.Kind, r.Tool));
        Assert.Equal(RecognizerParser.Exec, r.Parser!.Type);
        Assert.Equal("project", r.From!.Source);
    }

    [Theory]
    [InlineData("kw serve")]
    [InlineData("kw")]
    [InlineData("kwc check")]
    [InlineData("kw Check")]
    public void Other_commands_are_not_matched(string line)
        => Assert.Null(Recognize(line, Recognizers("project", Kw)));

    [Fact]
    public void A_star_word_takes_any_argument_and_extra_words_are_allowed()
    {
        var c = Recognizers("user", """
            recognizer "mk" {
                match "mk" "*" "check"
                kind "build"
                parser "generic"
            }
            """);
        Assert.NotNull(Recognize("mk -j8 all check extra", c));
        Assert.Null(Recognize("mk all", c));
        Assert.Equal(CheckParserFamilies.Generic, Recognize("mk x check", c)!.Families);
    }

    [Fact]
    public void Project_wins_over_user_and_both_win_over_the_builtin_table()
    {
        var project = Recognizers("project", """
            recognizer "gotest-json" {
                match "go" "test"
                kind "test"
                tool "go-json"
                parser "json-lines" { test "Test"; outcome "Action" }
            }
            """);
        var user = Recognizers("user", """
            recognizer "gotest-user" {
                match "go" "test|vet"
                kind "lint"
                tool "go-user"
                parser "go"
            }
            """);

        // Built-in only.
        Assert.Equal("go", Recognize("go test ./...", [])!.Tool);
        // User before the built-in table.
        Assert.Equal("go-user", Recognize("go test ./...", user)!.Tool);
        // Project before user (the order RecognizersFor gives), user still answers what the project does not.
        List<ConfiguredRecognizer> both = [.. project, .. user];
        Assert.Equal("go-json", Recognize("go test ./...", both)!.Tool);
        Assert.Equal("go-user", Recognize("go vet ./...", both)!.Tool);
        // Neither matches: the table still does.
        Assert.Equal("build", Recognize("go build ./...", both)!.Kind);
        // The structured form (program + args) goes the same way.
        Assert.Equal("go-json", CheckRecognizer.Recognize("go", ["test", "./..."], both)!.Tool);
    }

    [Fact]
    public void Within_one_config_the_first_recognizer_in_file_order_wins()
    {
        var c = Recognizers("project", """
            recognizer "a" {
                match "kw" "check"
                kind "test"
                parser "generic"
            }
            recognizer "b" {
                match "kw" "*"
                kind "lint"
                parser "generic"
            }
            """);
        Assert.Equal("a", Recognize("kw check", c)!.Tool);
        Assert.Equal("b", Recognize("kw lint", c)!.Tool);
    }

    // ---- per-match kinds ----

    private const string KwPerMatch = """
        recognizer "kw" {
            match "kw" "build"          kind="build"
            match "kw" "verify"         kind="test"
            match "kw" "check|diff"     kind="lint"
            tool "kw"
            parser "exec" "kw" "beagle-check"
        }
        """;

    [Theory]
    [InlineData("kw build", "build")]
    [InlineData("kw verify --json src/", "test")]
    [InlineData("kw check", "lint")]
    [InlineData("kw --quiet diff", "lint")]
    public void The_match_line_that_fits_names_the_kind(string line, string kind)
    {
        var r = Recognize(line, Recognizers("project", KwPerMatch));
        Assert.Equal((kind, "kw"), (r!.Kind, r.Tool));
    }

    [Fact]
    public void A_match_lines_kind_wins_and_the_recognizers_kind_is_the_fallback()
    {
        var c = Recognizers("project", """
            recognizer "kw" {
                match "kw" "build" kind="build"
                match "kw" "verify|check"
                kind "test"
                parser "generic"
            }
            """);
        Assert.Equal("build", Recognize("kw build", c)!.Kind);
        Assert.Equal("test", Recognize("kw verify", c)!.Kind);
        Assert.Equal("test", Recognize("kw check", c)!.Kind);
    }

    // ---- json-lines ----

    [Fact]
    public void Json_lines_reads_diagnostics_and_test_outcomes_through_the_field_map()
    {
        var c = Recognizers("project", """
            recognizer "j" {
                match "jt"
                kind "test"
                parser "json-lines" {
                    file "loc.file"; line "loc.line"; col "loc.col"; severity "level"; code "rule"; message "msg"
                    test "name"; outcome "result"
                }
            }
            """);
        var rec = Recognize("jt", c)!;
        Assert.Equal(CheckParserFamilies.None, rec.Families);
        var p = new CheckOutputParser(rec.Families, rec.Parser!.Fields);
        foreach (var line in new[]
        {
            "starting",
            """{"msg":"unused x","level":"warning","rule":"W1","loc":{"file":"src/a.kw","line":3,"col":7}}""",
            """{"msg":"bad type","loc":{"file":"src/b.kw","line":"9"}}""",
            """{"name":"t.one","result":"pass"}""",
            """{"name":"t.two","result":"FAIL","msg":"expected 1"}""",
            """{"name":"t.three","result":"skipped"}""",
            "[1, 2]",
            "{not json",
        })
            p.Line(line);
        p.Finish();

        Assert.Equal((1, 1, 1, 1, 1), (p.Counts.Errors, p.Counts.Warnings, p.Counts.Passed, p.Counts.Failed, p.Counts.Skipped));
        var warn = Assert.Single(p.Diagnostics, d => d.Severity == CheckSeverities.Warning);
        Assert.Equal(("src/a.kw", 3, 7, "W1", "unused x"), (warn.File, warn.Line, warn.Col, warn.Code, warn.Message));
        Assert.Equal(("src/b.kw", 9), (p.Diagnostics.Single(d => d.Severity == CheckSeverities.Error).File, p.Diagnostics.Single(d => d.Severity == CheckSeverities.Error).Line));
        var failed = Assert.Single(p.FailedTests);
        Assert.Equal(("t.two", "expected 1"), (failed.Name, failed.Message));
    }

    // ---- the adapter's record: check.report's validation, not a copy ----

    [Fact]
    public void An_adapter_record_is_read_as_a_check_report()
    {
        var r = CheckAdapter.Interpret(Encoding.UTF8.GetBytes("""
            {"state":"failed","passed":4,"failed":1,
             "diagnostics":[{"file":"a.kw","line":2,"severity":"warning","message":"w"}],
             "failedTests":[{"name":"verify.inv","message":"broke"}]}
            """));
        Assert.Null(r.Error);
        Assert.Equal(CheckStates.Failed, r.State);
        var f = r.Findings!.Value;
        Assert.Equal((0, 1, 4, 1), (f.Counts.Errors, f.Counts.Warnings, f.Counts.Passed, f.Counts.Failed));
        Assert.Equal("verify.inv", Assert.Single(f.FailedTests).Name);
    }

    [Theory]
    [InlineData("", "wrote nothing")]
    [InlineData("passed", "did not write one JSON object")]
    [InlineData("[1]", "check.report params must be a JSON object")]
    [InlineData("""{"diagnostics":{}}""", "diagnostics must be an array")]
    [InlineData("""{"diagnostics":[{"severity":"purple","message":"m"}]}""", "severity must be error, warning or info")]
    [InlineData("""{"errors":-1}""", "errors must be a whole number")]
    [InlineData("""{"state":"great"}""", "state must be")]
    public void A_record_check_report_would_refuse_is_refused_with_its_reason(string stdout, string expected)
    {
        var r = CheckAdapter.Interpret(Encoding.UTF8.GetBytes(stdout));
        Assert.Null(r.Findings);
        Assert.Contains(expected, r.Error);
        // The same answer check.report gives, from the same function.
        if (stdout.StartsWith('[') || stdout.StartsWith("{\"d", StringComparison.Ordinal) || stdout.StartsWith("{\"e", StringComparison.Ordinal))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(stdout);
            Assert.Contains(CheckRpcHandler.ValidateReport(doc.RootElement)!.Message, r.Error);
        }
    }

    [Fact]
    public void A_relative_adapter_path_is_taken_against_the_config_base()
    {
        Assert.Equal("kw", CheckAdapter.ResolveProgram("kw", _root));
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "tools", "a.sh")), CheckAdapter.ResolveProgram("./tools/a.sh", _root));
        var abs = Path.Combine(_root, "x");
        Assert.Equal(abs, CheckAdapter.ResolveProgram(abs, "/elsewhere"));
    }

    // ---- running an adapter: argv, stdin, environment, bounds ----

    private static IReadOnlyList<string> Sh(string script) => ["sh", "-c", script];

    private static readonly Dictionary<string, string> NoEnv = [];

    [SkippableFact]
    public async Task An_adapter_reads_the_output_on_stdin_and_the_run_in_its_environment()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var r = await CheckAdapter.RunAsync(
            Sh("""n=$(grep -c '^FAIL'); printf '{"state":"failed","failed":%s,"failedTests":[{"name":"%s"}]}' "$n" "$BEAGLE_CHECK_TOOL" """),
            _root, _root, Encoding.UTF8.GetBytes("ok a\nFAIL b\nFAIL c\n"),
            new Dictionary<string, string> { ["BEAGLE_CHECK_TOOL"] = "kw" }, TimeSpan.FromSeconds(20));
        Assert.Null(r.Error);
        Assert.Equal(2, r.Findings!.Value.Counts.Failed);
        Assert.Equal("kw", Assert.Single(r.Findings.Value.FailedTests).Name);
    }

    /// <summary>What it started in the background keeps its output open after it ended.</summary>
    [SkippableFact]
    public async Task What_an_adapter_wrote_counts_while_another_program_holds_its_output()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var r = await CheckAdapter.RunAsync(Sh("""sleep 8 & printf '{"state":"passed","passed":3}'"""), _root, _root, default, NoEnv, TimeSpan.FromSeconds(20));
        Assert.Null(r.Error);
        Assert.Equal(3, r.Findings!.Value.Counts.Passed);
    }

    [SkippableFact]
    public async Task Arguments_reach_the_adapter_as_words_never_through_a_shell()
    {
        Skip.If(OperatingSystem.IsWindows(), "printf is a POSIX program");
        var marker = Path.Combine(_root, "pwned");
        // printf's first argument is the format; a shell would run the `touch`.
        var r = await CheckAdapter.RunAsync(["printf", "{\"tool\":\"%s\"}", $"x; touch {marker}"], _root, _root, default, NoEnv, TimeSpan.FromSeconds(20));
        Assert.Null(r.Error);
        Assert.False(File.Exists(marker));
    }

    [SkippableFact]
    public async Task An_adapter_that_runs_too_long_is_stopped_and_says_so()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var r = await CheckAdapter.RunAsync(Sh("sleep 30; echo '{}'"), _root, _root, default, NoEnv, TimeSpan.FromMilliseconds(300));
        Assert.Null(r.Findings);
        Assert.Contains("timed out", r.Error);
    }

    [SkippableFact]
    public async Task An_adapter_that_writes_too_much_is_stopped_and_says_so()
    {
        Skip.If(OperatingSystem.IsWindows(), "yes is a POSIX program");
        var r = await CheckAdapter.RunAsync(["yes"], _root, _root, default, NoEnv, TimeSpan.FromSeconds(20));
        Assert.Null(r.Findings);
        Assert.Contains($"more than {CheckAdapter.MaxStdoutBytes} bytes", r.Error);
    }

    [SkippableFact]
    public async Task An_adapter_that_fails_or_is_missing_says_why()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var failed = await CheckAdapter.RunAsync(Sh("echo 'no kw project here' >&2; exit 3"), _root, _root, default, NoEnv, TimeSpan.FromSeconds(20));
        Assert.Equal("exited with code 3: no kw project here", failed.Error);

        var missing = await CheckAdapter.RunAsync(["bt-no-such-adapter-" + Guid.NewGuid().ToString("N")[..8]], _root, _root, default, NoEnv, TimeSpan.FromSeconds(20));
        Assert.StartsWith("could not start bt-no-such-adapter-", missing.Error);
    }

    // ---- the tracker: an adapter's record ends the run; a failed adapter keeps what the output said ----

    private CheckTracker Tracker(CheckStore store, List<ConfiguredRecognizer> configured)
        => new(store, _ => _root, _ => configured) { AdapterTimeout = TimeSpan.FromSeconds(20) };

    [SkippableFact]
    public async Task A_configured_exec_check_ends_with_the_adapters_record_and_state()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var c = Recognizers("project", """
            recognizer "kw" {
                match "kw" "check"
                kind "test"
                parser "exec" "sh" "-c" "grep -q 'all good' && printf '{\"state\":\"failed\",\"passed\":7,\"failed\":1,\"failedTests\":[\"inv.a\"]}'"
            }
            """, _root);
        var store = new CheckStore();
        var t = Tracker(store, c);
        var live = t.Start("p1", "sm", "kw", ["check"], _root)!;
        Assert.NotNull(live);
        live.Feed(Encoding.UTF8.GetBytes("checking...\nall good\n"));
        // The exit code says passed; the adapter, which read the output, says failed — and wins.
        await t.SettleAsync(live, 0, null, cancelled: false);

        var run = store.Get(live.RunId)!;
        Assert.Equal((CheckStates.Failed, CheckSources.Adapter, 7, 1), (run.State, run.Source, run.Counts.Passed, run.Counts.Failed));
        Assert.Equal("inv.a", Assert.Single(run.FailedTests).Name);
        Assert.Null(run.AdapterError);
    }

    [SkippableFact]
    public async Task A_failed_adapter_keeps_the_outputs_findings_and_names_the_failure()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var c = Recognizers("project", """
            recognizer "kw" {
                match "kw" "check"
                kind "test"
                parser "exec" "sh" "-c" "echo '{\"diagnostics\":7}'"
            }
            """, _root);
        var store = new CheckStore();
        var t = Tracker(store, c);
        var live = t.Start("p1", "sm", "kw", ["check"], _root)!;
        live.Feed(Encoding.UTF8.GetBytes("src/a.kw:3:5: error: bad thing\n"));
        await t.SettleAsync(live, 1, null, cancelled: false);

        var run = store.Get(live.RunId)!;
        Assert.Equal((CheckStates.Failed, CheckSources.Output), (run.State, run.Source));
        Assert.Equal("wrote a record that was refused: diagnostics must be an array", run.AdapterError);
        Assert.Equal(run.AdapterError, run.Wire().GetType().GetProperty("adapterError")!.GetValue(run.Wire()));
    }

    [SkippableTheory]
    [InlineData("build", "build")]
    [InlineData("verify", "test")]
    [InlineData("diff", "lint")]
    public async Task The_matched_kind_is_the_runs_kind_and_reaches_the_adapter_as_BEAGLE_CHECK_KIND(string sub, string kind)
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX sh script");
        var c = Recognizers("project", """
            recognizer "kw" {
                match "kw" "build"          kind="build"
                match "kw" "verify"         kind="test"
                match "kw" "check|diff"     kind="lint"
                parser "exec" "sh" "-c" "printf '{\"state\":\"failed\",\"failed\":1,\"failedTests\":[\"%s\"]}' \"$BEAGLE_CHECK_KIND\""
            }
            """, _root);
        var store = new CheckStore();
        var t = Tracker(store, c);
        var live = t.Start("p1", "sm", "kw", [sub], _root)!;
        Assert.Equal(kind, live.Run.Kind);
        await t.SettleAsync(live, 1, null, cancelled: false);

        var run = store.Get(live.RunId)!;
        Assert.Null(run.AdapterError);
        Assert.Equal(kind, run.Kind);
        Assert.Equal(kind, Assert.Single(run.FailedTests).Name);
    }

    [Fact]
    public async Task A_cancelled_run_is_not_handed_to_its_adapter()
    {
        var marker = Path.Combine(_root, "ran");
        var c = Recognizers("project", $$"""
            recognizer "kw" {
                match "kw" "check"
                kind "test"
                parser "exec" "touch" "{{marker.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            }
            """, _root);
        var store = new CheckStore();
        var t = Tracker(store, c);
        var live = t.Start("p1", "sm", "kw", ["check"], _root)!;
        await t.SettleAsync(live, 130, null, cancelled: false);
        Assert.Equal(CheckStates.Cancelled, store.Get(live.RunId)!.State);
        Assert.False(File.Exists(marker));
    }

    // ---- trust: only a trusted project config, and the user's own, reach the tracker ----

    private string Repo(string name, string kdl)
    {
        var repo = Path.Combine(_root, "work", name);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(repo, ".beagleterm"));
        File.WriteAllText(Path.Combine(repo, ".beagleterm", "kw.kdl"), kdl);
        return repo;
    }

    private (ProjectConfigService Config, ProjectTrustStore Trust) Service(string? userDir = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
        var trust = new ProjectTrustStore(null, time);
        var config = new ProjectConfigService(trust, notices: null, registry: null, time, userDir)
        {
            ResolveRepo = BeagleTerm.SessionServer.Capabilities.RepoIdentityResolver.Resolve,
        };
        return (config, trust);
    }

    [SkippableFact]
    public async Task An_untrusted_projects_exec_recognizer_never_runs_and_a_trusted_one_does()
    {
        Skip.If(OperatingSystem.IsWindows(), "the adapter here is a POSIX program");
        var marker = Path.Combine(_root, "adapter-ran");
        var repo = Repo("kw", $$"""
            recognizer "kw" {
                match "kw" "check"
                kind "test"
                parser "exec" "touch" "{{marker}}"
            }
            """);
        var (config, trust) = Service();
        var store = new CheckStore();
        var t = new CheckTracker(store, _ => repo, config.RecognizersFor) { AdapterTimeout = TimeSpan.FromSeconds(20) };

        // Untrusted: the recognizer is not in effect at all, so `kw check` is not a check and nothing runs.
        Assert.Empty(config.RecognizersFor(repo));
        Assert.Null(t.Start("p1", "sm", "kw", ["check"], repo));
        Assert.False(File.Exists(marker));

        // Declined: the same.
        var view = config.ForPath(repo, ask: false)!;
        var (root, hash) = (view.Root, view.Files.Hash!);
        trust.Record(root, hash, ProjectTrustStore.Declined);
        Assert.Null(t.Start("p2", "sm", "kw", ["check"], repo));

        // Trusted at these bytes: recognised, and its adapter runs at the end.
        trust.Record(root, hash, ProjectTrustStore.Trusted);
        var live = t.Start("p3", "sm", "kw", ["check"], repo);
        Assert.NotNull(live);
        await t.SettleAsync(live!, 0, null, cancelled: false);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void The_users_config_applies_without_asking_after_a_trusted_projects()
    {
        var user = Path.Combine(_root, "user-config");
        Directory.CreateDirectory(user);
        File.WriteAllText(Path.Combine(user, "tools.kdl"), """
            recognizer "kw-user" {
                match "kw" "check|lint"
                kind "lint"
                parser "generic"
            }
            """);
        var repo = Repo("kw", """
            recognizer "kw-project" {
                match "kw" "check"
                kind "test"
                parser "generic"
            }
            """);
        var (config, trust) = Service(user);

        Assert.Equal(ProjectConfigService.TrustUser, config.UserConfig()!.Trust);
        // Untrusted project: only the user's.
        Assert.Equal(["kw-user"], config.RecognizersFor(repo).Select(r => r.Spec.Name));
        Assert.Equal(["kw-user"], config.RecognizersFor(_root).Select(r => r.Spec.Name));

        var view = config.ForPath(repo, ask: false)!;
        trust.Record(view.Root, view.Files.Hash!, ProjectTrustStore.Trusted);
        var both = config.RecognizersFor(repo);
        Assert.Equal(["kw-project", "kw-user"], both.Select(r => r.Spec.Name));
        Assert.Equal(["project", "user"], both.Select(r => r.Source));
        Assert.Equal([view.Root, user], both.Select(r => r.BaseDirectory));
        Assert.Equal("kw-project", CheckRecognizer.Recognize("kw", ["check"], both)!.Tool);
        Assert.Equal("kw-user", CheckRecognizer.Recognize("kw", ["lint"], both)!.Tool);
    }

    /// <summary>The dock's lines: the user's first, a project's only once trusted, and never a question for a redraw.</summary>
    [Fact]
    public void The_users_dock_lines_come_before_a_trusted_projects()
    {
        var user = Path.Combine(_root, "user-config");
        Directory.CreateDirectory(user);
        File.WriteAllText(Path.Combine(user, "dock.kdl"), "dock \"kw\" \"watch\" view=\"icon\"\n");
        var repo = Repo("kw", "dock \"kw\" \"watch\" kind=\"monitor\"\n");
        var (config, trust) = Service(user);

        Assert.Equal("icon", Assert.Single(config.DockLinesFor(repo)).View);
        Assert.Empty(config.RecognizersFor(repo, ask: false));

        var view = config.ForPath(repo, ask: false)!;
        trust.Record(view.Root, view.Files.Hash!, ProjectTrustStore.Trusted);
        Assert.Equal([null, "monitor"], config.DockLinesFor(repo).Select(l => l.Kind));
    }
}
