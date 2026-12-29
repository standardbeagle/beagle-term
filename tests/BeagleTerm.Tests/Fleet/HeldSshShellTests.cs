using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>The one ssh connection kept to a machine (Fleet/HeldSshShell.cs), against a stand-in ssh client that counts its starts: each is a login.</summary>
public sealed class HeldSshShellTests : IDisposable
{
    /// <summary>On the test's own clock, which only a test that means a deadline to pass moves.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private readonly TestTempDir _dir = TestTempDir.Create("held-ssh");
    private readonly ConcurrentQueue<Process> _clients = new();
    private readonly FakeTimeProvider _time = new();
    private int _logins;

    public void Dispose()
    {
        foreach (var p in _clients) { try { p.Kill(true); } catch (InvalidOperationException) { } }
        _dir.Dispose();
    }

    /// <summary>A shell kept by a client that runs <paramref name="body"/> with <c>sh</c>; by default it is the remote shell itself.</summary>
    private HeldSshShell Shell(string body = "exec sh") => new(() => Login(body), windows: false, _time);

    private Process? Login(string body)
    {
        Interlocked.Increment(ref _logins);
        var p = TmanExec.Start("sh", ["-c", body]);
        if (p is not null) _clients.Enqueue(p);
        return p;
    }

    private static Task<TmanResult?> Ask(HeldSshShell shell, string line, string? script = null) =>
        shell.RunAsync(line, script, Limit, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    /// <summary>Asks for something that never answers, and lets its time run out once <paramref name="underWay"/> says it is waited for.</summary>
    private async Task<TmanResult?> AskInVain(HeldSshShell shell, string line, Func<bool> underWay)
    {
        var asked = Ask(shell, line);
        Assert.True(SpinWait.SpinUntil(() => underWay() || asked.IsCompleted, TestTimeouts.Hang));
        // The deadline starts just after the last thing a test can see of the ask: moved until it has been reached.
        while (!asked.IsCompleted)
        {
            _time.Advance(Limit);
            await Task.WhenAny(asked, Task.Delay(200));
        }
        return await asked;
    }

    [SkippableFact]
    public async Task EveryReadOfAMachine_GoesOverOneLogin()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell("echo 'Welcome to the machine'; exec sh");
        for (var i = 0; i < 20; i++) Assert.Equal((0, $"answer {i}"), await Of(Ask(shell, $"echo answer {i}")));

        Assert.Equal((3, "no newline"), await Of(Ask(shell, "sh -c 'printf \"no newline\"; exit 3'")));
        Assert.Equal((0, ""), await Of(Ask(shell, "true")));
        Assert.Equal((0, "$HOME `x` two\nlines"), await Of(Ask(shell, "sh -s -- two", "printf '%s\\n' '$HOME `x` '\"$1\" lines\n")));
        var missing = await Ask(shell, "no-such-tman queue --json");
        Assert.Equal("no-tman", missing!.Verdict(viaSsh: true));
        Assert.NotEqual("", missing.Stderr);
        Assert.Equal(1_200_000, (await Ask(shell, "sh -c \"yes 0 | head -n 1200000 | tr -d '\\n'\""))!.Stdout.Length);
        Assert.Equal(1, _logins);

        static async Task<(int, string)> Of(Task<TmanResult?> asked) => await asked is { } r ? (r.ExitCode, r.Stdout) : (-1, "(not held)");
    }

    [SkippableFact]
    public async Task ReadsAskedTogether_EachGetTheirOwnAnswer()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell();
        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Ask(shell, $"echo {i}")));
        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"{i}"), answers.Select(a => a!.Stdout));
        Assert.Equal(1, _logins);
    }

    [SkippableFact]
    public async Task AConnectionThatDropped_CostsALogin_NeverAnAnswer()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell();
        Assert.Equal("a", (await Ask(shell, "echo a"))!.Stdout);
        var client = _clients.Single();
        client.Kill(true);
        Assert.Equal("b", (await Ask(shell, "echo b"))!.Stdout);
        Assert.Equal(2, _logins);
    }

    [SkippableFact]
    public async Task ACommandThatHangs_EndsItsConnection_AndTheNextReadIsAnswered()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell();
        Assert.Equal("a", (await Ask(shell, "echo a"))!.Stdout);
        var started = _dir.File("started");
        var hung = await AskInVain(shell, $"sh -c 'echo x > {started}; sleep 3600'", () => File.Exists(started));
        Assert.True(hung!.TimedOut);
        Assert.Equal("b", (await Ask(shell, "echo b"))!.Stdout);
        // The file shows that the command runs, not that its first line was read here: one that seems to say nothing is asked again, once.
        Assert.InRange(_logins, 2, 3);
    }

    /// <summary>Every machine is a slow login when this computer wakes: that must not put them all back on an ssh a read.</summary>
    [SkippableFact]
    public async Task OneSlowLogin_IsOnlyThat_TwoInARow_AreReadTheOtherWayForAWhile()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        var slow = true;
        using var shell = new HeldSshShell(() => Login(slow ? "exec sleep 3600" : "exec sh"), windows: false, _time);
        Assert.True((await AskInVain(shell, "echo a", () => _logins == 1))!.TimedOut);
        slow = false;
        for (var i = 0; i < HeldSshShell.ProvenAfter; i++) Assert.Equal("b", (await Ask(shell, "echo b"))!.Stdout);
        Assert.Equal(2, _logins);

        slow = true;
        _clients.Last().Kill(true);
        Assert.True((await AskInVain(shell, "echo c", () => _logins == 3))!.TimedOut);
        Assert.Null(await AskInVain(shell, "echo c", () => _logins == 4));
        Assert.Null(await Ask(shell, "echo c"));
        Assert.Equal(4, _logins);
        slow = false;
        _time.Advance(HeldSshShell.PlainAfterTimeouts);
        Assert.Equal("d", (await Ask(shell, "echo d"))!.Stdout);
    }

    /// <summary>One slow answer must not hold up another machine's or a person's question for as long as it lasts.</summary>
    [SkippableFact]
    public async Task AReadThatCannotHaveTheConnectionInTime_IsAskedTheOtherWay()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell();
        var started = _dir.File("started");
        var slowRead = shell.RunAsync($"sh -c 'echo x > {started}; sleep 3600'", null, TimeSpan.FromDays(30), CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => File.Exists(started), TestTimeouts.Hang));
        Assert.Null(await AskInVain(shell, "echo a", () => true));
        Assert.False(slowRead.IsCompleted);
        shell.Dispose();
        Assert.Null(await slowRead.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>A login's PATH is as old as the login: tman put in a new directory since is found by the next one.</summary>
    [SkippableFact]
    public async Task AShellThatFindsNoTman_IsGivenUpOnceItIsOld()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell();
        for (var i = 0; i < 3; i++) Assert.Equal("no-tman", (await Ask(shell, "no-such-tman queue --json"))!.Verdict(viaSsh: true));
        Assert.Equal(1, _logins);
        _time.Advance(HeldSshShell.StaleEnvironment);
        await Ask(shell, "no-such-tman queue --json");
        await Ask(shell, "no-such-tman queue --json");
        Assert.Equal(2, _logins);
    }

    [SkippableFact]
    public async Task AMachineSshDoesNotReach_IsUnreachable_AndIsTriedAgain()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell("echo 'ssh: connect to host x: Connection refused' >&2; exit 255");
        for (var i = 1; i <= 2; i++)
        {
            var r = await Ask(shell, "echo a");
            Assert.Equal("unreachable", r!.Verdict(viaSsh: true));
            Assert.Contains("Connection refused", r.Stderr);
            Assert.Equal(i, _logins);
        }
    }

    [SkippableFact]
    public async Task AMachineThatHoldsNoShell_IsReadTheOtherWay_AndTriedAgainAfterAnHour()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        using var shell = Shell("echo 'This key only runs tman.'; exit 1");
        Assert.Null(await Ask(shell, "echo a"));
        Assert.Null(await Ask(shell, "echo a"));
        Assert.Equal(1, _logins);
        _time.Advance(HeldSshShell.PlainFor);
        Assert.Null(await Ask(shell, "echo a"));
        Assert.Equal(2, _logins);
    }

    [SkippableFact]
    public async Task AWindowsShell_AnswersTheSame()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "needs cmd");
        using var shell = new HeldSshShell(() => { _logins++; var p = TmanExec.Start("cmd", ["/q", "/d"]); if (p is not null) _clients.Enqueue(p); return p; }, windows: true, _time);
        for (var i = 0; i < 5; i++) Assert.Equal($"answer {i}", (await Ask(shell, $"echo answer {i}"))!.Stdout.Trim());
        Assert.Equal("no-tman", (await Ask(shell, "no-such-tman queue --json"))!.Verdict(viaSsh: true));
        Assert.Null(await Ask(shell, "sh -s", "echo a"));
        Assert.Equal(1, _logins);
    }

    /// <summary>A machine as the poller sees it. Whatever it starts besides the kept connection is a login, and noted as one.</summary>
    private sealed class Machine(HeldSshShell shell, string noted) : ITmanTransport
    {
        string ITmanTransport.Machine => "runner";
        public bool ViaSsh => true;
        public HeldSshShell? Shell => shell;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("sh", ["-c", $"echo '{string.Join(' ', tmanArgs)}' >> '{noted}'"]);
        public (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs) => ("sh", ["-c", $"echo '{string.Join(' ', shArgs)}' >> '{noted}'"]);
    }

    [SkippableFact]
    public async Task AMachinesPolls_LogInOnce()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        var tman = _dir.File("tman");
        await File.WriteAllTextAsync(tman, $$"""
            #!/bin/sh
            echo "$*" >> "$(dirname "$0")/asked"
            case "$1" in
              queue) echo '{"version":"0.28.8","queues":[]}' ;;
              ls) echo '{"runs":[{"id":"r1","state":"running","command":"dotnet","queue":"default","pid":{{Environment.ProcessId}},"runnerPid":{{Environment.ProcessId}}}],"holds":[]}' ;;
              help) echo "tman $2 --json" ;;
            esac
            """);
        File.SetUnixFileMode(tman, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var noted = _dir.File("other-logins");
        var machine = new Machine(Shell($"PATH='{_dir.Path}':$PATH; export PATH; exec sh"), noted);
        var disks = 0;
        using var poller = new FleetMachinePoller(machine, TimeSpan.FromSeconds(15), _time)
        {
            ReadDisk = async ct => { disks++; await TmanExec.RunScriptAsync(machine, ["-s"], "df -Pk /", Limit, ct); return null; },
        };
        for (var i = 0; i < 10; i++)
        {
            var poll = await poller.PollOnceAsync(CancellationToken.None);
            Assert.True(poll.State == "ok", poll.Error);
            Assert.Null(poll.Error);
            _time.Advance(TimeSpan.FromSeconds(15));
        }
        var asked = await File.ReadAllLinesAsync(_dir.File("asked"));
        Assert.Equal((10, 10), (asked.Count(a => a == "queue --json"), asked.Count(a => a == "ls --json")));
        Assert.Contains(asked, a => a.StartsWith("help ", StringComparison.Ordinal));
        Assert.True(disks > 0);
        Assert.False(File.Exists(noted), "a read started an ssh of its own");
        Assert.Equal(1, _logins);
    }
}
