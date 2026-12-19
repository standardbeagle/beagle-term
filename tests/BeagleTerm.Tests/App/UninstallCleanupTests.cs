using BeagleTerm.App;
using BeagleTerm.Utilities;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="UninstallCleanup"/> with fake steps: every instance's session server is stopped through the shared
/// stop, then strays, then the server images; a step that hangs or throws never stops the rest or overruns
/// Velopack's 30s; and the log always says user data was kept.
/// </summary>
public sealed class UninstallCleanupTests
{
    private static readonly IReadOnlyList<string> Kept = ["/home/u/.config/beagleterm", "/home/u/AppData/Local/Photino"];

    private sealed class Recorder
    {
        public readonly List<string> Order = [];
        public readonly List<string> Log = [];
        public void Add(string step) { lock (Order) Order.Add(step); }
        public void Write(string line) { lock (Log) Log.Add(line); }
    }

    private static UninstallCleanup.Steps Steps(Recorder r,
        Func<Action<string>, IReadOnlyList<LocalServerDiscovery.Stopped>>? daemons = null,
        Func<Action<string>, IReadOnlyList<string>>? strays = null,
        Action<Action<string>>? prune = null) => new(
            StopDaemons: daemons ?? (_ => { r.Add("daemons"); return [new("/run/beagle-term", 101, true), new("/run/beagle-term-e2e", 202, false)]; }),
            StopStrays: strays ?? (_ => { r.Add("strays"); return ["BeagleTerm.PtyHost pid 303 (/x/ptyhost/BeagleTerm.PtyHost.exe)"]; }),
            PruneServerImages: prune ?? (_ => r.Add("prune")),
            KeptUserData: Kept);

    [Fact]
    public void StopsDaemons_ThenStrays_ThenPrunes_AndLogsEachStop()
    {
        var r = new Recorder();

        var outcome = UninstallCleanup.Run(Steps(r), r.Write, TimeSpan.FromSeconds(25));

        Assert.Equal(new[] { "daemons", "strays", "prune" }, r.Order);
        Assert.Equal(new[] { 101, 202 }, outcome.Daemons.Select(d => d.Pid));
        Assert.Contains(r.Log, l => l.Contains("pid 101") && l.Contains("/run/beagle-term") && !l.Contains("killed"));
        Assert.Contains(r.Log, l => l.Contains("pid 202") && l.Contains("killed after the grace period"));
        Assert.Contains(r.Log, l => l.Contains("ended BeagleTerm.PtyHost pid 303"));
        Assert.False(outcome.DaemonsTimedOut || outcome.StraysTimedOut || outcome.PruneTimedOut);
    }

    [Fact]
    public void Log_SaysUserDataIsKept_AndWhere()
    {
        var r = new Recorder();

        UninstallCleanup.Run(Steps(r), r.Write, TimeSpan.FromSeconds(25));

        var line = Assert.Single(r.Log, l => l.Contains("user data is kept"));
        Assert.Contains("transcripts", line);
        Assert.Contains("vault", line);
        foreach (var k in Kept) Assert.Contains(k, line);
    }

    [Fact]
    public void NoDaemonRunning_IsSaid()
    {
        var r = new Recorder();

        UninstallCleanup.Run(Steps(r, daemons: _ => []), r.Write, TimeSpan.FromSeconds(25));

        Assert.Contains(r.Log, l => l.Contains("no session server was running"));
    }

    [Fact]
    public void AHangingDaemonStop_IsBounded_AndTheImagesAreStillPruned()
    {
        var r = new Recorder();
        using var release = new ManualResetEventSlim();
        try
        {
            // The budget leaves the stop nothing beyond the other steps' shares, so it is abandoned at once.
            var budget = UninstallCleanup.StrayShare + UninstallCleanup.PruneShare;
            var outcome = UninstallCleanup.Run(Steps(r, daemons: _ =>
            {
                release.Wait(TestTimeouts.Hang);
                return [];
            }), r.Write, budget);

            Assert.True(outcome.DaemonsTimedOut);
            Assert.Contains("prune", r.Order);
            Assert.Contains(r.Log, l => l.Contains("still stopping the session servers"));
            Assert.Contains(r.Log, l => l.Contains("user data is kept"));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void AThrowingStep_IsLogged_AndTheRestStillRuns()
    {
        var r = new Recorder();

        var outcome = UninstallCleanup.Run(Steps(r,
            daemons: _ => throw new IOException("discovery broke"),
            strays: _ => throw new InvalidOperationException("no access")), r.Write, TimeSpan.FromSeconds(25));

        Assert.Equal(new[] { "prune" }, r.Order);
        Assert.Empty(outcome.Daemons);
        Assert.Contains(r.Log, l => l.Contains("stopping the session servers failed") && l.Contains("discovery broke"));
        Assert.Contains(r.Log, l => l.Contains("ending the PTY hosts failed"));
        Assert.Contains(r.Log, l => l.Contains("user data is kept"));
    }

    [Fact]
    public void TheRealSteps_StopEveryInstance_AndKeepTheDataRoot()
    {
        var steps = UninstallCleanup.ForThisUser();

        Assert.Contains(steps.KeptUserData, k => string.Equals(k, BeagleTermPaths.DataDirectoryFor(null), StringComparison.OrdinalIgnoreCase));
        // The images live under the data root that is kept; the prune step is what removes them.
        Assert.True(UninstallCleanup.IsUnder(BeagleTermPaths.ServerImageDirectory, BeagleTermPaths.DataDirectoryFor(null)));
    }

    [Theory]
    [InlineData(@"C:\Users\u\.config\beagleterm\server-images\abc\BeagleTerm.SessionServer.exe", @"C:\Users\u\.config\beagleterm", true)]
    [InlineData(@"c:\users\u\.CONFIG\beagleterm\ptyhost\x\BeagleTerm.PtyHost.exe", @"C:\Users\u\.config\beagleterm\", true)]
    [InlineData(@"C:\Users\u\.config\beagleterm", @"C:\Users\u\.config\beagleterm", true)]
    [InlineData(@"C:\Users\u\.config\beagleterm-other\x.exe", @"C:\Users\u\.config\beagleterm", false)]
    [InlineData(@"C:\src\beagle-term\bin\BeagleTerm.SessionServer.exe", @"C:\Users\u\.config\beagleterm", false)]
    [InlineData("/home/u/.config/beagleterm/server-images/a/x", "/home/u/.config/beagleterm", true)]
    [InlineData("/x", "", false)]
    public void IsUnder_IsCaseAndSeparatorBlind_AndRespectsBoundaries(string path, string root, bool expected)
        => Assert.Equal(expected, UninstallCleanup.IsUnder(path, root));

    [Fact]
    public void PruneServerImages_RemovesEveryImage_AndTheEmptyRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "bt-uninstall-images-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var image in new[] { "aaaa1111", "bbbb2222" })
            {
                Directory.CreateDirectory(Path.Combine(root, image));
                File.WriteAllText(Path.Combine(root, image, "BeagleTerm.SessionServer.dll"), "daemon");
            }
            var log = new List<string>();

            UninstallCleanup.PruneServerImages(root, log.Add);

            Assert.False(Directory.Exists(root));
            Assert.Contains(log, l => l.Contains("removed the server images"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PruneServerImages_WithNoImages_SaysSo()
    {
        var log = new List<string>();
        UninstallCleanup.PruneServerImages(Path.Combine(Path.GetTempPath(), "bt-none-" + Guid.NewGuid().ToString("N")), log.Add);
        Assert.Contains(log, l => l.Contains("no server images"));
    }
}
