using System.ComponentModel;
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
        using var temp = TestTempDir.Create("host-trouble");
        var said = new List<string?>();
        var options = PtyHostTests.NewOptions(temp.Path) with { SourceDir = temp.File("not-there") };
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
        using var temp = TestTempDir.Create("host-back");
        var said = new List<string?>();
        var options = PtyHostTests.NewOptions(temp.Path);
        PtyHostRouting.ReportTo(said.Add);
        said.Clear();
        for (var i = 0; i < 2; i++)
        {
            PtyHostRouting.Configure(options with { SourceDir = temp.File("not-there") });
            Assert.Null(await PtyHostRouting.GetAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        }
        Assert.NotNull(Assert.Single(said));

        PtyHostRouting.Configure(options);
        PtyHostRouting.Start(options);
        var client = handover ? await PtyHostRouting.ClientForAsync(options.PipeName, CancellationToken.None).WaitAsync(TestTimeouts.Hang) : null;
        for (var sw = System.Diagnostics.Stopwatch.StartNew(); client is null && sw.Elapsed < TestTimeouts.Hang; await Task.Delay(100))
            client = await PtyHostRouting.ExistingAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        try { Assert.Null(said[^1]); }
        finally { System.Diagnostics.Process.GetProcessById(client!.HostPid).Kill(); }
    }
}
