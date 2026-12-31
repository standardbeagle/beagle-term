using Xunit;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Tests.PowerShell;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests;

/// <summary>
/// Shares one host across the class (<see cref="SharedPowerShellHostFixture"/>).
/// Every test on <c>_host</c> reads only what its own commands just set (<c>$__LastResult</c> and
/// <c>$__LastObjects</c> are replaced by every command) or nothing at all. Kept on their own host:
/// the two cancellation tests (a stopped pipeline is the thing under test, and one that did not
/// stop would take every later test with it) and the two <c>$__History</c> tests (history
/// accumulates across commands, and they assert its exact length).
/// </summary>
[Collection("PsRunspaceSerial")]
public class PowerShellHostTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public PowerShellHostTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    [Fact]
    public async Task ExecuteAsync_SimpleCommand_ReturnsOutput()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            "Write-Output 'Hello, World!'",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.Single(outputs);
        Assert.Equal("Hello, World!", outputs[0].Content);
        Assert.Equal(OutputStream.Stdout, outputs[0].Stream);
        Assert.Empty(errors);
    }

    /// <summary>As a wildcard, <c>app[id]</c> is the folder <c>appi</c> and not itself.</summary>
    [Fact]
    public void GetChildren_OfAFolderWithBracketsInItsName_ListsThatFolder()
    {
        using var dir = TestTempDir.Create("brackets");
        var brackets = dir.Directory("app[id]");
        File.WriteAllText(Path.Combine(brackets, "page.tsx"), "1");
        File.WriteAllText(Path.Combine(dir.Directory("appi"), "other.tsx"), "1");

        Assert.Equal("page.tsx", Assert.Single(_host.GetChildren(brackets)).DisplayName);
    }

    /// <summary>A file's Mode is computed by a script, so it can be read only where the runspace is.</summary>
    [Fact]
    public void GetChildren_ReadsEveryPropertyOfAFile()
    {
        using var dir = TestTempDir.Create("children");
        File.WriteAllText(Path.Combine(dir.Path, "server.ts"), "1");

        var file = Assert.Single(_host.GetChildren(dir.Path));
        Assert.DoesNotContain("<error reading value>", file.Properties.Values);
        Assert.False(string.IsNullOrEmpty(file.Properties["Mode"]?.ToString()));
    }

    /// <summary>Setting a remote runspace as a thread's default throws: a remote folder then listed nothing.</summary>
    [Fact]
    public void ARemoteRunspace_IsNeverMadeTheThreadsDefault()
    {
        using var remote = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace(
            new System.Management.Automation.Runspaces.SSHConnectionInfo("dev", "build-server", null));
        var before = System.Management.Automation.Runspaces.Runspace.DefaultRunspace;
        using (new DefaultRunspaceScope(remote))
            Assert.Same(before, System.Management.Automation.Runspaces.Runspace.DefaultRunspace);
        Assert.Same(before, System.Management.Automation.Runspaces.Runspace.DefaultRunspace);
    }

    [Fact]
    public async Task ExecuteAsync_ErrorCommand_ReturnsError()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            "Write-Error 'Test error'",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.NotEmpty(errors);
        Assert.Contains("Test error", errors[0]);
    }

    [Fact]
    public async Task ExecuteAsync_GetProcess_ReturnsObjects()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            "Get-Process | Select-Object -First 1",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.NotEmpty(objects);
        Assert.Equal(ObjectKind.Process, objects[0].Kind);
        Assert.NotEmpty(objects[0].Properties);
    }

    [Fact]
    public async Task ExecuteAsync_CanBeCancelled()
    {
        // This test needs its own host since cancellation may leave it in a bad state
        using var host = new PowerShellHost("CancelTest", noPsBashProfile: true);
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        using var cts = new CancellationTokenSource();

        var task = host.ExecuteAsync(
            "Start-Sleep -Seconds 30",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error),
            cts.Token
        );

        await Task.Delay(100);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledWhileRunning_StopsThePipelinePromptly()
    {
        using var host = new PowerShellHost("CancelPromptTest", noPsBashProfile: true);
        using var cts = new CancellationTokenSource();
        var outputs = new List<string>();

        var task = host.ExecuteAsync(
            "1..1000 | ForEach-Object { Write-Output $_; Start-Sleep -Milliseconds 20 }",
            o => { lock (outputs) outputs.Add(o.Content); }, _ => { }, _ => { }, cts.Token);

        // Cancel only once the pipeline is demonstrably running.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            lock (outputs) if (outputs.Count > 0) break;
            await Task.Delay(10);
        }
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TestTimeouts.Hang));

        // The runspace is usable again: the cancelled pipeline really stopped.
        var after = new List<string>();
        await host.ExecuteAsync("Write-Output 'after'", o => after.Add(o.Content), _ => { }, _ => { })
            .WaitAsync(TestTimeouts.Hang);
        Assert.Contains("after", after);
    }

    [Fact]
    public void GetCurrentDirectory_ReturnsPath()
    {
        var cwd = _host.GetCurrentDirectory();

        Assert.NotNull(cwd);
        Assert.NotEmpty(cwd);
    }

    [Fact]
    public async Task ExecuteAsync_SetsLastResult()
    {
        await _host.ExecuteAsync(
            "Write-Output 42",
            _ => { }, _ => { }, _ => { });

        var lastResult = _host.GetVariable("__LastResult");
        Assert.NotNull(lastResult);
        Assert.Equal("42", lastResult.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_SetsLastObjects()
    {
        await _host.ExecuteAsync(
            "Get-Process | Select-Object -First 1",
            _ => { }, _ => { }, _ => { });

        var lastObjects = _host.GetVariable("__LastObjects") as ObjectData[];
        Assert.NotNull(lastObjects);
        Assert.NotEmpty(lastObjects);
        Assert.Equal(ObjectKind.Process, lastObjects[0].Kind);
    }

    [Fact]
    public async Task ExecuteAsync_LargeResult_BoundsLastObjects()
    {
        await _host.ExecuteAsync(
            "1..5000 | ForEach-Object { [pscustomobject]@{ n = $_ } }",
            _ => { }, _ => { }, _ => { });

        var lastObjects = _host.GetVariable("__LastObjects") as ObjectData[];
        Assert.NotNull(lastObjects);
        Assert.NotEmpty(lastObjects);
        Assert.True(lastObjects.Length <= 1000,
            $"__LastObjects retained {lastObjects.Length} objects; expected a bounded window");
    }

    [Fact]
    public async Task ExecuteAsync_SmallResult_KeepsAllLastObjects()
    {
        await _host.ExecuteAsync(
            "1..3 | ForEach-Object { [pscustomobject]@{ n = $_ } }",
            _ => { }, _ => { }, _ => { });

        var lastObjects = _host.GetVariable("__LastObjects") as ObjectData[];
        Assert.NotNull(lastObjects);
        Assert.Equal(3, lastObjects.Length);
    }

    [Fact]
    public async Task ExecuteAsync_History_KeepsRecentSmallResults()
    {
        // Its own host: $__History accumulates across commands and this asserts its exact length.
        using var host = new PowerShellHost("HistoryCountTest", noPsBashProfile: true);
        for (int i = 0; i < 12; i++)
        {
            await host.ExecuteAsync(
                $"1..{i + 1} | ForEach-Object {{ [pscustomobject]@{{ n = $_ }} }}",
                _ => { }, _ => { }, _ => { });
        }

        var history = host.GetVariable("__History") as ObjectData[][];
        Assert.NotNull(history);
        Assert.Equal(10, history.Length);
    }

    [Fact]
    public async Task ExecuteAsync_History_IsByteBounded()
    {
        // Its own host: $__History accumulates across commands and this asserts its length.
        using var host = new PowerShellHost("HistoryBytesTest", noPsBashProfile: true);
        for (int i = 0; i < 3; i++)
        {
            await host.ExecuteAsync(
                "1..1000 | ForEach-Object { [pscustomobject]@{ payload = ('x' * 2000); n = $_ } }",
                _ => { }, _ => { }, _ => { });
        }

        var history = host.GetVariable("__History") as ObjectData[][];
        Assert.NotNull(history);
        Assert.True(history.Length < 3,
            $"history retained {history.Length} large entries; expected byte-bounded eviction");
        Assert.True(ResultObjectWindow.EstimateSize(history.SelectMany(entry => entry)) <= 8L * 1024 * 1024,
            "history exceeded its byte budget");
    }

    [Fact]
    public async Task ExecuteAsync_LastResultPersistsAcrossCommands()
    {
        await _host.ExecuteAsync(
            "Write-Output 'first'",
            _ => { }, _ => { }, _ => { });

        var result1 = _host.GetVariable("__LastResult");
        Assert.Equal("first", result1?.ToString());

        await _host.ExecuteAsync(
            "Write-Output 'second'",
            _ => { }, _ => { }, _ => { });

        var result2 = _host.GetVariable("__LastResult");
        Assert.Equal("second", result2?.ToString());
    }

    [Fact]
    public async Task ExecuteAsync_NoOutput_SetsLastResultNull()
    {
        await _host.ExecuteAsync(
            "Write-Output 'something'",
            _ => { }, _ => { }, _ => { });

        await _host.ExecuteAsync(
            "$null",
            _ => { }, _ => { }, _ => { });

        var lastResult = _host.GetVariable("__LastResult");
        Assert.Null(lastResult);
    }

    [Fact]
    public void ClearScreen_ClearsScreenObjects()
    {
        _host.ClearScreen();

        var screen = _host.GetScreenObjects();
        Assert.Empty(screen);
    }

    [Fact]
    public void GetVariable_ReturnsNullForUndefined()
    {
        var result = _host.GetVariable("__NonExistent_Variable_12345");

        Assert.Null(result);
    }
}

/// <summary>
/// The <see cref="PowerShellHost"/> tests whose claim IS a latency bound, and so assert an
/// elapsed-time upper bound (test-hygiene R3): they run in the serial TimingSensitive collection,
/// while the rest of the runspace tests share PsRunspaceSerial with the parallel phase.
/// </summary>
[Collection("TimingSensitive")]
public class PowerShellHostLatencyTests : IDisposable
{
    private readonly PowerShellHost _host = new("LatencyTests", noPsBashProfile: true);

    public void Dispose() => _host.Dispose();

    /// <summary>
    /// Completion of a pipeline is observed when it happens, not on the next poll. The engine
    /// used to check <c>IsCompleted</c> every 50 ms (a ~62 ms tick on Windows), so even
    /// <c>$null</c> took at least one tick — added to every command and to the start of every
    /// command queued behind it. The MINIMUM over several runs is the mechanism's floor, and is
    /// robust to a loaded box: only one run of twenty has to be unhindered. It is a budget, not
    /// a verdict (<see cref="PerfBudget"/>): a polling regression shows as an overrun on every
    /// run on every machine, which is what separates it from a busy box. (TimingSensitive, so
    /// the measurement is taken alone.)
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_TrivialCommand_IsNotHeldForAPollingTick()
    {
        // Warm the runspace: the first pipelines pay JIT and type-table costs.
        for (var i = 0; i < 3; i++)
            await _host.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var fastest = TimeSpan.MaxValue;
        for (var i = 0; i < 20; i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await _host.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
            if (sw.Elapsed < fastest) fastest = sw.Elapsed;
        }

        // Over budget means completion is being polled rather than awaited (or the box was busy).
        PerfBudget.Check("fastest of 20 trivial commands", fastest, TimeSpan.FromMilliseconds(40));
    }

    [Fact]
    public void GetCompletions_TrailingPipe_ReturnsInstantCompletions()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = _host.GetCompletions("ls | ", 5);
        sw.Stop();

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        PerfBudget.Check("completions after a trailing pipe", sw.Elapsed, TimeSpan.FromSeconds(1));
    }
}

public class SessionManagerTests
{
    [Fact]
    public void CreateSession_ReturnsNewSession()
    {
        using var manager = new SessionManager();

        var session = manager.CreateSession("Test");

        Assert.NotNull(session);
        Assert.Equal("Test", session.Name);
    }

    [Fact]
    public void GetOrCreateDefaultSession_ReturnsSameSession()
    {
        using var manager = new SessionManager();

        var session1 = manager.GetOrCreateDefaultSession();
        var session2 = manager.GetOrCreateDefaultSession();

        Assert.Same(session1, session2);
    }

    [Fact]
    public void CloseSession_RemovesSession()
    {
        using var manager = new SessionManager();
        var session = manager.CreateSession("ToClose");

        manager.CloseSession(session.Id);

        Assert.Null(manager.GetSession(session.Id));
    }

    [Fact]
    public void ListSessions_ReturnsAllSessions()
    {
        using var manager = new SessionManager();
        manager.CreateSession("Session1");
        manager.CreateSession("Session2");

        var sessions = manager.ListSessions();

        Assert.Equal(2, sessions.Count);
    }
}

public class SessionTests
{
    [Fact]
    public async Task ExecuteAsync_AddsToHistory()
    {
        using var dir = TestTempDir.Create("history");
        var tempHistoryFile = dir.File("history.txt");
        using var session = new Session("Test", historyFilePath: tempHistoryFile);

        await session.ExecuteAsync(
            "Write-Output 'test'",
            _ => { },
            _ => { },
            _ => { }
        );

        var history = session.GetHistory();
        Assert.Single(history);
        Assert.Equal("Write-Output 'test'", history[0].Command);
    }

    [Fact]
    public void Cancel_DoesNotThrow()
    {
        using var session = new Session("Test");

        session.Cancel();
    }
}

/// <summary>
/// A single PowerShell runspace shared by every test in one completion test class.
/// xUnit constructs a test class once per test, so a <see cref="PowerShellHost"/> instance field
/// opened (and tore down) a whole runspace — module import, execution-policy bypass, profile
/// sourcing — for every individual test. The completion tests only query the runspace and never
/// mutate it, so one host per class is behaviourally identical and dramatically cheaper.
/// Each class implementing <c>IClassFixture&lt;CompletionHostFixture&gt;</c> gets its own instance.
///
/// <para>
/// Command discovery is warmed before any test asks for a completion. A command-name completion
/// (<c>Get-Proc</c>) on a cold runspace analyses every module on the path, and under a loaded gate
/// that overran the engine's 2s <c>TabExpansion2</c> budget — the completion came back null and
/// <c>GetCompletions_GetProc_ReturnsCommandCompletions</c> failed (18 times in the record) for a
/// reason that is about the box, not about what completion returns. These tests assert content;
/// the cold-start latency is a product question, not theirs.
/// </para>
/// <para>
/// The developer's <c>~/.psbashrc</c> is not sourced (<c>noPsBashProfile</c>): a function or alias
/// it defines is a completion candidate, so it made these results depend on whose machine ran them.
/// </para>
/// </summary>
public sealed class CompletionHostFixture : IAsyncLifetime
{
    public PowerShellHost Host { get; } = new("TestCompletions", noPsBashProfile: true);

    public Task InitializeAsync() => Host.ExecuteAsync(
            "Get-Command -Name Get-Proc* -ErrorAction SilentlyContinue | Out-Null",
            _ => { }, _ => { }, _ => { })
        .WaitAsync(TestTimeouts.Hang);

    public Task DisposeAsync()
    {
        Host.Dispose();
        return Task.CompletedTask;
    }
}

[Collection("PsRunspaceSerial")]
public class CompletionTests : IClassFixture<CompletionHostFixture>
{
    private readonly PowerShellHost _host;

    public CompletionTests(CompletionHostFixture fixture) => _host = fixture.Host;

    [Fact]
    public void GetCompletions_GetChildItemDash_ReturnsParameters()
    {
        var result = _host.GetCompletions("Get-ChildItem -", 15);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        Assert.Contains(result.Completions, c => c.ResultType == "parameterName");
    }

    [Fact]
    public async Task GetCompletions_CompleterThatWritesAnError_StillReturnsItsMatches()
    {
        // A completer's non-terminating error sets HadErrors on the TabExpansion2 pipeline while
        // the completion beside it is complete. The engine used to drop the whole native answer
        // on HadErrors, so Tab offered nothing (or only a history item) for such a command.
        await _host.ExecuteAsync(
                "function Invoke-ErrCompleterProbe { param([string]$Target) }; " +
                "Register-ArgumentCompleter -CommandName Invoke-ErrCompleterProbe -ParameterName Target " +
                "-ScriptBlock { Write-Error 'completer noise'; 'alpha-probe','beta-probe' }",
                _ => { }, _ => { }, _ => { })
            .WaitAsync(TestTimeouts.Hang);

        const string input = "Invoke-ErrCompleterProbe -Target ";
        var result = _host.GetCompletions(input, input.Length);

        Assert.NotNull(result);
        Assert.Contains(result.Completions, c => c.CompletionText == "alpha-probe");
        Assert.Contains(result.Completions, c => c.CompletionText == "beta-probe");
    }

    [Fact]
    public void GetCompletions_LsDash_ReturnsParameters()
    {
        var result = _host.GetCompletions("ls -", 4);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        // When PsBash is loaded, ls resolves to Invoke-BashLs which provides
        // bash-style flag completions as parameterValue (e.g. -l, -a, -h).
        // Without PsBash, ls resolves to Get-ChildItem with parameterName completions.
        Assert.Contains(result.Completions, c =>
            c.ResultType is "parameterName" or "parameterValue");
    }

    [Fact]
    public void GetCompletions_LsSpace_ReturnsFileCompletions()
    {
        var result = _host.GetCompletions("ls ", 3);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
    }

    [Fact]
    public void GetCompletions_GetProc_ReturnsCommandCompletions()
    {
        var result = _host.GetCompletions("Get-Proc", 8);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        Assert.Contains(result.Completions, c => c.CompletionText == "Get-Process");
    }

    [Fact]
    public void GetCompletions_LsDashPartial_ReturnsMatchingParameters()
    {
        // When PsBash is loaded, ls resolves to Invoke-BashLs which provides
        // bash-style flags (-l, -a, -h, etc.) rather than PS parameters (-Path).
        // Test with a prefix that works for both: "-" returns all flags/params.
        var result = _host.GetCompletions("ls -", 4);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        // Accept any dash-prefixed parameter/flag completion. The concrete names vary by
        // environment: PowerShell aliases may expose -Path, PsBash may expose GNU-style
        // flags, and native /usr/bin/ls completion can return flags such as -A/-D/-P.
        var hasExpectedCompletion = result.Completions.Any(c =>
            c.CompletionText.StartsWith('-') &&
            c.ResultType is "parameterName" or "parameterValue");
        Assert.True(hasExpectedCompletion,
            "Expected dash-prefixed parameter or flag completions. Got: " +
            string.Join(", ", result.Completions.Select(c => c.CompletionText)));
    }

    [Fact]
    public void GetCompletions_CatDash_ReturnsParameters()
    {
        var result = _host.GetCompletions("cat -", 5);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        // When PsBash is loaded, cat resolves to Invoke-BashCat with bash-style
        // flag completions (parameterValue). Without PsBash, Get-Content params.
        Assert.Contains(result.Completions, c =>
            c.ResultType is "parameterName" or "parameterValue");
    }

    [Fact]
    public void GetCompletions_PipedAliasDash_ReturnsParameters()
    {
        var result = _host.GetCompletions("ls | sort -", 11);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        // When PsBash is loaded, sort resolves to Invoke-BashSort with bash-style
        // flag completions (parameterValue) and pipeline sort suggestions (pipelineSort).
        // Without PsBash, Sort-Object provides parameterName completions.
        Assert.Contains(result.Completions, c =>
            c.ResultType is "parameterName" or "parameterValue" or "pipelineSort");
    }
}

public class IsAtPipePositionTests
{
    [Theory]
    [InlineData("ls |", 4, true)]
    [InlineData("ls | ", 5, true)]
    [InlineData("ls |  ", 6, true)]
    [InlineData("Get-Process |", 13, true)]
    [InlineData("Get-Process | ", 14, true)]
    [InlineData("ls | sort", 9, true)]
    [InlineData("ls | whe", 8, true)]
    [InlineData("ls | ?", 6, true)]          // ? alias for Where-Object
    [InlineData("ls | ? ", 7, true)]         // ? with trailing space
    [InlineData("ls | %", 6, true)]          // % alias for ForEach-Object
    [InlineData("ls | % ", 7, true)]         // % with trailing space
    [InlineData("ls -R | ?", 9, true)]       // with flags before pipe
    [InlineData("ls -R | ? ", 10, true)]     // with flags + trailing space
    [InlineData("Get-ChildItem | Where-Object { $_.Name }", 40, false)]
    [InlineData("ls | sort -Descending", 21, false)]  // two words after pipe
    [InlineData("ls", 2, false)]
    [InlineData("ls ", 3, false)]
    [InlineData("ls -Recurse", 11, false)]
    [InlineData("", 0, false)]
    [InlineData("ls | sort | ", 12, true)]
    public void IsAtPipePosition_DetectsCorrectly(string input, int cursor, bool expected)
    {
        var result = PowerShellHost.IsAtPipePosition(input, cursor);
        Assert.Equal(expected, result);
    }
}

[Collection("PsRunspaceSerial")]
public class PipePositionCompletionTests : IClassFixture<CompletionHostFixture>
{
    private readonly PowerShellHost _host;

    public PipePositionCompletionTests(CompletionHostFixture fixture) => _host = fixture.Host;

    [Fact]
    public void GetCompletions_TrailingPipe_IncludesCommonCommands()
    {
        var result = _host.GetCompletions("ls | ", 5);

        Assert.NotNull(result);
        var texts = result.Completions.Select(c => c.CompletionText).ToList();
        Assert.Contains("Where-Object", texts);
        Assert.Contains("Select-Object", texts);
        Assert.Contains("Sort-Object", texts);
        Assert.Contains("ForEach-Object", texts);
    }

    [Fact]
    public void GetCompletions_TrailingPipe_IncludesAliases()
    {
        var result = _host.GetCompletions("ls | ", 5);

        Assert.NotNull(result);
        var texts = result.Completions.Select(c => c.CompletionText).ToList();
        Assert.Contains("?", texts);
        Assert.Contains("%", texts);
        Assert.Contains("select", texts);
        Assert.Contains("sort", texts);
        Assert.Contains("ft", texts);
        Assert.Contains("fl", texts);
        Assert.Contains("gm", texts);
    }

    [Fact]
    public void GetCompletions_LsRPipeQuestionMark_ReturnsFilterCompletions()
    {
        var result = _host.GetCompletions("ls -R | ? ", 10);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        Assert.Contains(result.Completions, c =>
            c.CompletionKind != null && c.CompletionKind.StartsWith("pipeline"));
    }

    [Fact]
    public void GetCompletions_LsRPipeQuestionMarkNoSpace_ReturnsCompletions()
    {
        var result = _host.GetCompletions("ls -R | ?", 9);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
    }

    [Fact]
    public void GetCompletions_LsPipePercentSpace_ReturnsForEachCompletions()
    {
        var result = _host.GetCompletions("ls | % ", 7);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
    }

    [Fact]
    public void GetCompletions_UnknownCommandPipe_StillReturnsCommonCommands()
    {
        var result = _host.GetCompletions("SomeUnknownCmd | ", 17);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Completions);
        var texts = result.Completions.Select(c => c.CompletionText).ToList();
        Assert.Contains("Where-Object", texts);
    }
}
