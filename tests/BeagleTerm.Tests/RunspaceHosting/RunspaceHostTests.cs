using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.RunspaceHosting;

/// <summary>
/// Runs alone: <see cref="RunspaceHostLauncher.Current"/> is process-wide, and every host is a process of
/// its own building a runspace (CPU-heavy beside the rest of the suite).
/// </summary>
[CollectionDefinition("RunspaceHost", DisableParallelization = true)]
public sealed class RunspaceHostCollection { }

/// <summary>Where the tests' hosts are copied to and log, shared by every test so one build is copied once.</summary>
internal static class RunspaceHostTestSetup
{
    /// <summary>
    /// Under the tree's <c>test-results/</c> (gitignored), not the temp directory: the test runner gives
    /// each run a temp directory it deletes, and the hosts' logs are what explains a failure here.
    /// </summary>
    internal static readonly string Root = RepoRoot() is { } repo
        ? Path.Combine(repo, "test-results", "pshost")
        : Directory.CreateTempSubdirectory("bt-pshost-tests-").FullName;

    private static string? RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        return null;
    }

    /// <summary>
    /// The session server's own output directory when it is beside the tests in the tree (a solution
    /// build), which is what a daemon copies; else the test output, which also holds it.
    /// </summary>
    internal static string SourceDir()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var tfm = Path.GetFileName(baseDir);
        var config = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
        for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) continue;
            var own = Path.Combine(dir.FullName, "src", "BeagleTerm.SessionServer", "bin", config, tfm);
            if (File.Exists(Path.Combine(own, "BeagleTerm.SessionServer.dll"))
                && File.Exists(Path.Combine(own, "BeagleTerm.SessionServer.runtimeconfig.json")))
                return own;
            break;
        }
        return AppContext.BaseDirectory;
    }

    internal static RunspaceHostLauncher.Options Options(int maxHosts = 8, params string[] extra) =>
        new(maxHosts, 1024, 60, SourceDir(), Path.Combine(Root, "install"), extra);
}

/// <summary>
/// The runspace host (docs/design/live-upgrade.md §11), the real binary started as the daemon starts it:
/// a hosted session answers as an in-process one does — output in order, exit codes, the directory, busy,
/// cancellation, environment — a command keeps running when its daemon goes away and its output reaches
/// the next one without loss or repeat, a host that dies fails its commands instead of hanging them, an
/// older host still serves, and an incompatible one is refused so the session is built in the daemon.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RunspaceHost")]
public sealed class RunspaceHostTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly List<HostedRunspace> _hosted = [];
    private readonly List<SessionManagerInstance> _managers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var sm in _managers)
        {
            try { await sm.StopAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang); } catch { }
            try { sm.Dispose(); } catch { }
        }
        foreach (var h in _hosted)
        {
            try { await h.StopAsync().WaitAsync(TestTimeouts.Hang); } catch { }
        }
    }

    private async Task<HostedRunspace> LaunchAsync(RunspaceHostLauncher? launcher = null)
    {
        launcher ??= new RunspaceHostLauncher(RunspaceHostTestSetup.Options());
        var hosted = await launcher.LaunchAsync(new SpareHostSpec(null, null), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        _hosted.Add(hosted);
        return hosted;
    }

    private async Task<SessionManagerInstance> ManagerAsync(RunspaceHostLauncher? launcher = null)
    {
        var hosted = await LaunchAsync(launcher);
        var sm = new SessionManagerInstance(hosted.SessionId, "test-client", hosted);
        _managers.Add(sm);
        return sm;
    }

    private sealed class Collected
    {
        public readonly List<string> Lines = [];
        public readonly List<ObjectData> Objects = [];
        public readonly List<string> Errors = [];
        public readonly List<string> Order = [];
        public void Output(OutputBlock b) { lock (this) { Lines.Add(b.Content); Order.Add("o:" + b.Content.TrimEnd()); } }
        public void Object(ObjectData d) { lock (this) { Objects.Add(d); Order.Add("j:" + d.DisplayName); } }
        public void Error(string e) { lock (this) { Errors.Add(e); Order.Add("e:" + e); } }
    }

    private static async Task<Collected> RunAsync(SessionManagerInstance sm, string command, CancellationToken ct = default, string? syncCwd = null)
    {
        var c = new Collected();
        await sm.ExecuteAsync(command, c.Output, c.Object, c.Error, ct, syncCwd).WaitAsync(TestTimeouts.Hang);
        return c;
    }

    private static string Text(Collected c) => string.Join("\n", c.Lines.Select(l => l.TrimEnd())) + "|" +
        string.Join("\n", c.Objects.Select(o => o.DisplayName));

    [Fact]
    public async Task HostedSession_RunsCommands_KeepsVariables_ReportsExitCodeAndDirectory()
    {
        var sw = Stopwatch.StartNew();
        var sm = await ManagerAsync();
        var ready = sw.ElapsedMilliseconds;
        Assert.True(sm.IsHosted);

        sw.Restart();
        var first = await RunAsync(sm, "$global:btProbe = 41; 'hello'");
        output.WriteLine($"cold launch to ready: {ready}ms; first command: {sw.ElapsedMilliseconds}ms");
        Assert.Contains("hello", Text(first));
        Assert.Equal(0, sm.LastExitCode);

        var second = await RunAsync(sm, "$global:btProbe + 1");
        Assert.Contains("42", Text(second));
        Assert.Equal(41L, Convert.ToInt64(sm.GetVariableValue("btProbe")));

        var temp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        await RunAsync(sm, $"Set-Location '{temp}'");
        Assert.Equal(Path.GetFullPath(temp), Path.GetFullPath(sm.Cwd));

        await Assert.ThrowsAsync<System.Management.Automation.RuntimeException>(() => RunAsync(sm, "throw 'boom'"));
    }

    /// <summary>
    /// Bash mode reaches the host: <c>false</c> is a failure there too (bash's status, BashExitStatus), and the same
    /// command in PowerShell mode keeps PowerShell's verdict on it.
    /// </summary>
    [Fact]
    public async Task HostedSession_BashMode_IsJudgedByBashsStatus()
    {
        var sm = await ManagerAsync();
        var command = sm.TranspileBash("false") ?? "false";

        await sm.ExecuteAsync(command, _ => { }, _ => { }, _ => { }, bashMode: true).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, sm.LastExitCode);

        await sm.ExecuteAsync("Write-Output ok", _ => { }, _ => { }, _ => { }, bashMode: true).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, sm.LastExitCode);
    }

    [Fact]
    public async Task HostedSession_StreamsInOrder_AcrossTextObjectsAndErrors()
    {
        var sm = await ManagerAsync();
        var c = await RunAsync(sm, "'a'; [pscustomobject]@{ Name = 'b' }; Write-Error 'c' -ErrorAction Continue; 'd'");
        var kinds = c.Order.Select(o => o[0]).ToList();
        // Text, then the object, then the error, then text: the order the pipeline produced them.
        Assert.True(c.Order.FindIndex(o => o.Contains('a')) < c.Order.FindIndex(o => o.StartsWith("e:")), string.Join(" ", c.Order));
        Assert.True(c.Order.FindIndex(o => o.StartsWith("e:")) < c.Order.FindLastIndex(o => o.Contains('d')), string.Join(" ", c.Order));
        Assert.Single(c.Objects);
        Assert.Contains('j', kinds);
    }

    [Fact]
    public async Task HostedSession_AReadDuringACommand_IsBusy_NotConcurrent()
    {
        var sm = await ManagerAsync();
        var running = RunAsync(sm, "Start-Sleep -Seconds 4; 'slept'");
        await Task.Delay(500);
        Assert.Throws<RunspaceBusyException>(() => sm.GetCompletions("Get-Chi", 7, CancellationToken.None));
        Assert.Contains("slept", Text(await running));
        Assert.NotNull(sm.GetCompletions("Get-Chi", 7, CancellationToken.None));
    }

    [Fact]
    public async Task HostedSession_ACancelledCommand_EndsAsCancelled()
    {
        var sm = await ManagerAsync();
        using var cts = new CancellationTokenSource();
        var running = RunAsync(sm, "Start-Sleep -Seconds 600", cts.Token);
        await Task.Delay(700);
        cts.Cancel();
        // Cancelled, not completed: only the cancel can end a ten-minute sleep inside the hang bound.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Contains("ok", Text(await RunAsync(sm, "'ok'")));
    }

    [Fact]
    public async Task HostedSession_ADirectoryThatCannotBeEntered_RefusesTheCommand()
    {
        var sm = await ManagerAsync();
        var missing = TestTemp.NewPath("bt-no-such-");
        var ex = await Assert.ThrowsAsync<CwdSyncException>(() => RunAsync(sm, "'should not run'", syncCwd: missing));
        Assert.Equal(missing, ex.Path);
    }

    [Fact]
    public async Task HostedSession_Environment_IsTheSessionsOwn_BothWays()
    {
        var sm = await ManagerAsync();
        Assert.True(sm.SetEnvironmentVariable("BT_FROM_PANEL", "panel-value"));
        Assert.Contains("panel-value", Text(await RunAsync(sm, "$env:BT_FROM_PANEL")));

        await RunAsync(sm, "$env:BT_FROM_COMMAND = 'command-value'");
        Assert.Equal("command-value", sm.GetEnvironmentValue("BT_FROM_COMMAND"));
        Assert.Equal("command-value", sm.SnapshotEnvironmentOverlay()["BT_FROM_COMMAND"]);
        Assert.Equal("command-value", sm.GetEnvironmentVariables()["BT_FROM_COMMAND"]);
        Assert.Null(Environment.GetEnvironmentVariable("BT_FROM_COMMAND"));
        Assert.True(sm.DeleteEnvironmentVariable("BT_FROM_COMMAND"));
        Assert.Null(sm.GetEnvironmentValue("BT_FROM_COMMAND"));
    }

    [Fact]
    public async Task HostedSession_ReadsAnswerFromTheHost()
    {
        var sm = await ManagerAsync();
        Assert.NotNull(sm.GetCompletions("Get-ChildIt", 11, CancellationToken.None));
        // A directory of its own, not the machine's temp directory: what that holds is anyone's, and its
        // size is what this read costs (HostedSession_AnAnswerLargerThanAFrame_ArrivesWhole covers a large one).
        var dir = Directory.CreateTempSubdirectory("bt-pshost-read-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "one.txt"), "1");
            var children = Assert.IsAssignableFrom<IEnumerable<ObjectData>>(sm.GetChildren(dir.FullName));
            Assert.Equal("one.txt", Assert.Single(children).DisplayName);
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
        Assert.NotNull(sm.GetCommandHelp("Get-ChildItem -Path ", 20, CancellationToken.None));
        Assert.NotNull(sm.ExplainLine("Get-ChildItem | Select-Object -First 1", CancellationToken.None));
        var form = sm.ReadCommandForm("Get-ChildItem", null, CancellationToken.None);
        Assert.NotNull(form);
        Assert.NotNull(sm.BuildCommandLine("Get-ChildItem", null, new Dictionary<string, JsonElement>
        {
            ["Path"] = JsonSerializer.SerializeToElement("/tmp"),
        }));
        var info = sm.GetEnvironmentInfo();
        Assert.False(string.IsNullOrEmpty(info.PsVersion));
        Assert.NotEqual(SessionManagerInstance.PsVersionFallback, info.PsVersion);
        Assert.False(string.IsNullOrEmpty(sm.HostName));
    }

    /// <summary>
    /// A read whose answer is larger than one frame of the host link (<see cref="RunspaceHostProtocol.MaxFrameBytes"/>)
    /// is answered whole, as the in-process session answers it. A directory of a few thousand entries is
    /// such an answer: CI's shared temp directory grew past it (~4,500 entries) and the host dropped the
    /// reply it could not frame, so the call sat unanswered until its deadline and read as a lost host.
    /// </summary>
    [Fact]
    public async Task HostedSession_AnAnswerLargerThanAFrame_ArrivesWhole()
    {
        var dir = Directory.CreateTempSubdirectory("bt-pshost-big-");
        try
        {
            // Long names, so a few thousand entries are well past one frame however the rows are shaped.
            var stem = new string('n', 200);
            const int count = 3000;
            for (var i = 0; i < count; i++) File.Create(Path.Combine(dir.FullName, $"{stem}-{i:D5}")).Dispose();
            var sm = await ManagerAsync();

            // What is under test is that an answer past one frame arrives whole, not how fast a loaded runner lists
            // 3000 files through the host: on a busy Windows runner the listing alone took 26s and the 7s product
            // budget reported a lost host for a reason that has nothing to do with framing.
            IReadOnlyCollection<ObjectData> children;
            HostedRunspace.ReadDeadline = TimeSpan.FromMinutes(2);
            try { children = Assert.IsAssignableFrom<IReadOnlyCollection<ObjectData>>(sm.GetChildren(dir.FullName)); }
            finally { HostedRunspace.ReadDeadline = HostedRunspace.DefaultReadDeadline; }

            Assert.Equal(count, children.Count);
            Assert.Equal(count, children.Select(c => c.Path).Distinct().Count());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(children, RunspaceHostProtocol.Json).Length;
            Assert.True(bytes > RunspaceHostProtocol.MaxFrameBytes, $"the answer is {bytes} bytes: no larger than a frame, so this proves nothing");
            // The link still answers after it.
            Assert.Contains("ok", Text(await RunAsync(sm, "'ok'")));
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }

    /// <summary>
    /// A file tree's rows (<c>rows: "listing"</c>) are trimmed in the host, so a folder crosses the link in a fraction
    /// of the bytes, and a full listing of the same folder still carries every member.
    /// </summary>
    [Fact]
    public async Task HostedSession_AFileTreesListing_IsTrimmedInTheHost()
    {
        var dir = Directory.CreateTempSubdirectory("bt-pshost-trim-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "one.txt"), "1");
            dir.CreateSubdirectory("two");
            var sm = await ManagerAsync();

            var full = Assert.IsAssignableFrom<IReadOnlyCollection<ObjectData>>(sm.Hosted!.GetChildren(dir.FullName));
            var trimmed = Assert.IsAssignableFrom<IReadOnlyCollection<ObjectData>>(sm.Hosted!.GetChildren(dir.FullName, ListingRows.Listing));

            Assert.Equal(2, trimmed.Count);
            Assert.All(full, r => Assert.True(r.Properties.ContainsKey("LastWriteTimeUtc")));
            Assert.All(trimmed, r =>
            {
                Assert.False(r.Properties.ContainsKey("LastWriteTimeUtc"));
                Assert.True(r.Properties.ContainsKey("LastWriteTime"));
                Assert.True(r.Properties.ContainsKey("FullName"));
            });
            var fullBytes = JsonSerializer.SerializeToUtf8Bytes(full, RunspaceHostProtocol.Json).Length;
            var trimmedBytes = JsonSerializer.SerializeToUtf8Bytes(trimmed, RunspaceHostProtocol.Json).Length;
            Assert.True(trimmedBytes * 10 < fullBytes * 7, $"trimmed {trimmedBytes} bytes of {fullBytes}");

            // The members left out come from the host too, which has the runspace.
            var one = trimmed.Single(r => r.DisplayName == "one.txt");
            Assert.True(one.Partial);
            Assert.Equal(full.Single(r => r.DisplayName == "one.txt").Properties.Keys, sm.GetRowDetails(one.Id, one.Path)!.Properties.Keys);
            Assert.Null(sm.GetRowDetails("gone", null));
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }

    /// <summary>
    /// A daemon that takes no reply parts (an older one) is told the answer is too large, at once: never
    /// left waiting for a reply the host could not frame.
    /// </summary>
    [Fact]
    public async Task HostedSession_AnAnswerLargerThanAFrame_ToADaemonThatTakesNoParts_IsRefusedNotDropped()
    {
        var dir = Directory.CreateTempSubdirectory("bt-pshost-big-");
        try
        {
            var stem = new string('n', 200);
            for (var i = 0; i < 3000; i++) File.Create(Path.Combine(dir.FullName, $"{stem}-{i:D5}")).Dispose();
            var hosted = await LaunchAsync();
            await using var older = await RunspaceHostClient.ConnectAsync(hosted.PipeName, 0, TimeSpan.FromSeconds(10),
                TestTimeouts.Hang, CancellationToken.None, accepts: []).WaitAsync(TestTimeouts.Hang);
            Assert.NotNull(older);

            var ex = await Assert.ThrowsAsync<RunspaceHostCallException>(() =>
                older!.CallAsync("children", new JsonObject { ["path"] = dir.FullName }, Timeout.InfiniteTimeSpan, CancellationToken.None)
                    .WaitAsync(TestTimeouts.Hang));
            Assert.Equal(RunspaceHostProtocol.Errors.TooLarge, ex.Code);
            // The daemon reads it as a refusal it can show: typed, so sm.getChildren answers with it instead of the
            // dispatcher's "Internal error", and naming the limit.
            var shown = Assert.IsType<RunspaceAnswerTooLargeException>(HostedRunspace.MapCallError(ex));
            Assert.Contains("too large to send", shown.Message);
            Assert.Contains($"{RunspaceHostProtocol.MaxReplyBytes / (1024 * 1024)} MB", shown.Message);
            // This client took the host from its HostedRunspace, so it is the one to end it.
            try { await older!.CallAsync("stop", null, HostedRunspace.StopDeadline, CancellationToken.None); } catch { }
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HostedSession_GridSelectionAndStyledRender_ReachTheHostsObjects()
    {
        var sm = await ManagerAsync();
        var c = await RunAsync(sm, "[pscustomobject]@{ Name = 'one'; Size = 1 }, [pscustomobject]@{ Name = 'two'; Size = 2 }");
        var ids = c.Objects.Select(o => o.Id).ToList();
        Assert.Equal(2, ids.Count);

        var (count, missing) = sm.SetSelection(ids);
        Assert.Equal(2, count);
        Assert.Empty(missing);
        Assert.Contains("two", Text(await RunAsync(sm, "$sel[1].Name")));

        var sheet = BeagleTerm.PowerShell.Styling.ObjectStylesheet.Parse("td { color: red }");
        var (render, gone) = sm.RenderStyled(ids, ["Name", "Size"], "td { color: red }", sheet,
            BeagleTerm.SessionServer.Secrets.SecretText.RedactHtml, BeagleTerm.SessionServer.Secrets.SecretText.Redact);
        Assert.Empty(gone);
        Assert.Contains("one", render.Html);
        Assert.Equal(2, render.Rows);
    }

    [Fact]
    public async Task ADaemonThatGoesAway_LeavesTheCommandRunning_AndTheNextResumesItsOutputExactlyOnce()
    {
        var hosted = await LaunchAsync();
        var pipe = hosted.PipeName;
        // The first daemon: a raw client, which starts a command and goes away after a few rows.
        var first = await RunspaceHostClient.ConnectAsync(pipe, 0, TestTimeouts.Hang, TestTimeouts.Hang, CancellationToken.None);
        Assert.NotNull(first);
        // (taking the host from the HostedRunspace, which hears "taken" and lets go without killing it)
        var seen = new List<long>();
        var values = new List<string>();
        var someArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first!.OnEvent = e =>
        {
            if (e.Kind != RunspaceHostProtocol.Events.Output) return;
            lock (values)
            {
                seen.Add(e.Seq);
                values.Add(e.Data.GetProperty("content").GetString()!.Trim());
                if (values.Count >= 3) someArrived.TrySetResult();
            }
        };
        await first.CallAsync("exec", new JsonObject
        {
            ["executionId"] = "resume-probe", ["command"] = "$global:kept = 'yes'; 1..20 | % { \"row$_\"; Start-Sleep -Milliseconds 150 }",
        }, TestTimeouts.Hang, CancellationToken.None);
        await someArrived.Task.WaitAsync(TestTimeouts.Hang);
        first.Freeze();
        var from = first.NextSeq;
        await first.DisposeAsync();

        // A gap while nobody is attached: the command runs on.
        await Task.Delay(800);

        // The successor resumes at the first seq the predecessor did not apply.
        var second = await RunspaceHostClient.ConnectAsync(pipe, from, TestTimeouts.Hang, TestTimeouts.Hang, CancellationToken.None);
        Assert.NotNull(second);
        await using var _ = second!;
        Assert.Equal("resume-probe", second.RunningAtWelcome?.ExecutionId);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.OnEvent = e =>
        {
            if (e.ExecutionId != "resume-probe") return;
            if (e.Kind == RunspaceHostProtocol.Events.Complete) { done.TrySetResult(); return; }
            if (e.Kind != RunspaceHostProtocol.Events.Output) return;
            lock (values)
            {
                seen.Add(e.Seq);
                values.Add(e.Data.GetProperty("content").GetString()!.Trim());
            }
        };
        await done.Task.WaitAsync(TestTimeouts.Hang);

        lock (values)
        {
            Assert.Equal(Enumerable.Range(1, 20).Select(i => $"row{i}"), values);
            Assert.Equal(seen.Distinct().Count(), seen.Count);
        }
        // The session's state is the same session's: the variable the command set is there.
        var variable = await second.CallAsync("var.get", new JsonObject { ["name"] = "kept" }, TestTimeouts.Hang, CancellationToken.None);
        Assert.Equal("yes", variable?["value"]?.GetValue<string>());
        await second.CallAsync("stop", null, TestTimeouts.Hang, CancellationToken.None);
    }

    [Fact]
    public async Task AHostThatDies_FailsItsRunningCommand_AndReportsTheLoss()
    {
        var sm = await ManagerAsync();
        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        sm.Hosted!.Lost += (_, reason) => lost.TrySetResult(reason);
        var running = RunAsync(sm, "Start-Sleep -Seconds 120");
        await Task.Delay(800);

        Process.GetProcessById(sm.Hosted.HostPid).Kill(entireProcessTree: true);

        var ex = await Assert.ThrowsAsync<RunspaceHostLostException>(() => running.WaitAsync(TestTimeouts.Hang));
        Assert.Contains("PowerShell host", ex.Message);
        Assert.Contains("PowerShell host", await lost.Task.WaitAsync(TestTimeouts.Hang));
        Assert.True(sm.RunspaceLost);
        // The next command fails at once, never hangs.
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(sm, "'after'"));
    }

    [Fact]
    public async Task AnOlderHost_FewerFeaturesSameProtocol_StillServes()
    {
        var launcher = new RunspaceHostLauncher(RunspaceHostTestSetup.Options(8,
            "--advertise-protocol", "1", "--advertise-features", RunspaceHostProtocol.Features.Resume));
        var sm = await ManagerAsync(launcher);
        Assert.False(sm.Hosted!.Has(RunspaceHostProtocol.Features.Grids));
        Assert.Contains("still", Text(await RunAsync(sm, "'still serving'")));
    }

    [Fact]
    public async Task AHostOfAProtocolThisBuildCannotDrive_IsRefused()
    {
        var launcher = new RunspaceHostLauncher(RunspaceHostTestSetup.Options(8, "--advertise-protocol", "99"));
        await Assert.ThrowsAsync<RunspaceHostIncompatibleException>(() =>
            launcher.LaunchAsync(new SpareHostSpec(null, null), CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        Assert.Equal(0, launcher.LiveCount);
    }

    [Fact]
    public async Task TheHostLimit_IsEnforced_AndAStoppedHostFreesItsPlace()
    {
        var launcher = new RunspaceHostLauncher(RunspaceHostTestSetup.Options(maxHosts: 1));
        var hosted = await LaunchAsync(launcher);
        await Assert.ThrowsAsync<RunspaceHostLimitException>(() =>
            launcher.LaunchAsync(new SpareHostSpec(null, null), CancellationToken.None));
        await hosted.StopAsync();
        Assert.Equal(0, launcher.LiveCount);
        await LaunchAsync(launcher);
    }

    [Fact]
    public async Task Stop_EndsTheHostProcess()
    {
        var hosted = await LaunchAsync();
        var process = Process.GetProcessById(hosted.HostPid);
        await hosted.StopAsync();
        Assert.True(process.WaitForExit(TestTimeouts.Hang), "the host did not exit after stop");
    }
}

/// <summary>
/// <c>sm.connect</c> with runspace hosts on: the reply says where the runspace is, and a command runs
/// through the daemon's own path — redaction, the console timeline, <c>sm.complete</c> — unchanged.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RunspaceHost")]
public sealed class RunspaceHostDaemonTests : IAsyncLifetime
{
    private Integration.InProcessSessionServer _server = null!;
    private BeagleTerm.Pty.Transport.ISessionBridge _bridge = null!;

    public async Task InitializeAsync()
    {
        RunspaceHostLauncher.Configure(new RunspaceHostLauncher(RunspaceHostTestSetup.Options()));
        (_server, _bridge) = await Integration.InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        try { await _server.DisposeAsync(); }
        finally { RunspaceHostLauncher.Configure(null); }
    }

    [Fact]
    public async Task Connect_BuildsTheRunspaceInAHost_AndExecRunsThroughIt()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
        Assert.False(connect.IsError, connect.Error?.Message);
        var result = connect.Result!.Value;
        Assert.Equal("process", result.GetProperty("runspaceHost").GetString());
        var smId = result.GetProperty("sessionManagerId").GetString()!;

        var completed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new List<string>();
        void OnNotification(object? sender, BeagleTerm.Pty.Transport.WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } payload) return;
            if (e.Method == "sm.output" && payload.TryGetProperty("output", out var o))
                lock (outputs) outputs.Add(o.GetProperty("content").GetString() ?? "");
            if (e.Method == "sm.complete") completed.TrySetResult(payload.Clone());
        }
        _bridge.NotificationReceived += OnNotification;
        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = "'from the host'; $PID", bashMode = false });
        Assert.False(exec.IsError, exec.Error?.Message);
        var complete = await completed.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());

        _bridge.NotificationReceived -= OnNotification;
        lock (outputs) Assert.Contains(outputs, o => o.Contains("from the host"));

        var history = await _bridge.SendRequestAsync("sm.getHistory", new { sessionManagerId = smId, sessionId = smId });
        Assert.False(history.IsError, history.Error?.Message);
        Assert.Contains("from the host", history.Result!.Value.GetRawText());

        // That a job's end was seen is kept in the host with the job, so it outlives this daemon.
        var start = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = "Start-Job { 'done' } | Out-Null", bashMode = false });
        Assert.False(start.IsError, start.Error?.Message);
        JsonElement job = default;
        for (var i = 0; i < 100 && (job.ValueKind == JsonValueKind.Undefined || job.GetProperty("state").GetString() == "Running"); i++)
        {
            await Task.Delay(100);
            var jobs = (await _bridge.SendRequestAsync("sm.jobs.list", new { sessionManagerId = smId })).Result!.Value.GetProperty("jobs");
            if (jobs.GetArrayLength() > 0) job = jobs[0].Clone();
        }
        Assert.False(job.GetProperty("seen").GetBoolean());
        var seen = await _bridge.SendRequestAsync("sm.jobs.seen",
            new { sessionManagerId = smId, instanceId = job.GetProperty("instanceId").GetString() });
        Assert.True(seen.Result!.Value.GetProperty("success").GetBoolean());
        var listed = await _bridge.SendRequestAsync("sm.jobs.list", new { sessionManagerId = smId });
        Assert.True(listed.Result!.Value.GetProperty("jobs")[0].GetProperty("seen").GetBoolean());
    }
}

/// <summary>
/// A live upgrade with hosts on, in phase A (docs/design/live-upgrade.md §11.6 is phase B): the manifest
/// carries a hosted manager as it carries any other, and the successor rebuilds it in the daemon. What must
/// hold already: the reconnect that the adopter's <c>sm.*</c> hold releases finds that rebuilt manager under
/// the same id and launches no second host beside it; the terminal the hosted manager owned moves; the
/// rebuilt session runs commands; and the donor's host does not outlive the donor (its exit stops it,
/// rather than leaving it to the orphan timeout).
/// </summary>
[Trait("Category", "Integration")]
[Collection("RunspaceHost")]
public sealed class RunspaceHostLiveUpgradeTests
{
    [SkippableFact]
    public async Task Upgrade_AHostedManagersReconnect_FindsTheRebuiltManager_AndTheDonorsHostEnds()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        RunspaceHostLauncher.Configure(new RunspaceHostLauncher(RunspaceHostTestSetup.Options()));
        var donor = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        BeagleTerm.SessionServer.SessionServer? successor = null;
        try
        {
            await donor.StartAsync();
            const string sessionKey = "pshost-live-upgrade-tab";
            var (processId, pid, smId) = await Sessions.LiveUpgradeTests.StartTickingTerminalAsync(donor, sessionKey);
            Assert.True(donor.ManagerRegistryForTest.TryGet(smId, out var donorSm), "the donor holds the manager");
            Assert.True(donorSm!.IsHosted, "with hosts on, the donor's manager runs in a host process");
            var hostPid = donorSm.Hosted!.HostPid;
            Assert.True(Sessions.LiveUpgradeTests.IsAlive(hostPid), "the donor's host is running");

            successor = BeagleTerm.SessionServer.SessionServer.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = Sessions.LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            Assert.Equal(1, outcome.Moved);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            Assert.True(Sessions.LiveUpgradeTests.IsAlive(pid), "the terminal survived the donor's exit");
            Assert.False(Sessions.LiveUpgradeTests.IsAlive(hostPid), "the donor's exit stopped its runspace host");

            // At once, as the GUI's reconnect does: the adopter holds sm.* until the rebuild is done.
            await using var client = await DaemonWireClient.ConnectAsync(successor);
            var connect = Sessions.LiveUpgradeTests.Result(
                await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey }), "sm.connect on the successor");
            Assert.Equal(smId, connect.GetProperty("sessionManagerId").GetString());
            Assert.True(connect.GetProperty("reattached").GetBoolean(), $"the reconnect reattached: {connect}");
            Assert.True(successor.ManagerRegistryForTest.TryGet(smId, out var rebuilt), "the successor holds the manager");
            Assert.False(rebuilt!.IsHosted, "phase A rebuilds a handed manager in the daemon");
            Assert.Equal(0, RunspaceHostLauncher.Current!.LiveCount);

            var list = Sessions.LiveUpgradeTests.Result(
                await client.RequestAsync("process.list", new { sessionManagerId = smId }), "process.list");
            Assert.Contains(processId, list.GetRawText());

            Sessions.LiveUpgradeTests.Result(await client.RequestAsync("sm.exec",
                new { sessionManagerId = smId, sessionId = smId, command = "'after-the-upgrade'", bashMode = false }), "sm.exec");
            var complete = await client.WaitForNotificationAsync("sm.complete");
            Assert.Equal(0, complete.GetProperty("params").GetProperty("exitCode").GetInt32());

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
            RunspaceHostLauncher.Configure(null);
        }
    }
}
