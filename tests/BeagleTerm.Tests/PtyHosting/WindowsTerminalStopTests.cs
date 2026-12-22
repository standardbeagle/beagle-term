using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// Stopping a terminal on Windows ends its program, whichever process started the program and wherever that one is now,
/// and whether the daemon or the PTY host holds the terminal. The orders are forced: a program's parent has exited, or
/// has not, before the stop, and what is asserted is asserted before the connection is disposed (which ends everything).
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class WindowsTerminalStopTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-winstop-" + Guid.NewGuid().ToString("N")[..8]);
    /// <summary>
    /// Longer than the 2 s after which the PTY host reports a shell's exit, so that the exit always comes before this wait
    /// ends. <c>process.kill</c> waits 2 s as well: there, which came first was chance, and only a wait that ended first
    /// went on to end the program.
    /// </summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    private string Told => Path.Combine(_root, "pids");

    public Task InitializeAsync() { Directory.CreateDirectory(_root); return Task.CompletedTask; }

    public async Task DisposeAsync()
    {
        await PtyHostRouting.ResetForTestsAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A shell that starts cmd, which starts ping; with <paramref name="parentGone"/> cmd ends at once and ping runs on.
    /// </summary>
    private PtyOptions Shell(bool parentGone) => new()
    {
        Name = "winstop", Cols = 80, Rows = 24, Cwd = _root,
        App = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        CommandLine = ["-NoLogo", "-NoProfile", "-Command",
            $"$c = Start-Process cmd.exe -ArgumentList '/c {(parentGone ? "start /b " : "")}ping.exe -t 127.0.0.1' -NoNewWindow -PassThru; " +
            (parentGone ? "$c.WaitForExit(); " : "") +
            $"Set-Content -LiteralPath '{Told}.new' -Value $c.Id; Move-Item -LiteralPath '{Told}.new' '{Told}'; Start-Sleep 600"],
        Environment = new Dictionary<string, string>(),
    };

    /// <summary>
    /// What the shell wrote, or null while there is nothing to read yet. The name appears before the shell's
    /// rename has let go of the file, and a read in that moment is refused with a sharing violation: "not yet",
    /// which the caller's bounded loop asks again.
    /// </summary>
    private string? ReadTold()
    {
        try
        {
            using var file = new FileStream(Told, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd().Trim();
        }
        catch (IOException) { return null; }
    }

    private async Task<Process> PingOfAsync(IPtyConnection pty)
    {
        _ = Task.Run(async () => { var b = new byte[4096]; try { while (await pty.ReaderStream.ReadAsync(b) > 0) { } } catch { } });
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (true)
        {
            if (int.TryParse(ReadTold(), out var cmd)
                && Process.GetProcessesByName("PING").FirstOrDefault(p => PtyTermination.WindowsParentOf(p.Id) == cmd) is { } ping)
                return ping;
            Assert.True(DateTime.UtcNow < until, "the terminal never started its program");
            await Task.Delay(100);
        }
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]  // ping's parent has exited: nothing links it to the shell but the terminal's job
    [InlineData(true, false)]  // held by the PTY host, as every terminal of an installed app is
    [InlineData(true, true)]
    public async Task StoppingATerminal_EndsItsProgram(bool inHost, bool parentGone)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows terminals");
        if (inHost) PtyHostRouting.Configure(PtyHostTests.NewOptions(_root));
        using var pty = await PortaPtySpawn.SpawnAsync(Shell(parentGone), CancellationToken.None);
        Assert.Equal(inHost, pty is HostPtyConnection);
        using var ping = await PingOfAsync(pty);
        try
        {
            PtyTermination.Terminate(pty, Grace, Grace);

            Assert.True(ping.WaitForExit(TestTimeouts.Hang), "the program outlived its terminal");
        }
        finally { if (!ping.HasExited) ping.Kill(); }
    }
}
