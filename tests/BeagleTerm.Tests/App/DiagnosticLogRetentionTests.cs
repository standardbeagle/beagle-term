using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI's debug logs carry the <c>[UiProbe]</c> stall lines a "the window froze" report is
/// read from. Ten runs used to be the whole rule, so a day of restarts rotated out the run that
/// froze a few days earlier. Now the newest ten stay for three weeks, a week stays besides them, the
/// kept set has a byte ceiling, and nothing stays longer: a window left open starts a new file.
/// </summary>
public class DiagnosticLogRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private static (string, DateTime, long) Log(int hoursAgo, long bytes = 10_000)
        => ($"debug-{hoursAgo}.log", Now.AddHours(-hoursAgo), bytes);

    [Fact]
    public void ManyRestartsInADayDoNotRotateOutAFewDaysAgo()
    {
        // Twenty restarts today, then the run that froze three days ago.
        var logs = Enumerable.Range(0, 20).Select(h => Log(h)).Append(Log(72)).ToList();

        var pruned = DiagnosticLog.LogsToPrune(logs, Now).ToList();

        Assert.Empty(pruned);
    }

    [Fact]
    public void OlderThanAWeekGoesOnceTheNewestTenAreKept()
    {
        var logs = Enumerable.Range(0, 10).Select(h => Log(h))
            .Append(Log(24 * 8))
            .ToList();

        Assert.Equal(["debug-192.log"], DiagnosticLog.LogsToPrune(logs, Now));
    }

    [Fact]
    public void TheNewestTenStayForThreeWeeks_AndNoLonger()
    {
        Assert.Empty(DiagnosticLog.LogsToPrune(Enumerable.Range(0, 10).Select(i => Log(24 * 21 - i)), Now));

        Assert.Equal(["debug-505.log"], DiagnosticLog.LogsToPrune([Log(1), Log(24 * 21), Log(24 * 21 + 1)], Now));
    }

    [Fact]
    public void AWindowLeftOpen_StartsANewFile_AndItsFirstLinesAreGoneWithinFourWeeks()
    {
        using var dir = TestTempDir.Create("debuglog");
        var path = Path.Combine(dir.Path, "debug-20261201-080000-42.log");
        var start = DateTime.UtcNow;
        File.WriteAllText(path, "first days\n");
        string[] Ended() => Directory.GetFiles(dir.Path, "*-until-*.log");

        Assert.Equal(start, DiagnosticLog.KeepWithinAge(path, start, start.AddDays(5.9)));
        Assert.Empty(Ended());

        var rolled = start.AddDays(6.2);
        Assert.Equal(rolled, DiagnosticLog.KeepWithinAge(path, start, rolled));
        var ended = Assert.Single(Ended());
        Assert.Contains("first days", File.ReadAllText(ended));
        Assert.DoesNotContain("first days", File.ReadAllText(path));
        Assert.Contains(Path.GetFileName(ended), File.ReadAllText(path));
        File.SetLastWriteTimeUtc(ended, rolled);

        // One of the ten newest, and still it goes. The file being written stays, however old its last line is.
        DiagnosticLog.KeepWithinAge(path, start.AddDays(27), start.AddDays(27.1));
        Assert.True(File.Exists(ended));
        DiagnosticLog.KeepWithinAge(path, start.AddDays(27), start.AddDays(27.4));
        Assert.False(File.Exists(ended));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AMoveThatIsRefused_IsTriedAgain_AndTheLogGoesOn()
    {
        using var dir = TestTempDir.Create("debuglog");
        var path = Path.Combine(dir.Path, "debug-20261201-080000-42.log");
        var start = DateTime.UtcNow;
        var now = start.AddDays(7);
        File.WriteAllText(path, "first days\n");
        // A folder in the way of the new name refuses the move on every system.
        var inTheWay = Path.Combine(dir.Path, $"debug-20261201-080000-42-until-{now.ToLocalTime():yyyyMMdd-HHmmss}.log");
        Directory.CreateDirectory(inTheWay);

        Assert.Equal(start, DiagnosticLog.KeepWithinAge(path, start, now));
        Assert.Contains("first days", File.ReadAllText(path));

        var next = now.AddHours(6);
        Assert.Equal(next, DiagnosticLog.KeepWithinAge(path, start, next));
        Assert.DoesNotContain("first days", File.ReadAllText(path));
    }

    [Fact]
    public void TheKeptSetIsBoundedInBytes()
    {
        var big = DiagnosticLog.RetainedBytes / 4;
        var logs = Enumerable.Range(0, 20).Select(h => Log(h, big)).ToList();

        var pruned = DiagnosticLog.LogsToPrune(logs, Now).ToHashSet();

        // The ten newest are kept regardless (they already exceed the ceiling), so every
        // older one goes.
        Assert.Equal(10, pruned.Count);
        Assert.All(Enumerable.Range(10, 10), h => Assert.Contains($"debug-{h}.log", pruned));
    }
}
