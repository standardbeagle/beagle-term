using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>Terminals that won't outlive the server are said to be so, with the cause, and only when it is really the case.</summary>
[Collection("PtyHost")]
public sealed class PtyHostTroubleTests : IAsyncLifetime
{
    public Task InitializeAsync() => PtyHostRouting.ResetForTestsAsync();
    public Task DisposeAsync() => PtyHostRouting.ResetForTestsAsync();

    [Fact]
    public void EachCause_HasItsWords_AndOneFailedStartIsNotYetSaid()
    {
        Assert.Null(PtyHostTrouble.Explain(new TimeoutException(), 1));
        Assert.Contains("does not start (TimeoutException)", PtyHostTrouble.Explain(new TimeoutException(), 2));
        // A rule doesn't go away by trying again, so it is said at once.
        Assert.Contains("AppLocker", PtyHostTrouble.Explain(new Win32Exception(1260), 1));
        Assert.Contains("Another version of BeagleTerm", PtyHostTrouble.Explain(new PtyHostIncompatibleException(99), 1));
        Assert.All(new Exception[] { new TimeoutException(), new Win32Exception(1260), new PtyHostIncompatibleException(99) },
            ex => Assert.StartsWith("Terminals you open now work as usual, but they end", PtyHostTrouble.Explain(ex, 2)));
        // Nobody can close what this version can't show, and a restart of the server alone ends nothing in the host.
        var other = PtyHostTrouble.Explain(new PtyHostIncompatibleException(99), 1)!;
        Assert.Contains("still run. This version can't show or close them.", other);
        Assert.Contains("restart this computer", other);
        Assert.DoesNotContain("not affected", other);
    }

    /// <summary>A server started by an update looks for no host: what the one before it said about its own is not known to hold.</summary>
    [Fact]
    public void AServerThatHasNotLooked_TakesBackWhatThePreviousOneSaid()
    {
        using var temp = TestTempDir.Create("host-trouble");
        var said = new List<string?>();
        PtyHostRouting.Configure(PtyHostTests.NewOptions(temp.Path));
        PtyHostRouting.ReportTo(said.Add);
        Assert.Null(Assert.Single(said));

        // Not looked is not "they can": what the user dismissed stays dismissed.
        said.Clear();
        var notLooked = 0;
        PtyHostRouting.ReportTo(said.Add, () => notLooked++);
        Assert.Equal((0, 1), (said.Count, notLooked));
    }

    [Fact]
    public async Task AHostThatCannotBeHad_IsReportedOnTheSecondTry()
    {
        using var temp = ShortSocketDir.Create("host-trouble");
        var said = new List<string?>();
        var options = NewShortOptions(temp) with { SourceDir = temp.File("not-there") };
        PtyHostRouting.Configure(options);
        PtyHostRouting.ReportTo(said.Add);
        said.Clear();
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(said);
            PtyHostRouting.Configure(options); // as if the pause between two tries had passed
            Assert.Null(await PtyHostRouting.GetAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        }
        Assert.Contains("FileNotFoundException", Assert.Single(said));
    }

    /// <summary>Several terminals opened at once wait for one start. It fails once, which is not yet worth a notice.</summary>
    [Fact]
    public async Task OneFailedStart_ThatSeveralTerminalsWaitedFor_IsOneFailure()
    {
        using var temp = TestTempDir.Create("host-trouble");
        var said = new List<string?>();
        PtyHostRouting.Configure(PtyHostTests.NewOptions(temp.Path) with { SourceDir = temp.File("not-there") });
        PtyHostRouting.ReportTo(said.Add);
        said.Clear();
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        PtyHostRouting.SilentForTests = () => { asked.Set(); return release.Wait(TestTimeouts.Hang); };
        try
        {
            var busy = Task.Run(() => PtyHostRouting.ExistingAsync(CancellationToken.None));
            Assert.True(asked.Wait(TestTimeouts.Hang));
            var opened = Enumerable.Range(0, 3).Select(_ => PtyHostRouting.GetAsync(CancellationToken.None)).ToList();
            release.Set();
            await busy.WaitAsync(TestTimeouts.Hang);
            Assert.All(await Task.WhenAll(opened).WaitAsync(TestTimeouts.Hang), Assert.Null);
        }
        finally { PtyHostRouting.SilentForTests = null; }
        Assert.Empty(said);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHostThatComesBackByAnotherWay_TakesTheNoticeBack(bool handover)
    {
        using var temp = ShortSocketDir.Create("host-back");
        var said = new List<string?>();
        var options = NewShortOptions(temp);
        PtyHostRouting.ReportTo(said.Add);
        said.Clear();
        for (var i = 0; i < 2; i++)
        {
            PtyHostRouting.Configure(options with { SourceDir = temp.File("not-there") });
            Assert.Null(await PtyHostRouting.GetAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        }
        Assert.NotNull(Assert.Single(said));

        PtyHostRouting.Configure(options);
        // Ended however this goes, and gone before its folder is: a connect that failed at once left a host starting in a folder
        // that was being removed, and the runtime aborts, with a core dump, when it cannot find the program it was given.
        using var host = Process.GetProcessById(PtyHostRouting.Start(options));
        try
        {
            var client = handover ? await PtyHostRouting.ClientForAsync(options.PipeName, CancellationToken.None).WaitAsync(TestTimeouts.Hang) : null;
            for (var sw = Stopwatch.StartNew(); client is null && sw.Elapsed < TestTimeouts.Hang; await Task.Delay(100))
                client = await PtyHostRouting.ExistingAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            Assert.Equal(host.Id, client?.HostPid);
            Assert.Null(said[^1]);
        }
        finally
        {
            host.Kill();
            await host.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        }
    }

    /// <summary>
    /// The options with a socket in <paramref name="dir"/>. A plain pipe name is a socket under <c>TMPDIR</c>, which under a
    /// runner is too long for one, and every connect then fails at once.
    /// </summary>
    private static PtyHostRouting.Options NewShortOptions(ShortSocketDir dir)
    {
        var options = PtyHostTests.NewOptions(dir.Path);
        return OperatingSystem.IsWindows() ? options : options with { PipeName = dir.File("h.sock") };
    }

    /// <summary>A host as the session server starts it, but with its exit code and error output kept.</summary>
    private static Process StartKept(PtyHostRouting.Options options, string dir)
    {
        var psi = PtyHostRouting.StartInfo(options, dir, BeagleTerm.Utilities.PathSettings.Current);
        return Process.Start(psi)!;
    }

    /// <summary>
    /// The folder went while the host was starting: the program itself was read, and the library it needs next is gone. (The
    /// runtime's own list of the program's files goes too, or it refuses before the program runs.)
    /// </summary>
    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task AHostWhoseFolderGoesWhileItStarts_SaysSoInOneLine_AndDoesNotAbort()
    {
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        using var temp = ShortSocketDir.Create("host-gone");
        var options = NewShortOptions(temp);
        var dir = PtyHostRouting.MakeReady(options, sweepFormer: false);
        File.Delete(Path.Combine(dir, "Porta.Pty.dll"));
        File.Delete(Path.Combine(dir, "BeagleTerm.PtyHost.deps.json"));

        using var host = StartKept(options, dir);
        try
        {
            var error = await host.StandardError.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
            await host.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
            Assert.True(host.ExitCode == 4, $"exit code {host.ExitCode}: {error}");
            var line = Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains($"host cannot start from {dir}", line);
            Assert.Contains("Porta.Pty", line);
            Assert.Contains(line, await File.ReadAllTextAsync(options.LogPath!));
        }
        finally { if (!host.HasExited) host.Kill(); }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task AHostThatMayNotOpenItsLock_SaysSoInOneLine_AndDoesNotAbort()
    {
        Skip.If(OperatingSystem.IsWindows(), "checked where a host that ends badly leaves a core dump");
        using var temp = ShortSocketDir.Create("host-lock");
        var options = NewShortOptions(temp);
        var dir = PtyHostRouting.MakeReady(options, sweepFormer: false);
        Directory.CreateDirectory(options.LockPath); // a folder in its place: refused as access denied, for root too

        using var host = StartKept(options, dir);
        try
        {
            var error = await host.StandardError.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
            await host.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
            Assert.True(host.ExitCode == 4, $"exit code {host.ExitCode}: {error}");
            Assert.Contains("host cannot start: UnauthorizedAccessException", Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        }
        finally { if (!host.HasExited) host.Kill(); }
    }

    /// <summary>A host that runs needs nothing from its folder any more: it opens its first terminal and ends by itself.</summary>
    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task AHostWhoseFolderIsRemovedWhileItRuns_StillOpensTerminals_AndEndsByItself()
    {
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        using var temp = ShortSocketDir.Create("host-gone");
        var options = NewShortOptions(temp);
        var dir = PtyHostRouting.MakeReady(options, sweepFormer: false);
        using var host = StartKept(options, dir);
        try
        {
            PtyHostClient? client = null;
            for (var sw = Stopwatch.StartNew(); client is null && sw.Elapsed < TestTimeouts.Hang; await Task.Delay(100))
                client = await PtyHostClient.ConnectAsync(options.PipeName, TimeSpan.FromMilliseconds(500), CancellationToken.None);
            await using (Assert.IsType<PtyHostClient>(client))
            {
                Directory.Delete(dir, recursive: true);
                using (var terminal = await client!.SpawnAsync(PtyHostTests.Shell("echo still-here; exit 3"), CancellationToken.None).WaitAsync(TestTimeouts.Hang))
                {
                    var read = new StringBuilder();
                    var buffer = new byte[4096];
                    using var cts = new CancellationTokenSource(TestTimeouts.Hang);
                    while (!read.ToString().Contains("still-here"))
                    {
                        var n = await terminal.ReaderStream.ReadAsync(buffer, cts.Token);
                        Assert.True(n > 0, $"the terminal ended early: {read}");
                        read.Append(Encoding.UTF8.GetString(buffer, 0, n));
                    }
                    Assert.True(terminal.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));
                    Assert.Equal(3, terminal.ExitCode);
                }
                // Answered after the close before it: a close still queued when the connection goes is lost, and the host keeps the terminal.
                await client.ListAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            }
            await host.WaitForExitAsync().WaitAsync(TestTimeouts.Hang); // idle for 2 s
            Assert.Equal(0, host.ExitCode);
            Assert.False(Directory.Exists(dir));
        }
        finally { if (!host.HasExited) host.Kill(); }
    }
}
