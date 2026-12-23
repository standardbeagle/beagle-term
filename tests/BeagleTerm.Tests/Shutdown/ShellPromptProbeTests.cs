using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary><see cref="ShellPromptProbe"/>: the verdict over what the screen and the kernel say, and what a real bash makes the kernel say.</summary>
public sealed class ShellPromptProbeTests
{
    private const ShellPromptState P = ShellPromptState.AtPrompt, U = ShellPromptState.Unproven, Q = ShellPromptState.Question, B = ShellPromptState.Busy;

    /// <summary>With the kernel's word that the shell's line editor holds the terminal.</summary>
    [Theory]
    [InlineData("bash", "user@host:~$", P)]
    [InlineData("-zsh", "~/src %", U)]
    [InlineData("fish", "➜  src git:(main)", U)]
    [InlineData("bash", "~ ❯", U)]
    [InlineData("bash", "Name>", U)] // `read -e` leaves the terminal as the shell's own prompt does
    [InlineData("bash", ">", U)] // the second line of an unfinished command
    [InlineData("bash", "user@host:~$ echo >", U)]
    [InlineData("bash", "bash-5.2$", P)]
    [InlineData("bash", "[user@host src]#", P)]
    [InlineData("zsh", "user@host src %", P)]
    [InlineData("bash", "", U)]
    [InlineData("bash", "user@host:~$ rm -r build", U)]
    [InlineData("bash", "user@host:~/secret:", U)]
    [InlineData("bash", "Overwrite it? [y/N]", Q)] // `read -e`
    [InlineData("pwsh", "PS /home/user>", P)]
    [InlineData("pwsh", "Name>", U)] // Read-Host leaves the terminal as PSReadLine does
    [InlineData("pwsh", "Password:", Q)]
    [InlineData("dash", "$", P)]
    [InlineData("python3", ">>>", U)]
    public void AtItsLineEditor(string shell, string line, object expected) =>
        Assert.Equal(expected, ShellPromptProbe.Judge("bash", line, new ShellTty(true, shell, OwnForeground: true, WaitsForInput: true), marked: false));

    [Theory]
    [InlineData("bash", "Name:", true, true, true, false, true, Q)]
    [InlineData("bash", "", true, false, true, false, true, Q)]      // read -s
    [InlineData("bash", "Continue", false, true, true, false, true, Q)] // read -n1
    [InlineData("bash", "Checking", true, true, true, true, false, B)] // a start-up file's command
    [InlineData("bash", "user@host:~$", false, false, false, true, false, B)]
    [InlineData("bash", "user@host:~$", false, false, false, true, true, P)] // `sleep 30 &` in the start-up file
    [InlineData("pwsh", "PS C:\\>", false, false, false, true, true, B)]
    [InlineData("bash", "Name>", true, true, true, false, true, Q)] // read -p 'Name> '
    [InlineData("bash", "user@host:~$", true, true, true, false, true, U)] // bash --noediting
    [InlineData("python3", "Name>", true, true, true, false, true, U)]
    [InlineData("dash", "$", true, true, true, false, true, P)]
    public void WhateverElseHoldsTheTerminal(string shell, string line, bool canonical, bool echo, bool mapsEnter, bool others, bool waits, object expected) =>
        Assert.Equal(expected, ShellPromptProbe.Judge("bash", line,
            new ShellTty(true, shell, OwnForeground: true, canonical, echo, mapsEnter, others, waits), marked: false));

    /// <summary>Windows and macOS: only a prompt nobody writes a question as, or the shell's own mark, and never where it looks like one.</summary>
    [Theory]
    [InlineData("PS C:\\Users\\user>", false, P)]
    [InlineData("(base) C:\\src>", false, P)]
    [InlineData("user@host src %", false, P)]
    [InlineData("bash-5.2$", false, P)]
    [InlineData("Name>", false, U)]
    [InlineData("~ ❯", false, U)]
    [InlineData("~ ❯", true, P)]
    [InlineData("", true, U)]
    [InlineData("Update? [Y/n]", true, Q)]
    public void WithoutAKernelToAsk(string line, bool marked, object expected) =>
        Assert.Equal(expected, ShellPromptProbe.Judge("pwsh", line, tty: null, marked));

    [Fact]
    public void NoProof_WhereTheKernelShouldAnswerAndDoesNot_OrAnotherProgramHasTheTerminal()
    {
        Assert.Equal(U, ShellPromptProbe.Judge("bash", "user@host:~$", ShellTty.Unreadable, marked: true));
        Assert.Equal(B, ShellPromptProbe.Judge("bash", "user@host:~$", new ShellTty(true, "bash", OwnForeground: false), marked: true));
        Assert.Equal(B, ShellPromptProbe.Judge("bash", null, null, marked: true)); // the alternate screen
    }

    /// <summary>A real bash, its start-up file at each step in turn: only the last is its prompt.</summary>
    [SkippableFact]
    public async Task ARealBash_IsAtItsPromptOnlyAtItsPrompt()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "asks /proc about a bash");
        var rc = Path.Combine(TestTemp.CreateSubdirectory("probe-rc").FullName, "rc");
        await File.WriteAllTextAsync(rc, "PS1='user@host:~$ '\nread -p 'Line: ' a\nread -s -p 'Secret: ' b\nread -n1 -p 'Key? ' c\nsleep 600\n");
        using var pty = await PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            App = "/bin/bash", CommandLine = ["--noprofile", "--rcfile", rc, "-i"], Cols = 80, Rows = 24, Cwd = AppContext.BaseDirectory,
        }, CancellationToken.None);
        var drawn = new StringBuilder();
        var reading = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            try
            {
                while (await pty.ReaderStream.ReadAsync(buffer) is > 0 and var n)
                    lock (drawn) drawn.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        });

        await Comes("Line: ", Q);
        await Type("x\r");
        await Comes("Secret: ", Q);
        await Type("x\r");
        await Comes("Key? ", Q);
        await Type("x");
        await Until(() => ShellPromptProbe.Read(pty.Pid) is { OthersInGroup: true, WaitsForInput: false });
        Assert.Equal(B, Verdict("starting"));
        await Type("\u0003");
        await Comes("user@host:~$ ", P);
        await Type("echo \"\r");
        await Comes("> ", U);

        async Task Comes(string text, ShellPromptState state)
        {
            await Until(() => { lock (drawn) return drawn.ToString().Contains(text, StringComparison.Ordinal); });
            await Until(() => Verdict(text) == state);
        }
        ShellPromptState Verdict(string line) => ShellPromptProbe.Judge("bash", line, ShellPromptProbe.Read(pty.Pid), marked: false);
        async Task Type(string keys)
        {
            await pty.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(keys));
            await pty.WriterStream.FlushAsync();
        }
    }

    private static async Task Until(Func<bool> met)
    {
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (!met())
        {
            Assert.True(DateTime.UtcNow < until, "it never came to that");
            await Task.Delay(20);
        }
    }
}
