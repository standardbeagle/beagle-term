using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Fleet;

/// <summary>The one ssh connection kept to a machine (Fleet/HeldSshShell.cs), against a stand-in ssh client that counts its starts: each is a login.</summary>
public sealed class HeldSshShellTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-held-ssh").FullName;
    private readonly ConcurrentQueue<Process> _clients = new();
    private readonly FakeTimeProvider _time = new();
    private int _logins;

    public void Dispose()
    {
        foreach (var p in _clients) { try { p.Kill(true); } catch (InvalidOperationException) { } }
        Directory.Delete(_dir, true);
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

    private static Task<TmanResult?> Ask(HeldSshShell shell, string line, string? script = null, TimeSpan? timeout = null) =>
        shell.RunAsync(line, script, timeout ?? Long, CancellationToken.None);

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
        var hung = await Ask(shell, "sleep 300", timeout: TimeSpan.FromSeconds(3));
        Assert.True(hung!.TimedOut);
        Assert.Equal("b", (await Ask(shell, "echo b"))!.Stdout);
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

    /// <summary>A machine as the poller sees it. Everything it starts besides the kept connection is a login too.</summary>
    private sealed class Machine(HeldSshShell shell, Action login) : ITmanTransport
    {
        string ITmanTransport.Machine => "runner";
        public bool ViaSsh => true;
        public HeldSshShell? Shell => shell;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("bt-no-such-ssh", tmanArgs);
        public (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs) { login(); return ("bt-no-such-ssh", shArgs); }
    }

    [SkippableFact]
    public async Task AMachinesPolls_LogInOnce()
    {
        Skip.If(OperatingSystem.IsWindows(), "the stand-in is a POSIX shell");
        var tman = Path.Combine(_dir, "tman");
        await File.WriteAllTextAsync(tman, """
            #!/bin/sh
            echo "$*" >> "$(dirname "$0")/asked"
            case "$1" in
              queue) echo '{"version":"0.28.8","queues":[]}' ;;
              ls) echo '{"runs":[]}' ;;
              help) echo "tman $2 --json" ;;
            esac
            """);
        File.SetUnixFileMode(tman, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var shell = Shell($"PATH='{_dir}':$PATH; export PATH; exec sh");
        using var poller = new FleetMachinePoller(new Machine(shell, () => { }), TimeSpan.FromSeconds(15), _time);
        for (var i = 0; i < 10; i++)
        {
            var poll = await poller.PollOnceAsync(CancellationToken.None);
            Assert.True(poll.State == "ok", poll.Error);
            Assert.Null(poll.Error);
            _time.Advance(TimeSpan.FromSeconds(15));
        }
        var asked = await File.ReadAllLinesAsync(Path.Combine(_dir, "asked"));
        Assert.Equal((10, 10), (asked.Count(a => a == "queue --json"), asked.Count(a => a == "ls --json")));
        Assert.Equal(1, _logins);
    }
}
