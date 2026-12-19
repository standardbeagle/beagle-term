using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A command's terminal (<see cref="CommandTerminal"/>): a pseudo-terminal the daemon opens with no process of its own,
/// on which each program of a command that needs a terminal runs in turn. These pin what a TUI needs from it - the slave
/// is the program's controlling terminal at the pane's size, its exit status is its own, two programs share one screen,
/// and the command's end lets the reader drain to EOF. Linux only; elsewhere it is never offered and the test skips.
/// </summary>
public class CommandTerminalTests
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;
    private static readonly IReadOnlyDictionary<string, string?> Env = new Dictionary<string, string?>
    {
        ["PATH"] = "/usr/bin:/bin",
        ["TERM"] = "xterm-256color",
    };

    [SkippableFact]
    public async Task AProgramRunsWithTheTerminalAsItsControllingTty_AtItsSize_AndKeepsItsStatus()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is not null, "a command terminal is Linux only");
        using var terminal = CommandTerminal.TryOpen(100, 30)!;
        Assert.NotNull(terminal);
        var screen = Drain(terminal);

        // `tty` names the slave only when it IS stdin; `stty size` reads the window size the daemon set;
        // `ps -o tpgid` is the foreground group, which is the program's own (setsid -c) — what makes Ctrl+C reach it.
        var status = await Task.Run(() => terminal.Run("/bin/sh",
            ["-c", "tty; stty size; [ \"$(ps -o tpgid= -p $$ | tr -d ' ')\" = \"$(ps -o pgid= -p $$ | tr -d ' ')\" ] && echo foreground; exit 3"],
            cwd: null, Env, CancellationToken.None, TimeSpan.FromSeconds(1))).WaitAsync(Budget);
        terminal.Close();

        Assert.Equal(3, status);
        var text = await screen.WaitAsync(Budget);
        Assert.Contains(terminal.SlavePath, text);
        Assert.Contains("30 100", text);
        Assert.Contains("foreground", text);
    }

    [SkippableFact]
    public async Task ALineFeed_ReachesTheScreenAsCarriageReturnLineFeed()
    {
        // A program writes "\n"; a terminal's line discipline (onlcr) makes it CR LF. Without it every line
        // starts where the last one ended - a staircase, which is what `acmectl list` drew.
        Skip.IfNot(OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is not null, "a command terminal is Linux only");
        using var terminal = CommandTerminal.TryOpen(80, 24)!;
        var screen = Drain(terminal);

        terminal.Run("/bin/sh", ["-c", "printf 'one\\ntwo\\n'; stty -a"], null, Env, CancellationToken.None, TimeSpan.FromSeconds(1));
        terminal.Close();

        var text = await screen.WaitAsync(Budget);
        Assert.Contains("one\r\ntwo\r\n", text);
    }

    [SkippableFact]
    public async Task TwoProgramsShareOneScreen_AndTheReaderEndsOnlyWhenTheCommandDoes()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is not null, "a command terminal is Linux only");
        using var terminal = CommandTerminal.TryOpen(80, 24)!;
        var screen = Drain(terminal);

        Assert.Equal(0, terminal.Run("/bin/sh", ["-c", "echo first"], null, Env, CancellationToken.None, TimeSpan.FromSeconds(1)));
        // Between programs the daemon holds the slave: the reader must still be waiting, not at EOF.
        await Task.Delay(200);
        Assert.False(screen.IsCompleted);
        Assert.Equal(1, terminal.Run("/bin/sh", ["-c", "echo second; exit 1"], null, Env, CancellationToken.None, TimeSpan.FromSeconds(1)));

        var exited = new TaskCompletionSource<int>();
        terminal.ProcessExited += (_, e) => exited.TrySetResult(e.ExitCode);
        terminal.Close();

        Assert.Equal(1, await exited.Task.WaitAsync(Budget));
        var text = await screen.WaitAsync(Budget);
        Assert.True(text.IndexOf("first", StringComparison.Ordinal) < text.IndexOf("second", StringComparison.Ordinal), text);
    }

    [SkippableFact]
    public async Task AStopEndsTheProgramsWholeGroup()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is not null, "a command terminal is Linux only");
        using var terminal = CommandTerminal.TryOpen(80, 24)!;
        _ = Drain(terminal);
        using var stop = new CancellationTokenSource();

        // A child that ignores nothing and a parent waiting on it: both are in the program's group.
        var run = Task.Run(() => terminal.Run("/bin/sh", ["-c", "sleep 60 & wait"], null, Env, stop.Token, TimeSpan.FromSeconds(1)));
        await Task.Delay(300);
        stop.Cancel();

        var status = await run.WaitAsync(Budget);
        Assert.NotEqual(0, status);
    }

    [Fact]
    public void ARunspaceWithNoCommandRunning_IsNotGivenATerminal()
    {
        // A completion, a prompt or the file tree's Get-ChildItem runs outside any command: no terminal is opened.
        var host = new SessionHostTerminal();
        var launch = new PsBash.Core.HostTerminalLaunch("/bin/true", [], null, new Dictionary<string, string?>());
        Assert.Null(host.Run(launch, CancellationToken.None));
    }

    [Fact]
    public void ATerminalTheSessionRefuses_LeavesTheProgramOnPipes_ForTheRestOfTheCommand()
    {
        var host = new SessionHostTerminal();
        var asked = 0;
        using (host.Begin("exec-1", _ => { asked++; return null; }))
        {
            var launch = new PsBash.Core.HostTerminalLaunch("/bin/true", [], null, new Dictionary<string, string?>());
            Assert.Null(host.Run(launch, CancellationToken.None));
            Assert.Null(host.Run(launch, CancellationToken.None));
        }
        // Asked once (on Linux, where one can be opened); never re-opened for every program of the command.
        Assert.Equal(OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is not null ? 1 : 0, asked);
    }

    private static Task<string> Drain(CommandTerminal terminal) => Task.Run(() =>
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        try
        {
            int n;
            while ((n = terminal.ReaderStream.Read(buffer, 0, buffer.Length)) > 0)
                text.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
        catch (IOException)
        {
            // EIO: every slave descriptor is closed — the terminal's end of output.
        }
        return text.ToString();
    });
}

/// <summary>
/// The whole path in a real session: ps-bash's lookup hook (installed by <c>PowerShellHost</c>) hands a program that
/// writes to the screen to the session's <see cref="SessionHostTerminal"/>, which opens the command's terminal and
/// publishes it as a process; a program whose output is captured keeps its pipes.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SessionCommandTerminalTests
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;

    [SkippableFact]
    public async Task AProgramWritingToTheScreen_RunsOnTheCommandsTerminal_AndACapturedOneKeepsItsPipes()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is not null, "a command terminal is Linux only");
        using var sm = new SessionManagerInstance("host-terminal-e2e", "test");
        ManagedProcess? adopted = null;
        var output = new List<string>();

        using (sm.HostTerminal.Begin("exec-1", terminal =>
               {
                   adopted = sm.AdoptCommandTerminal(terminal, "sh", onExited: null);
                   return adopted?.Id;
               }))
        {
            // Two programs of one command: both on the same terminal, the status the last one's.
            await sm.ExecuteAsync("/bin/sh -c 'test -t 1 && echo first-on-tty'; /bin/sh -c 'test -t 1 && echo second-on-tty; exit 5'",
                o => output.Add(o.Content), _ => { }, _ => { }).WaitAsync(Budget);
        }

        Assert.NotNull(adopted);
        Assert.Equal(5, sm.LastExitCode);
        // Nothing reached the command's own output: it went to the terminal.
        Assert.DoesNotContain(output, o => o.Contains("on-tty", StringComparison.Ordinal));
        var screen = "";
        for (var waited = TimeSpan.Zero; waited < Budget && !screen.Contains("second-on-tty"); waited += TimeSpan.FromMilliseconds(100))
        {
            screen = adopted!.Pump.TryScreenTail(50, 4000) ?? "";
            await Task.Delay(100);
        }
        Assert.Contains("first-on-tty", screen);
        Assert.Contains("second-on-tty", screen);

        // Captured: never offered a terminal, so `test -t 1` is false and the text is the command's own output.
        var captured = new List<string>();
        using (sm.HostTerminal.Begin("exec-2", _ => throw new InvalidOperationException("a captured program must not ask")))
        {
            await sm.ExecuteAsync("$x = /bin/sh -c 'test -t 1 || echo piped'; Write-Output \"got:$x\"",
                o => captured.Add(o.Content), _ => { }, _ => { }).WaitAsync(Budget);
        }
        Assert.Contains(captured, o => o.Contains("got:piped", StringComparison.Ordinal));
    }
}
