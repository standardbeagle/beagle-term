using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// <see cref="RestartRecord"/>: what ran on a server that went without a word (a power cut, a forced restart, a crash), told
/// by the next one as facts. Drives the two files of <c>tests/Statewalk/models/checked/restart-record.kdl</c>.
/// </summary>
public sealed class RestartRecordTests : IDisposable
{
    private static readonly BootIdentity Monday = new("boot-1", null, DateTimeOffset.UnixEpoch);
    private static readonly BootIdentity Tuesday = new("boot-2", null, DateTimeOffset.UnixEpoch.AddDays(1));

    private readonly TestTempDir _temp = TestTempDir.Create("restart-record");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 5, 3, 12, 0, TimeSpan.Zero));
    private readonly HashSet<string> _live = [];
    private readonly HashSet<string> _unreached = [];
    private string PathOf => _temp.File(RestartRecord.FileName);
    private string LedgerPath => _temp.File(ShutdownLedger.FileName);

    public void Dispose() => _temp.Dispose();

    private RestartRecord Server(string instance, BootIdentity? boot = null, ShutdownLedger? ledger = null) =>
        new(PathOf, id => ledger?.Peek(id) is { ComputerRestarted: false }, _live.Contains, _unreached.Contains, instance, boot ?? Monday, _time);

    private static RestartEntry Shell(string? folder = "/work/api", string? startedIn = "/work") =>
        new() { Started = RestartCommandLine.Of(["bash"]), Shell = true, Folder = folder, StartedIn = startedIn };

    private static Dictionary<string, RestartEntry> Running(params string[] ids) => ids.ToDictionary(id => id, _ => Shell());

    [Fact]
    public void ARestartOfTheMachine_IsToldWithItsTime_AndTheFolderTheUserWasIn()
    {
        Server("old").Write(Running("p-1"));

        var lost = Server("new", Tuesday).Peek("p-1");

        Assert.NotNull(lost);
        Assert.Equal(LossCauses.Machine, lost!.Cause);
        Assert.Equal(Tuesday.At, lost.RestartedAt);
        Assert.Equal("/work/api", lost.Entry.Folder);
        Assert.Null(Server("new", Tuesday).Peek("p-2"));
    }

    [Theory]
    [InlineData("b1", "s1", "b2", "s1", LossCauses.Machine)]
    [InlineData("b1", null, "b1", null, LossCauses.Server)]
    [InlineData("b1", "s1", "b1", "s1", LossCauses.Server)]
    // Signed out, or shut down with Fast Startup, which keeps the boot count: it could be either.
    [InlineData("b1", "s1", "b1", "s2", LossCauses.Unknown)]
    [InlineData(null, "s1", "b1", "s1", LossCauses.Unknown)]
    [InlineData("b1", "s1", null, "s1", LossCauses.Unknown)]
    public void TheCause_IsOnlyWhatCanBeProved(string? boot, string? session, string? bootNow, string? sessionNow, string cause) =>
        Assert.Equal(cause, BootIdentity.CauseOf(new(boot, session, null), new(bootNow, sessionNow, null)));

    [Fact]
    public void NothingRecordedAboutTheComputer_IsUnknown() => Assert.Equal(LossCauses.Unknown, BootIdentity.CauseOf(null, Monday));

    [SkippableFact]
    public void ThisComputer_NamesItsStart()
    {
        Skip.IfNot(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS());
        var now = BootIdentity.Current;
        Assert.False(string.IsNullOrEmpty(now.Boot));
        Assert.Equal(OperatingSystem.IsWindows(), now.Session is not null);
        Assert.NotNull(now.At);
        Assert.InRange(now.At!.Value, DateTimeOffset.UnixEpoch.AddYears(30), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(LossCauses.Server, BootIdentity.CauseOf(now, now));
    }

    [Fact]
    public void AServer_NeverTellsOfItsOwnWork_NorOfWhatRuns_NorOfWhatMayStillRun()
    {
        var old = Server("old");
        old.Write(Running("p-1", "p-2", "p-3"));
        Assert.Null(old.Peek("p-1"));

        _live.Add("p-1");
        _unreached.Add("p-2");
        var next = Server("new", Tuesday);
        Assert.Null(next.Peek("p-1"));
        Assert.Null(next.Peek("p-2"));
        Assert.NotNull(next.Peek("p-3"));

        // Not reached is not lost: the record stays until it is.
        next.Write(Running("p-1"));
        _unreached.Clear();
        Assert.NotNull(next.Peek("p-2"));
    }

    [Fact]
    public void TheLedgersWordComesFirst()
    {
        Server("old").Write(Running("p-1", "p-2"));
        new ShutdownLedger(LedgerPath, "old").Record(ShutdownPlanner.ActionReplace, [new("p-1", ActivityClassifier.Working, null, "make")]);

        var next = Server("new", Tuesday, new ShutdownLedger(LedgerPath, "new"));

        Assert.Null(next.Peek("p-1"));
        Assert.NotNull(next.Peek("p-2"));
    }

    /// <summary>A power cut between the two writes must leave one of them leading to the lines the lost terminal showed.</summary>
    [Fact]
    public void ARestart_IsInTheRecord_BeforeTheLedgerLetsGoOfTheTerminal()
    {
        Server("old").Write(Running("p-1"));
        new ShutdownLedger(LedgerPath, "old").Record(ShutdownPlanner.ActionReplace, [new("p-1", ActivityClassifier.Working, null, "make")]);
        var ledger = new ShutdownLedger(LedgerPath, "new");
        var ledgerNamesIt = new List<bool>();
        // The record asks for the time as it is about to write.
        var clock = new ClockThatTells(_time, () => ledgerNamesIt.Add(new ShutdownLedger(LedgerPath, "starts-now").Peek("p-1") is not null));
        using var handler = new HandlerUnderTest(ledger, new RestartRecord(PathOf, _ => false, _ => false, instanceId: "new", boot: Tuesday, time: clock));

        Assert.NotNull(handler.Processes.TakeContinuation("p-1", heldBy: "p-2"));

        Assert.NotEmpty(ledgerNamesIt);
        Assert.DoesNotContain(false, ledgerNamesIt);
        Assert.Null(ledger.Peek("p-1"));
        Assert.Contains("p-2", File.ReadAllText(PathOf));
    }

    private sealed class ClockThatTells(TimeProvider time, Action asked) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() { asked(); return time.GetUtcNow(); }
    }

    [Fact]
    public void ARestart_TakesTheTerminalOutOfBoth_SoItIsNeverStartedTwice()
    {
        Server("old").Write(Running("p-1", "p-2"));
        new ShutdownLedger(LedgerPath, "old").Record(ShutdownPlanner.ActionReplace, [new("p-1", ActivityClassifier.Working, null, "make")]);
        var ledger = new ShutdownLedger(LedgerPath, "new");
        using var handler = new HandlerUnderTest(ledger, Server("new", Tuesday, ledger));

        Assert.NotNull(handler.Processes.TakeContinuation("p-1"));
        Assert.Null(handler.Processes.TakeContinuation("p-2"));

        Assert.Null(ledger.Peek("p-1"));
        var third = Server("third", Tuesday);
        Assert.Null(third.Peek("p-1"));
        Assert.Null(third.Peek("p-2"));
        Assert.False(File.Exists(PathOf));
    }

    [Fact]
    public void WhatTheUserClosed_LeavesNoTrace_EvenWhenAPassHadAlreadyReadIt()
    {
        _live.Add("p-1");
        var server = Server("old");
        server.Write(Running("p-1", "p-2"));

        server.Forget("p-1");
        // The pass that was reading while the user closed it.
        server.Write(Running("p-1", "p-2"));

        Assert.DoesNotContain("p-1", File.ReadAllText(PathOf));
        Assert.Contains("p-2", File.ReadAllText(PathOf));
    }

    [Fact]
    public void ALostTerminalTheUserDismisses_IsNotRecordedAnyMore()
    {
        Server("old").Write(Running("p-1", "p-2"));
        var next = Server("new", Tuesday);

        Assert.Equal(["p-1"], next.ForgetLost("p-1"));

        Assert.Null(next.Peek("p-1"));
        Assert.DoesNotContain("p-1", File.ReadAllText(PathOf), StringComparison.Ordinal);
        Assert.NotNull(Server("later", Tuesday).Peek("p-2"));
        Assert.Empty(next.ForgetLost("p-1"));
    }

    [Fact]
    public void Dismissing_TouchesNothingThatIsNotLost()
    {
        var next = Server("new", Tuesday);
        next.Write(Running("p-ended"));
        // It ended a moment ago: the computer may be on its way down.
        next.Write(Running());
        Assert.Empty(next.ForgetLost("p-ended"));
        Assert.Contains("p-ended", File.ReadAllText(PathOf), StringComparison.Ordinal);

        Server("old").Write(Running("p-runs", "p-may-run"));
        _live.Add("p-runs");
        _unreached.Add("p-may-run");
        Assert.Empty(next.ForgetLost("p-runs"));
        Assert.Empty(next.ForgetLost("p-may-run"));
        Assert.Contains("p-may-run", File.ReadAllText(PathOf), StringComparison.Ordinal);
    }

    [Fact]
    public void ADismissalWhileAnotherServerHoldsTheFile_IsMadeGoodByTheNextPass()
    {
        Server("old").Write(Running("p-1"));
        var next = Server("new", Tuesday);
        using (new FileStream(PathOf + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty(next.ForgetLost("p-1"));
        Assert.Null(next.Peek("p-1"));

        next.Write(Running());

        Assert.Null(Server("later", Tuesday).Peek("p-1"));
    }

    [Fact]
    public void ATerminalClosedOnItsWayOut_IsNotBroughtBackByThePassThatSawItRunning()
    {
        var server = Server("old");
        server.Write(Running("p-1", "p-2"));
        // It does not run any more when its exit says that the user closed it.
        server.Forget("p-1");
        server.Write(Running("p-1", "p-2"));
        Assert.DoesNotContain("p-1", File.ReadAllText(PathOf));
    }

    [Fact]
    public void TwoServersOnOneFolder_KeepEachOthersWork()
    {
        var a = Server("a");
        var b = Server("b");
        a.Write(Running("a-1"));
        b.Write(Running("b-1"));
        a.Write(Running("a-1", "a-2"));
        b.Forget("a-1");

        var next = Server("next", Tuesday);
        Assert.NotNull(next.Peek("a-2"));
        Assert.NotNull(next.Peek("b-1"));
        Assert.Null(next.Peek("a-1"));
    }

    [Fact]
    public async Task TwoServersWritingAtOnce_LoseNothing()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(s => Task.Run(() =>
        {
            var server = Server($"s-{s}");
            for (var i = 1; i <= 10; i++) server.Write(Running([.. Enumerable.Range(0, i).Select(n => $"s-{s}-{n}")]));
        }))).WaitAsync(TestTimeouts.Hang);

        var next = Server("next", Tuesday);
        Assert.All(Enumerable.Range(0, 4), s => Assert.NotNull(next.Peek($"s-{s}-9")));
    }

    [Fact]
    public void TheWorkOfAServerThatStillRuns_IsNotLost()
    {
        // This test's own process stands for the other server.
        new RestartRecord(PathOf, _ => false, _ => false, instanceId: "beside", boot: Monday, time: _time, pid: Environment.ProcessId).Write(Running("p-1"));

        Assert.Null(Server("new").Peek("p-1"));
        // After a restart of the computer the number says nothing any more.
        Assert.NotNull(Server("new", Tuesday).Peek("p-1"));
        // Long idle, and still not dropped.
        _time.Advance(RestartRecord.Ttl + TimeSpan.FromDays(1));
        Server("new").Write(Running("p-2"));
        Assert.Contains("p-1", File.ReadAllText(PathOf));
    }

    [Fact]
    public void AnIdleServersPart_DoesNotExpireWhileItWrites()
    {
        var server = Server("old");
        for (var day = 0; day < 40; day++)
        {
            server.Write(Running("p-1"));
            _time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        }
        Assert.NotNull(Server("new", Tuesday).Peek("p-1"));
    }

    [Fact]
    public void AShellTheComputerEndedOnItsWayDown_IsStillALoss_ButOneThatEndedByItselfIsNot()
    {
        var old = Server("old");
        old.Write(Running("p-1", "p-2"));
        old.Write(Running("p-2"));

        Assert.NotNull(Server("new", Tuesday).Peek("p-1"));
        Assert.Null(Server("new", Monday).Peek("p-1"));

        _time.Advance(RestartRecord.EndedGrace + TimeSpan.FromSeconds(1));
        old.Write(Running("p-2"));
        Assert.Null(Server("new", Tuesday).Peek("p-1"));
        Assert.NotNull(Server("new", Tuesday).Peek("p-2"));
    }

    [Fact]
    public void NothingChanged_NothingWritten()
    {
        var server = Server("old");
        server.Write(Running("p-1"));
        var before = File.ReadAllText(PathOf);
        _time.Advance(TimeSpan.FromMinutes(5));
        server.Write(Running("p-1"));
        Assert.Equal(before, File.ReadAllText(PathOf));
    }

    [Fact]
    public void TheFile_IsBounded_InWorkServersAndTime()
    {
        for (var i = 0; i < RestartRecord.MaxServers + 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            Server($"s-{i}").Write(Running($"p-{i}"));
        }
        var last = Server("last", Tuesday);
        _time.Advance(TimeSpan.FromMinutes(1));
        last.Write(Enumerable.Range(0, RestartRecord.MaxEntries + 50).ToDictionary(i => $"q-{i}", _ => Shell()));

        Assert.Null(last.Peek("p-0"));
        Assert.NotNull(last.Peek($"p-{RestartRecord.MaxServers + 2}"));
        var after = Server("after", Tuesday);
        Assert.Equal(RestartRecord.MaxEntries, Enumerable.Range(0, RestartRecord.MaxEntries + 50).Count(i => after.Peek($"q-{i}") is not null));

        _time.Advance(RestartRecord.Ttl + TimeSpan.FromMinutes(1));
        Assert.Null(after.Peek("q-0"));
        after.Write(Running());
        Assert.False(File.Exists(PathOf));
    }

    [Fact]
    public void ADamagedFile_IsSetAside_AndTheRecordGoesOn()
    {
        File.WriteAllText(PathOf, "{ not the rest of it");
        var server = Server("new");
        Assert.Null(server.Peek("p-1"));
        server.Write(Running("p-1"));

        Assert.Equal("{ not the rest of it", File.ReadAllText(PathOf + ".damaged"));
        Assert.NotNull(Server("next", Tuesday).Peek("p-1"));
        Assert.False(File.Exists(PathOf + ".tmp"));
    }

    [SkippableFact]
    public void TheFile_IsTheOwnersAlone()
    {
        Skip.If(OperatingSystem.IsWindows(), "file modes; OwnerOnlyFile's own tests cover the Windows access list");
        Server("old").Write(Running("p-1"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(PathOf));
    }

    [Fact]
    public void AFolderTheUserChose_IsNotOverruled()
    {
        var lost = new LostWork(Shell(), LossCauses.Machine, null);
        Assert.Equal("/work/api", lost.FolderInsteadOf(null));
        Assert.Equal("/work/api", lost.FolderInsteadOf("/work/"));
        Assert.Null(lost.FolderInsteadOf("/elsewhere"));
        // Told the folder already, so the one the window names is meant, the first one too.
        Assert.Null((lost with { EndedEverything = true }).FolderInsteadOf("/work"));
    }

    [Theory]
    [InlineData(true, "bash")]
    [InlineData(true, "/bin/zsh", "-l")]
    [InlineData(true, @"C:\Windows\System32\cmd.exe", "/d")]
    [InlineData(true, "pwsh.exe", "-NoLogo", "-ExecutionPolicy", "Bypass")]
    [InlineData(true, "wsl.exe", "-d", "Ubuntu", "--cd", "~")]
    [InlineData(false, "bash", "-c", "make deploy")]
    [InlineData(false, "bash", "deploy.sh")]
    [InlineData(false, "bash", "--rcfile", "x")]
    [InlineData(false, "pwsh", "-NoLogo", "-Command", "Remove-Item x")]
    [InlineData(false, "pwsh", "-File", "x.ps1")]
    [InlineData(false, "pwsh", "-ExecutionPolicy")]
    [InlineData(false, "cmd", "/c", "del x")]
    [InlineData(false, "cmd", "/k", "del x")]
    [InlineData(false, "wsl.exe", "-d", "Ubuntu", "--", "make")]
    [InlineData(false, "npm", "test")]
    [InlineData(false, "")]
    public void OnlyWhatOpensAShellAndNothingElse_IsAShell(bool shell, string command, params string[] args) =>
        Assert.Equal(shell, PlainShell.Is(command, args));

    [Theory]
    [InlineData("npm", "npm run dev", "npm", "run", "dev")]
    [InlineData("npm", "npm run dev", "/usr/bin/node", "/usr/lib/node_modules/npm/bin/npm-cli.js", "run", "dev")]
    [InlineData("npm", "npm run dev", "npm run dev")]
    [InlineData("node", "node server.js --port 80", "node", "server.js", "--port", "80")]
    [InlineData("vim", "vim -u NONE src/a.cs", "vim", "-u", "NONE", "src/a.cs")]
    [InlineData("dotnet", "dotnet build -c Release -p:Platform=x64", "dotnet", "build", "-c", "Release", "-p:Platform=x64")]
    [InlineData("dotnet", "dotnet run --project src/App", "dotnet", "run", "--project", "src/App")]
    [InlineData("npx", "npx vite -p 5173", "npx", "vite", "-p", "5173")]
    [InlineData("python", "python manage.py runserver 0.0.0.0:8000", "python", "manage.py", "runserver", "0.0.0.0:8000")]
    [InlineData("claude", "claude --resume 0f5a0a0a-1111-4222-8333-abcdefabcdef", "claude", "--resume", "0f5a0a0a-1111-4222-8333-abcdefabcdef")]
    [InlineData("ssh", "ssh", "ssh")]
    public void ACommand_IsKeptAsTyped(string program, string line, params string[] argv)
    {
        var kept = RestartCommandLine.Of(argv);
        Assert.Equal(program, kept!.Program);
        Assert.Equal(line, string.Join(' ', kept.Argv!));
    }

    [Theory]
    [InlineData("deploy", "--password", "x")]
    [InlineData("deploy", "--db-password=x")]
    [InlineData("deploy", "/token:x")]
    [InlineData("env", "API_KEY=x", "make")]
    [InlineData("curl", "-u", "me:x", "https://example.test/")]
    [InlineData("curl", "-ume:x", "https://example.test/")]
    [InlineData("curl", "-H", "Authorization: Basic eDp5")]
    [InlineData("psql", "postgres://me:hunter2hunter2@db.example.test/app")]
    [InlineData("mysql", "-px")]
    [InlineData("redis-cli", "-a", "x")]
    // Tools that sign in or reach another computer: withheld as a class, whatever the option is called.
    [InlineData("sqlcmd", "-S", "srv", "-U", "sa", "-P", "Secret1")]
    [InlineData("docker", "login", "-u", "me", "-p", "secret")]
    [InlineData("plink", "-pw", "secret", "host")]
    [InlineData("net", "use", @"\\srv\share", "secret")]
    [InlineData("curl", "-H", "Cookie: sid=short")]
    [InlineData("curl", "-u", "someone", "https://example.test/")]
    [InlineData("ssh", "me@host")]
    [InlineData("sshpass", "-psecret", "ssh", "host")]
    [InlineData("runas", "/user:me", "cmd")]
    [InlineData("aws", "configure", "set", "x", "y")]
    // Nobody knows these programs, or what is passed on to one.
    [InlineData("deploy", "hunter2")]
    [InlineData("deploy", "-p", "1234")]
    [InlineData("deploy", "--pin", "1234")]
    [InlineData("python", "deploy.py", "hunter2")]
    [InlineData("node", "deploy.js", "--user", "me")]
    [InlineData("dotnet", "run", "--", "hunter2")]
    [InlineData("go", "run", ".", "hunter2")]
    [InlineData("npx", "some-tool", "hunter2")]
    [InlineData("npm", "config", "set", "x", "y")]
    [InlineData("npm", "run", "deploy", "hunter2")]
    [InlineData("yarn", "deploy", "hunter2")]
    [InlineData("dotnet", "run", "--project", "src/App", "hunter2")]
    [InlineData("dotnet", "build", "-p:Db=hunter2")]
    [InlineData("npm", "run", "deploy", "-p", "hunter2")]
    [InlineData("vite", "-phunter2")]
    [InlineData("make", "DB=hunter2")]
    [InlineData("gradle", "build", "-Pdb=hunter2")]
    [InlineData("dotnet", "user-secrets", "set", "x", "y")]
    [InlineData("vim", "https://me:x@example.test/")]
    [InlineData("bash", "-c", "echo hunter2")]
    public void ACommandThatMayCarryASecret_KeepsItsNameOnly(params string[] argv)
    {
        var kept = RestartCommandLine.Of(argv);
        Assert.NotNull(kept);
        Assert.Null(kept!.Argv);
        Assert.Equal(argv[0], kept.Program);
    }

    [Fact]
    public void TheDescriptionOfATerminal_LeavesItsTokensAndItsUnsentLineBehind()
    {
        var handed = new HandedProcess
        {
            Id = "p-1", SessionManagerId = "sm-1", Pid = 1, MasterFd = -1, Command = "bash", Args = ["-l"], LaunchCwd = "/work", Token = "token-value", QuestionToken = "question-value",
        };
        var server = Server("old");
        server.Write(new Dictionary<string, RestartEntry>
        {
            ["p-1"] = RestartEntry.Of(handed, "/work/api", "Server", new(["npm", "run", "dev"], Partial: false), null),
            ["p-2"] = RestartEntry.Of(handed, "/work/api", null, new(["cat", "log"], Partial: true), null),
            ["p-3"] = RestartEntry.Of(handed, "/work/api", null, new(["zsh"], Partial: false), null),
        });

        var text = File.ReadAllText(PathOf);
        Assert.DoesNotContain("token-value", text);
        Assert.DoesNotContain("question-value", text);
        var next = Server("new", Tuesday);
        var entry = next.Peek("p-1")!.Entry;
        Assert.True(entry.Shell);
        Assert.Equal("Server", entry.Name);
        Assert.Equal(["npm", "run", "dev"], entry.Running!.Argv!);
        // One part of a pipeline is named, never offered; a shell in a shell is no program.
        Assert.Equal("cat", next.Peek("p-2")!.Entry.Running!.Program);
        Assert.Null(next.Peek("p-2")!.Entry.Running!.Argv);
        Assert.Null(next.Peek("p-3")!.Entry.Running);
    }

    [SkippableFact]
    public async Task AProcess_TellsItsOwnCommandLine()
    {
        Skip.If(OperatingSystem.IsMacOS(), "macOS has no reader for it");
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping.exe") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-n", "30", "127.0.0.1" } }
            : new ProcessStartInfo("/bin/sleep") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "30" } };
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        using var child = Process.Start(info)!;
        try
        {
            // The child shows its parent's command line until it has exec'd.
            var sw = Stopwatch.StartNew();
            IReadOnlyList<string>? argv;
            while ((argv = ProcessCwd.Platform.ArgvOf(child.Id)) is null || !argv.Skip(1).SequenceEqual(info.ArgumentList))
            {
                if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"read: {string.Join(' ', argv ?? [])}");
                await Task.Delay(20);
            }
        }
        finally
        {
            child.Kill();
            await child.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        }
        Assert.Null(ProcessCwd.Platform.ArgvOf(-1));
    }

    /// <summary>A process handler with nothing running, for the one call that takes from both files.</summary>
    private sealed class HandlerUnderTest : IDisposable
    {
        private readonly BeagleTerm.SessionServer.SessionServer _server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();

        public HandlerUnderTest(ShutdownLedger ledger, RestartRecord record)
        {
            Processes.Ledger = ledger;
            Processes.RestartRecord = record;
        }

        public ProcessRpcHandler Processes => _server.ProcessHandlerForTests;

        public void Dispose() => _server.DisposeAsync().AsTask().Wait(TestTimeouts.Hang);
    }
}
