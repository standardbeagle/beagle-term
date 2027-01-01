using System.Text.Json;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Jobs;

/// <summary>
/// Each way a job can end, brought about with a real job in a real server, on Linux and on Windows: what it declared is in its result and
/// nothing else is left. Only what no test may do to the machine is told in its place: tman's record of a limit, and a full disk.
/// </summary>
[Collection("IntegrationServer")]
public sealed class JobEndingsTests : IAsyncLifetime
{
    private readonly Daemon _server = Daemon.CreateIsolatedForTests();
    private readonly string _cwd = TestTemp.CreateSubdirectory("job-cwd-").FullName;
    private DaemonWireClient _client = null!;
    private string _manager = null!;

    public async Task InitializeAsync()
    {
        _client = await DaemonWireClient.ConnectAsync(_server);
        _manager = await ManagerAsync(_client);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _server.DisposeAsync();
        TempFolder.Delete(_cwd);
    }

    private static async Task<string> ManagerAsync(DaemonWireClient client) =>
        Result(await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "bctl-cli" })).GetProperty("sessionManagerId").GetString()!;

    private static JsonElement Result(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private static string Program => OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";

    /// <summary>Writes one declared file, one that nobody asked for and one outside its folder, says so, then does what the case is about.</summary>
    private static string[] Script(string then) => OperatingSystem.IsWindows()
        // Without quotes: they reach cmd escaped, which it does not read. 'cd' takes a path with spaces as it is, and %CD% is read before the line runs.
        ? ["/d", "/c", $"cd /d %TEMP%& echo wanted>result.txt& echo junk>junk.bin& cd /d %CD%& echo extra>extra.tmp& echo ready& {then}"]
        : ["-c", $"echo wanted > \"$TMPDIR/result.txt\"; echo junk > \"$TMPDIR/junk.bin\"; echo extra > extra.tmp; echo ready; {then}"];

    /// <summary>Goes on until it is ended from outside.</summary>
    private static string Waits => OperatingSystem.IsWindows() ? "ping -n 300 127.0.0.1 >nul" : "exec sleep 300";

    /// <summary>It goes on when the test has looked at it (<see cref="TellAsync"/>), not after some time.</summary>
    private static string WhenTold(string then) => (OperatingSystem.IsWindows() ? "set /p told=& " : "read told; ") + then;

    private async Task TellAsync(JobRecord job) =>
        Result(await _client.RequestAsync("process.input", new { processId = job.ProcessId, data = Convert.ToBase64String("\r"u8.ToArray()) }));

    private async Task<JobRecord> StartAsync(string then)
    {
        var spawned = Result(await _client.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = Program, args = Script(then), cwd = _cwd, cols = 80, rows = 24, jobControl = false,
            launch = "operation", keep = new[] { "result.txt" }, remove = new[] { "extra.tmp" },
        }));
        return _server.JobsForTests.Find(spawned.GetProperty("processId").GetString()!)
            ?? throw new InvalidOperationException("it ended before it could be looked at");
    }

    private static string Op(JobRecord job) => "op-" + job.ProcessId;

    private async Task<JsonElement> JobOfAsync(JobRecord job, DaemonWireClient? client = null)
    {
        JsonElement last = default;
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until; await Task.Delay(50))
        {
            last = await (client ?? _client).RequestAsync("operation.get", new { operationId = Op(job) });
            if (last.TryGetProperty("result", out var op) && op.TryGetProperty("job", out var j)
                && j.ValueKind == JsonValueKind.Object && j.GetProperty("output").GetString() is "settled" or "stuck") return j.Clone();
        }
        throw new TimeoutException($"the handler did not end: {last}");
    }

    private void NothingIsLeft(JobRecord job, Daemon? server = null)
    {
        Assert.False(Path.Exists(job.Folder), "its folder is left");
        Assert.False(Path.Exists(Path.Combine(_cwd, "extra.tmp")), "what it wrote outside its folder is left");
        Assert.Null((server ?? _server).LifetimesForTests.Store.Get(Thing.Folder(job.Folder)));
    }

    private async Task IsKeptAsync(JobRecord job, string ending, DaemonWireClient? client = null, Daemon? server = null)
    {
        var said = await JobOfAsync(job, client);
        Assert.Equal((ending, "settled"), (said.GetProperty("ending").GetString(), said.GetProperty("output").GetString()));
        var kept = said.GetProperty("kept");
        var names = kept.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.Contains("tmp/result.txt", names);
        Assert.Empty(names.Except(["tmp/result.txt", "screen.txt"]));
        Assert.Equal("wanted", File.ReadAllText(Path.Combine(kept.GetProperty("directory").GetString()!, "tmp", "result.txt")).Trim());
        NothingIsLeft(job, server);
    }

    private Task UntilItWroteAsync(JobRecord job) => UntilAsync(() => File.Exists(Path.Combine(_cwd, "extra.tmp")) && File.Exists(Path.Combine(job.Folder, "junk.bin")));

    private static async Task UntilAsync(Func<bool> reached)
    {
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; !reached(); await Task.Delay(25))
            if (DateTime.UtcNow > until) throw new TimeoutException();
    }

    [Theory]
    [InlineData("passed", "exit 0", "exit 0")]
    [InlineData("failed", "exit 3", "exit 3")]
    [InlineData("crashed", "exit 139", "exit -1073741819")] // the code of a crash, without the dump that a real one leaves on the machine
    public async Task ItEndsByItself(string ending, string onUnix, string onWindows)
    {
        var job = await StartAsync(WhenTold(OperatingSystem.IsWindows() ? onWindows : onUnix));
        await TellAsync(job);
        await IsKeptAsync(job, ending);
    }

    [SkippableFact]
    public async Task SomebodyKillsIt()
    {
        Skip.If(OperatingSystem.IsWindows(), "a killed program there ends with a code like any other");
        var job = await StartAsync(WhenTold("kill -KILL $$"));
        await TellAsync(job);
        await IsKeptAsync(job, "killed");
    }

    /// <summary>tman says why it ended the run: nothing else knows.</summary>
    [Theory]
    [InlineData("timed-out", "limit-max-time")]
    [InlineData("out-of-memory", "limit-mem")]
    [InlineData("killed", "limit-culled")]
    public async Task ALimitEndsIt(string ending, string cause)
    {
        var job = await StartAsync(WhenTold("exit 1"));
        _server.JobsForTests.TakeOver(job with { TmanRun = "run-1" });
        _server.JobsForTests.TmanOutcome = (label, _) => Task.FromResult<RunOutcome?>(label == "run-1" ? new RunOutcome(RunOutcome.InfraFailed, cause) : null);
        await TellAsync(job);
        await IsKeptAsync(job, ending);
    }

    [Fact]
    public async Task TheDiskIsFull()
    {
        _server.JobsForTests.FreeBytes = static _ => 0;
        var job = await StartAsync(WhenTold("exit 1"));
        await TellAsync(job);
        await IsKeptAsync(job, "disk-full");
    }

    [Fact]
    public async Task SomebodyCancelsIt()
    {
        var job = await StartAsync(Waits);
        await UntilItWroteAsync(job);
        Result(await _client.RequestAsync("operation.cancel", new { operationId = Op(job) }));
        await UntilAsync(() => _server.JobsForTests.Find(job.ProcessId) is null);
        NothingIsLeft(job);
    }

    /// <summary>It runs again under another id: what this run wrote is gone before that one starts.</summary>
    [Fact]
    public async Task ItIsTakenBack()
    {
        var job = await StartAsync(OperatingSystem.IsWindows() ? "exit 0" : "sleep 1");
        await UntilItWroteAsync(job);
        await _server.JobsForTests.TakenBackAsync(job.ProcessId).WaitAsync(TestTimeouts.Hang * 2);
        Assert.Null(_server.JobsForTests.Find(job.ProcessId));
        NothingIsLeft(job);
    }

    [Fact]
    public async Task ItsProgramIsNotThere()
    {
        var before = Jobs().Length;
        var reply = await _client.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = Path.Combine(_cwd, "no-such-program"), args = Array.Empty<string>(), cwd = _cwd, cols = 80, rows = 24,
            jobControl = false, launch = "operation",
        });
        if (reply.TryGetProperty("error", out _))
        {
            Assert.Equal(before, Jobs().Length); // the caller has its answer, and there is no job
            return;
        }
        var job = _server.JobsForTests.Find(reply.GetProperty("result").GetProperty("processId").GetString()!)!;
        Assert.NotEqual("passed", (await JobOfAsync(job)).GetProperty("ending").GetString());
        NothingIsLeft(job);
    }

    private string[] Jobs() => Directory.Exists(JobsFolder) ? Directory.GetDirectories(JobsFolder) : [];
    private string JobsFolder => Path.Combine(_server.IsolatedStateRootForTests!, BeagleTermPaths.JobsFolderName);

    /// <summary>
    /// The server goes while it runs, and nobody sees how it ends: the next one finds it on record, keeps what it declared and answers for it.
    /// The same for a handler that had begun.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItsServerGoes(bool handlerBegun)
    {
        _server.KeepStateRootOnDisposeForTests = true;
        var root = _server.IsolatedStateRootForTests!;
        if (handlerBegun) _server.JobsForTests.BeforeTry = static _ => throw new JobOutputException("held");
        var job = await StartAsync(handlerBegun ? "exit 3" : Waits);
        await UntilItWroteAsync(job);
        var store = new JobStore(JobsFolder);
        if (handlerBegun) await UntilAsync(() => store.Read(job.ProcessId) is { Tries: >= 1 });
        var left = store.Read(job.ProcessId)!;
        await _server.DisposeAsync();

        // Of a server that is gone: this process is both of them.
        store.Write(left with { By = new ProcessIdentity(int.MaxValue, 1) });
        var next = Daemon.CreateSuccessorForTests(_server);
        next.AdoptsFromDonor = false; // it takes nothing over from a live one, so it need not wait for that
        next.JobsForTests.Hurry = true;
        try
        {
            await next.StartLocalAsync();
            await using var client = await DaemonWireClient.ConnectAsync(next);
            await IsKeptAsync(job, handlerBegun ? "failed" : "lost", client, next);

            var unrepaired = Result(await client.RequestAsync("operation.list", new { unrepaired = true }));
            Assert.True(unrepaired.GetProperty("unrepaired").GetBoolean());
            Assert.Equal(Op(job), Assert.Single(unrepaired.GetProperty("operations").EnumerateArray()).GetProperty("operationId").GetString());
            Result(await client.RequestAsync("operation.repaired", new { operationId = Op(job) }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(JobsFolder));
        }
        finally
        {
            await next.DisposeAsync();
            TempFolder.Delete(root);
        }
    }

    [Fact]
    public async Task AHandlerThatFails_IsTold_AndWhatIsLeftGoesWhenItIsRepaired()
    {
        _server.JobsForTests.Hurry = true;
        _server.JobsForTests.BeforeTry = static _ => throw new JobOutputException("a program still uses it");
        var job = await StartAsync("exit 3");
        var said = await JobOfAsync(job);
        Assert.Equal(("failed", "stuck", "a program still uses it"), (said.GetProperty("ending").GetString(), said.GetProperty("output").GetString(), said.GetProperty("problem").GetString()));
        Result(await _client.RequestAsync("operation.repaired", new { operationId = Op(job) }));
        NothingIsLeft(job);
    }

    [Fact]
    public async Task OneThatStillRuns_IsNotRepaired_AndADeclarationThatReachesTooFarStartsNothing()
    {
        var job = await StartAsync(Waits);
        var early = await _client.RequestAsync("operation.repaired", new { operationId = Op(job) });
        Assert.Equal("not-ended", early.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        var refused = await _client.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = Program, args = Script("exit 0"), cwd = _cwd, cols = 80, rows = 24, launch = "operation", remove = new[] { ".." },
        });
        Assert.Equal("bad-output", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Result(await _client.RequestAsync("operation.cancel", new { operationId = Op(job) }));
        await UntilAsync(() => _server.JobsForTests.Find(job.ProcessId) is null);
    }

    /// <summary>A client can name any run as the one it goes on from.</summary>
    [Fact]
    public async Task OneThatStillRuns_IsNotClearedForAnotherThatNamesIt()
    {
        var job = await StartAsync(Waits);
        await UntilItWroteAsync(job);
        Result(await _client.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = Program, args = Script("exit 0"), cwd = _cwd, cols = 80, rows = 24, launch = "operation", continueOf = job.ProcessId,
        }));
        Assert.Equal(JobPhase.Running, _server.JobsForTests.Find(job.ProcessId)!.Phase);
        Assert.True(Directory.Exists(job.Folder));
        Result(await _client.RequestAsync("operation.cancel", new { operationId = Op(job) }));
        await UntilAsync(() => _server.JobsForTests.Find(job.ProcessId) is null);
    }

    /// <summary>Until the next run really starts, the output of the one that was cut off is all there is.</summary>
    [Fact]
    public async Task ARunThatWasCutOff_KeepsItsOutput_UntilTheNextOneStarts()
    {
        const string before = "p-cut";
        var path = Path.Combine(_server.IsolatedStateRootForTests!, ShutdownLedger.FileName);
        var script = Script("exit 0");
        new ShutdownLedger(path, "old").Record(ShutdownPlanner.ActionStop, [new LedgerTerminal(before, "working", null, "make")
        {
            Relaunch = OperationRelaunch.SpecOf(JsonSerializer.SerializeToElement(new { command = Program, args = script, launch = "operation" })),
            StartedAs = BeagleTerm.SessionServer.TileStarts.DigestOf(Program, script), // whoever starts the very same command may go on as it
        }]);
        _server.ProcessHandlerForTests.Ledger = new ShutdownLedger(path, "new");
        var cut = _server.JobsForTests.Open(before, "make", _cwd, new JobDeclaration(["result.txt"], []));
        Task<JsonElement> AgainAsync(string remove) => _client.RequestAsync("process.spawn", new
        {
            sessionManagerId = _manager, command = Program, args = script, cwd = _cwd, cols = 80, rows = 24, launch = "operation", continueOf = before, remove = new[] { remove },
        });

        Assert.Equal("bad-output", (await AgainAsync("..")).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal((JobPhase.Running, true), (_server.JobsForTests.Find(before)!.Phase, Directory.Exists(cut.Folder)));

        Result(await AgainAsync("extra.tmp"));
        Assert.Null(_server.JobsForTests.Find(before));
        Assert.False(Path.Exists(cut.Folder));
    }

    /// <summary>After an upgrade the host is looked at some time later: a job may run there that no server holds.</summary>
    [Fact]
    public async Task WhileTheHostIsStillToBeLookedAt_NoJobCountsAsGone()
    {
        _server.KeepStateRootOnDisposeForTests = true;
        var root = _server.IsolatedStateRootForTests!;
        var job = _server.JobsForTests.Open("p-there", "make", _cwd, JobDeclaration.None);
        var store = new JobStore(JobsFolder);
        await _server.DisposeAsync();
        store.Write(job with { By = new ProcessIdentity(int.MaxValue, 1) });
        var next = Daemon.CreateSuccessorForTests(_server);
        (next.AdoptsFromDonor, next.CrashRecovery, next.RemoteHolders, next.HostScanDelay) = (false, true, static () => [], TimeSpan.FromHours(1));
        try
        {
            await next.StartLocalAsync();
            next.RecoverJobs();
            Assert.Equal(JobPhase.Running, next.JobsForTests.Find(job.ProcessId)!.Phase);
            Assert.True(Directory.Exists(job.Folder));
        }
        finally
        {
            await next.DisposeAsync();
            TempFolder.Delete(job.Folder);
            TempFolder.Delete(root);
        }
    }
}
