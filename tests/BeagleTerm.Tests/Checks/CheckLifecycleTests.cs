using System.Text;
using BeagleTerm.SessionServer.Checks;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Checks;

/// <summary>Structured reports: TRX, JUnit, vitest/jest JSON, eslint JSON — with caps and hostile input.</summary>
public class CheckReportParserTests
{
    private static CheckReportParser.Parsed? Parse(string text) => CheckReportParser.TryParse(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Trx()
    {
        var r = Parse("""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="App.Tests.Adds" outcome="Failed">
                  <Output><ErrorInfo><Message>Assert.Equal() Failure</Message>
                  <StackTrace>at App.Tests.Adds() in /src/App.Tests/MathTests.cs:line 14</StackTrace></ErrorInfo></Output>
                </UnitTestResult>
                <UnitTestResult testName="App.Tests.Subs" outcome="Passed" />
                <UnitTestResult testName="App.Tests.Muls" outcome="NotExecuted" />
              </Results>
            </TestRun>
            """);
        Assert.NotNull(r);
        Assert.Equal("trx", r!.Format);
        Assert.Equal((1, 1, 1), (r.Counts.Passed, r.Counts.Failed, r.Counts.Skipped));
        var t = Assert.Single(r.FailedTests);
        Assert.Equal(("App.Tests.Adds", "/src/App.Tests/MathTests.cs", 14), (t.Name, t.File, t.Line));
    }

    [Fact]
    public void JUnit()
    {
        var r = Parse("""
            <testsuites><testsuite name="s">
              <testcase classname="tests.test_math" name="test_add" file="tests/test_math.py" line="7"><failure message="assert 3 == 4"/></testcase>
              <testcase classname="tests.test_math" name="test_sub"/>
              <testcase classname="tests.test_math" name="test_mul"><skipped/></testcase>
            </testsuite></testsuites>
            """);
        Assert.Equal("junit", r!.Format);
        Assert.Equal((1, 1, 1), (r.Counts.Passed, r.Counts.Failed, r.Counts.Skipped));
        Assert.Contains("test_add", Assert.Single(r.FailedTests).Name);
    }

    [Fact]
    public void VitestOrJestJson()
    {
        var r = Parse("""
            {"numPassedTests":5,"numFailedTests":1,"numPendingTests":1,"numTodoTests":1,
             "testResults":[{"name":"/repo/src/a.test.ts","assertionResults":[
               {"fullName":"a adds","status":"failed","failureMessages":["expected 3 to be 4"]},
               {"fullName":"a subs","status":"passed"}]}]}
            """);
        Assert.Equal("jest-json", r!.Format);
        Assert.Equal((5, 1, 2), (r.Counts.Passed, r.Counts.Failed, r.Counts.Skipped));
        Assert.Equal("a adds", Assert.Single(r.FailedTests).Name);
    }

    [Fact]
    public void EslintJson()
    {
        var r = Parse("""
            [{"filePath":"/repo/src/app.js","messages":[
              {"ruleId":"no-unused-vars","severity":2,"message":"'x' is unused","line":3,"column":10},
              {"ruleId":"no-console","severity":1,"message":"console","line":7,"column":1}]}]
            """);
        Assert.Equal("eslint-json", r!.Format);
        Assert.Equal((1, 1), (r.Counts.Errors, r.Counts.Warnings));
        Assert.Equal(("/repo/src/app.js", 3, "no-unused-vars", "error"),
            (r.Diagnostics[0].File, r.Diagnostics[0].Line, r.Diagnostics[0].Code, r.Diagnostics[0].Severity));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a report")]
    [InlineData("{\"numPassedTests\": ")]
    [InlineData("<TestRun><Results><UnitTestResult")]
    [InlineData("{\"hello\": 1}")]
    public void MalformedOrUnknown_IsNull(string text) => Assert.Null(Parse(text));

    [Fact]
    public void ADtd_IsRefused_NoEntityIsExpanded()
    {
        var r = Parse("""
            <?xml version="1.0"?>
            <!DOCTYPE t [<!ENTITY x SYSTEM "file:///etc/passwd">]>
            <testsuite><testcase name="&x;"><failure/></testcase></testsuite>
            """);
        Assert.Null(r);
    }

    [Fact]
    public void FailedTests_AreCapped_CountsAreNot()
    {
        var sb = new StringBuilder("<testsuite>");
        for (var i = 0; i < CheckLimits.MaxFailedTests + 20; i++) sb.Append($"<testcase name=\"t{i}\"><failure/></testcase>");
        sb.Append("</testsuite>");
        var r = Parse(sb.ToString())!;
        Assert.Equal(CheckLimits.MaxFailedTests, r.FailedTests.Count);
        Assert.Equal(CheckLimits.MaxFailedTests + 20, r.Counts.Failed);
        Assert.True(r.Truncated);
    }

    [Fact]
    public void AFileOverTheCap_IsNotRead()
    {
        using var dir = TestTempDir.Create("check-report");
        var path = Path.Combine(dir.Path, "big.json");
        using (var fs = File.Create(path)) fs.SetLength(CheckReportParser.MaxReportBytes + 1);
        Assert.Null(CheckReportParser.TryParseFile(path));
        Assert.Null(CheckReportParser.TryParseFile(Path.Combine(dir.Path, "missing.xml")));
    }
}

/// <summary>The store: run lifecycle, bounded history, the persisted record, change events.</summary>
public sealed class CheckStoreTests : IDisposable
{
    private readonly DirectoryInfo _dir = TestTemp.CreateSubdirectory("beagle-checks-");

    public void Dispose() => _dir.Delete(recursive: true);

    private static CheckRun NewRun(string repo = "/repo", string kind = CheckKinds.Build, string tool = "dotnet", string? id = null) => new()
    {
        Id = id ?? CheckStore.NewId(), Kind = kind, Tool = tool, Command = "dotnet build", Cwd = repo, RepoRoot = repo,
        ProcessId = "p1", StartedAt = DateTime.UtcNow,
    };

    [Fact]
    public void ARun_StartsUpdatesAndFinishes_AnnouncingEachPhase()
    {
        var store = new CheckStore();
        var phases = new List<(string State, CheckStore.Phase Phase)>();
        store.Changed = (r, p) => phases.Add((r.State, p));

        var run = store.Begin(NewRun());
        Assert.True(store.Update(run.Id, new CheckCounts(1, 0, 0, 0, 0), [new("a.cs", 1, 1, "error", "CS1", "bad")], [], false));
        Assert.True(store.Finish(run.Id, CheckStates.Failed, 1));
        Assert.False(store.Finish(run.Id, CheckStates.Passed, 0)); // ends once

        Assert.Equal([(CheckStates.Running, CheckStore.Phase.Started), (CheckStates.Running, CheckStore.Phase.Updated),
            (CheckStates.Failed, CheckStore.Phase.Finished)], phases);
        var done = store.Get(run.Id)!;
        Assert.Equal(1, done.Counts.Errors);
        Assert.Single(done.Diagnostics);
        Assert.NotNull(done.DurationMs);
    }

    /// <summary>A run's findings are published off the thread that ends it: it ends between the two halves of an update.</summary>
    [Fact]
    public void ARunThatEndsWhileItsFindingsArePublished_IsAnnouncedAsEndedLast()
    {
        var store = new CheckStore();
        var said = new List<string>();
        store.Changed = (r, _) => said.Add(r.State);
        var run = store.Begin(NewRun());
        store.AnnouncingForTest = phase =>
        {
            if (phase != CheckStore.Phase.Updated) return;
            store.AnnouncingForTest = null;
            Assert.True(store.Finish(run.Id, CheckStates.Passed, 0));
        };

        Assert.True(store.Update(run.Id, new CheckCounts(0, 1, 0, 0, 0), [], [], false));

        Assert.Equal([CheckStates.Running, CheckStates.Running, CheckStates.Passed], said);
    }

    [Fact]
    public void List_IsTheLatestPerToolInARepo_PlusWhatIsRunning()
    {
        var store = new CheckStore();
        foreach (var _ in Enumerable.Range(0, 3))
        {
            var r = store.Begin(NewRun());
            store.Finish(r.Id, CheckStates.Passed, 0);
        }
        var t = store.Begin(NewRun(kind: CheckKinds.Test, tool: "vitest"));
        var other = store.Begin(NewRun(repo: "/other"));
        store.Finish(other.Id, CheckStates.Failed, 1);

        var list = store.List("/repo/");
        Assert.Equal(2, list.Count);
        Assert.Contains(list, r => r.Id == t.Id && r.State == CheckStates.Running);
        Assert.Equal(3, store.List(null).Count); // the latest build here, the running test, the build elsewhere
        Assert.Equal(5, store.List(null, history: true).Count);
    }

    [Fact]
    public void History_IsBounded_AndTheLatestOfEachToolSurvivesLongest()
    {
        var store = new CheckStore();
        var lint = store.Begin(NewRun(kind: CheckKinds.Lint, tool: "eslint"));
        store.Finish(lint.Id, CheckStates.Passed, 0);
        for (var i = 0; i < CheckStore.MaxHistory + 30; i++)
        {
            var r = store.Begin(NewRun());
            store.Finish(r.Id, CheckStates.Passed, 0);
        }
        Assert.True(store.FinishedCount <= CheckStore.MaxHistory);
        Assert.NotNull(store.Get(lint.Id));
    }

    [Fact]
    public void Running_IsBounded_TheOldestIsEndedAsCancelled()
    {
        var store = new CheckStore();
        var first = store.Begin(NewRun());
        for (var i = 0; i < CheckStore.MaxRunning; i++) store.Begin(NewRun());
        Assert.Equal(CheckStore.MaxRunning, store.RunningCount);
        Assert.Equal(CheckStates.Cancelled, store.Get(first.Id)!.State);
    }

    [Fact]
    public async Task FinishedRuns_ArePersisted_AndReadBackAsRecovered_NeverRunning()
    {
        var path = Path.Combine(_dir.FullName, "checks.json");
        var store = new CheckStore(new CheckRecordFile(path));
        var r = store.Begin(NewRun());
        store.Update(r.Id, new CheckCounts(2, 0, 0, 0, 0), [new("a.cs", 3, 1, "error", "CS1002", "; expected")], [], false);
        store.Finish(r.Id, CheckStates.Failed, 1);
        var running = store.Begin(NewRun(tool: "other"));
        // Finish queued a background write; let it land, or its temp file is still there below.
        await store.QueuedSaveForTest.WaitAsync(TestTimeouts.Hang);
        Assert.True(store.SaveNowForTest());

        var reborn = new CheckStore(new CheckRecordFile(path));
        var back = reborn.Get(r.Id)!;
        Assert.True(back.Recovered);
        Assert.Equal(CheckStates.Failed, back.State);
        Assert.Equal(("a.cs", 3), (back.Diagnostics[0].File, back.Diagnostics[0].Line));
        Assert.Null(reborn.Get(running.Id)); // a run in flight is never restored, and nothing is re-run
        Assert.Equal(0, reborn.RunningCount);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.tmp"));
    }

    [Fact]
    public async Task TheRecord_IsBoundedInSize()
    {
        var path = Path.Combine(_dir.FullName, "checks.json");
        var store = new CheckStore(new CheckRecordFile(path));
        var diags = Enumerable.Range(0, CheckLimits.MaxDiagnostics)
            .Select(i => new CheckDiagnostic($"/repo/{new string('d', 200)}/{i}.cs", i + 1, 1, "error", "CS1", new string('m', 400))).ToList();
        for (var i = 0; i < CheckStore.MaxHistory; i++)
        {
            var r = store.Begin(NewRun(tool: "t" + i));
            store.Update(r.Id, new CheckCounts(diags.Count, 0, 0, 0, 0), diags, [], false);
            store.Finish(r.Id, CheckStates.Failed, 1);
        }
        // Each Finish queued a background write. Let them land: one still writing checks.json.tmp when
        // Dispose deletes the directory fails the test with a sharing violation on Windows.
        await store.QueuedSaveForTest.WaitAsync(TestTimeouts.Hang);
        Assert.True(store.SaveNowForTest());
        Assert.True(new FileInfo(path).Length <= CheckRecordFile.MaxBytes);
        Assert.NotEmpty(new CheckRecordFile(path).Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("{\"version\":1,\"runs\":[{\"id\":null}]}")]
    [InlineData("{\"version\":99,\"runs\":[]}")]
    public void ABadRecord_ReadsAsEmpty(string content)
    {
        var path = Path.Combine(_dir.FullName, "checks.json");
        File.WriteAllText(path, content);
        Assert.Empty(new CheckRecordFile(path).Load());
    }

    [Fact]
    public void Paths_CompareAsTheHostDoes()
    {
        Assert.True(CheckPaths.Same(@"C:\Repo\", "c:/repo"));
        Assert.True(CheckPaths.Same("/repo/", "/repo"));
        // A Unix-style path differs by case on a Unix host, and not on a Windows one, whose filesystem
        // ignores case whatever the separators.
        Assert.Equal(OperatingSystem.IsWindows(), CheckPaths.Same("/Repo", "/repo"));
    }
}

/// <summary>The tracker: a recognised process's output becomes a run that ends passed, failed or cancelled.</summary>
public class CheckTrackerTests
{
    private static (CheckTracker Tracker, CheckStore Store) Make()
    {
        var store = new CheckStore();
        return (new CheckTracker(store, cwd => cwd is null ? null : "/repo"), store);
    }

    private static void Feed(CheckTracker.Live live, string text) => live.Feed(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void AnUnrecognisedCommand_IsNotFollowed()
    {
        var (t, s) = Make();
        Assert.Null(t.Start("p1", "sm", "vim", ["a.txt"], "/repo/src"));
        Assert.Equal(0, s.RunningCount);
    }

    [Fact]
    public void AFailingBuild_EndsFailed_WithItsDiagnostic()
    {
        var (t, s) = Make();
        var live = t.Start("p1", "sm-1", "dotnet", ["build"], "/repo/src")!;
        Feed(live, "/repo/src/Program.cs(3,9): error CS1002: ; expected [/repo/src/App.csproj]\r\n    0 Warning(s)\r\n    1 Error(s)\r\n");
        t.Settle(live, 1, null, cancelled: false);

        var run = s.Get(live.RunId)!;
        Assert.Equal(CheckStates.Failed, run.State);
        Assert.Equal(("build", "dotnet", "/repo", "sm-1", "dotnet build"), (run.Kind, run.Tool, run.RepoRoot, run.SessionManagerId, run.Command));
        Assert.Equal(1, run.Counts.Errors);
        Assert.Equal(("/repo/src/Program.cs", 3), (run.Diagnostics[0].File, run.Diagnostics[0].Line));
        Assert.Equal(1, run.ExitCode);
    }

    [Fact]
    public void ExitZero_IsPassed()
    {
        var (t, s) = Make();
        var live = t.Start("p1", null, "pnpm", ["test"], "/repo")!;
        Feed(live, "      Tests  12 passed (12)\n");
        t.Settle(live, 0, null, cancelled: false);
        var run = s.Get(live.RunId)!;
        Assert.Equal((CheckStates.Passed, 12), (run.State, run.Counts.Passed));
    }

    [Theory]
    [InlineData(130, false)]
    [InlineData(143, false)]
    [InlineData(1, true)]
    public void AStop_IsCancelled_NotFailed(int exitCode, bool killRequested)
    {
        var (t, s) = Make();
        var live = t.Start("p1", null, "cargo", ["test"], "/repo")!;
        if (killRequested) t.OnCancelRequested("p1");
        t.Settle(live, exitCode, null, cancelled: live.CancelRequested);
        Assert.Equal(CheckStates.Cancelled, s.Get(live.RunId)!.State);
    }

    /// <summary>A kill nobody asked for (out of memory) alarms; the one that ends a run that ignored its hang-up does not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AKilledRun_AlarmsOnlyWhereNobodyAskedForIt(bool asked)
    {
        var (t, s) = Make();
        var live = t.Start("p1", null, "cargo", ["test"], "/repo")!;
        await t.OnExited("p1", 137, null, cancelled: asked)!.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(!asked, s.Get(live.RunId)!.Outcome!.Alerts);
    }

    [Fact]
    public async Task OnExited_SettlesFromTheScreen_WhenNothingStreamed()
    {
        var (t, s) = Make();
        var live = t.Start("p1", null, "go test ./...", null, "/repo")!;
        var settle = t.OnExited("p1", 1, "--- FAIL: TestAdd (0.00s)\nFAIL\n");
        Assert.NotNull(settle);
        await settle!.WaitAsync(TestTimeouts.Hang);
        var run = s.Get(live.RunId)!;
        Assert.Equal(CheckStates.Failed, run.State);
        Assert.Equal("TestAdd", Assert.Single(run.FailedTests).Name);
        Assert.Null(t.LiveFor("p1"));
        Assert.Null(t.OnExited("p1", 1, null)); // once
    }

    [Fact]
    public void ATestReport_IsMergedOverTheOutput()
    {
        using var dir = TestTempDir.Create("check-tracker");
        var store = new CheckStore();
        var t = new CheckTracker(store, _ => dir.Path);
        var report = Path.Combine(dir.Path, "report.xml");
        var live = t.Start("p1", null, "pytest", ["--junitxml", report], dir.Path)!;
        File.WriteAllText(report, "<testsuite><testcase name=\"a\"/><testcase name=\"b\"><failure message=\"boom\"/></testcase></testsuite>");
        t.Settle(live, 1, null, cancelled: false);
        var run = store.Get(live.RunId)!;
        Assert.Equal(CheckSources.Report, run.Source);
        Assert.Equal((1, 1), (run.Counts.Passed, run.Counts.Failed));
        Assert.Equal("b", Assert.Single(run.FailedTests).Name.Split('.').Last());
    }

    [Fact]
    public void ARunsCommandLine_HasNoLeasedSecretInIt()
    {
        // Redaction is SecretText's; the tracker's part is to record nothing it did not pass through it.
        var (t, s) = Make();
        var live = t.Start("p1", null, "dotnet", ["build", "-p:Token=abc"], "/repo")!;
        var run = s.Get(live.RunId)!;
        Assert.Equal(run.Command, string.Join(' ', run.Argv!));
    }
}
