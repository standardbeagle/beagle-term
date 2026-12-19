using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI's debug logs carry the <c>[UiProbe]</c> stall lines a "the window froze" report is
/// read from. Ten runs used to be the whole rule, so a day of restarts rotated out the run that
/// froze a few days earlier. Now the newest ten always stay, a week stays besides them, and the
/// kept set has a byte ceiling.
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
    public void TheNewestTenStayWhateverTheirAge()
    {
        var logs = Enumerable.Range(0, 10).Select(i => Log(24 * 30 + i)).ToList();

        Assert.Empty(DiagnosticLog.LogsToPrune(logs, Now));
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
