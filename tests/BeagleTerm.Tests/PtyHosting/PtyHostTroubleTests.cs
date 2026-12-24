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
    }

    [Fact]
    public async Task AHostThatCannotBeHad_IsReportedOnTheSecondTry()
    {
        using var temp = TestTempDir.Create("host-trouble");
        var said = new List<string?>();
        var options = PtyHostTests.NewOptions(temp.Path) with { SourceDir = temp.File("not-there") };
        PtyHostRouting.Configure(options);
        PtyHostRouting.ReportTo(said.Add);
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(said);
            PtyHostRouting.Configure(options); // as if the pause between two tries had passed
            Assert.Null(await PtyHostRouting.GetAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        }
        Assert.Contains("FileNotFoundException", Assert.Single(said));
    }
}
