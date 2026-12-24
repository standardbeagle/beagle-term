using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>The PTY host's log bounds itself while the host runs, which can be for months.</summary>
public class BoundedLineLogTests
{
    private const int Files = 10;
    private const int Days = 21;

    private static string FileOf(string dir, long size)
    {
        var path = Path.Combine(dir, "ptyhost.log");
        File.WriteAllText(path, $"{DateTime.UtcNow:O} [ptyhost 1] the first line\n");
        using var file = File.OpenWrite(path);
        file.SetLength(size);
        return path;
    }

    private static string AllText(string dir) =>
        string.Concat(Directory.GetFiles(dir, "ptyhost.log*").Where(f => !f.EndsWith(".lock")).Select(File.ReadAllText));

    [Fact]
    public void AFullFileEnds_WhileTheHostRuns_AndNoLineIsLost()
    {
        using var dir = TestTempDir.Create("hostlog");
        var path = FileOf(dir.Path, LogFiles.MaxBytes - 200);
        using var log = new BoundedLineLog(path, "ptyhost 1", Files, Days);
        Assert.False(File.Exists(path + ".1"));

        for (var i = 0; i < 20; i++) log.Write($"line <{i}>");

        Assert.True(File.Exists(path + ".1"));
        Assert.InRange(new FileInfo(path).Length, 1, 5000);
        var all = AllText(dir.Path);
        Assert.All(Enumerable.Range(0, 20), i => Assert.Contains($"[ptyhost 1] line <{i}>", all));
        Assert.Contains("log: ptyhost.log moved to ptyhost.log.1", all);
    }

    [Fact]
    public void AQuietHostsLines_AreGoneWithinFourWeeks_WithoutARestart()
    {
        using var dir = TestTempDir.Create("hostlog");
        var path = Path.Combine(dir.Path, "made", "ptyhost.log");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var log = new BoundedLineLog(path, "ptyhost 1", Files, Days, clock);
        log.Write("an old line");

        clock.Advance(TimeSpan.FromDays(5.9));
        Assert.False(File.Exists(path + ".1"));
        clock.Advance(TimeSpan.FromDays(0.4));
        Assert.Contains("an old line", File.ReadAllText(path + ".1"));

        clock.Advance(TimeSpan.FromDays(21));
        Assert.DoesNotContain("an old line", AllText(Path.GetDirectoryName(path)!));
        log.Write("a new line");
        Assert.Contains("a new line", File.ReadAllText(path));
    }

    [Fact]
    public void WhileTheFilesAreHeld_LinesGoOnUpToTheHardCap_AndTheFileEndsOnceTheyAreFree()
    {
        using var dir = TestTempDir.Create("hostlog");
        var path = FileOf(dir.Path, LogFiles.MaxBytes);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        BoundedLineLog log;
        using (LogFiles.HoldFiles(path))
        {
            log = new BoundedLineLog(path, "ptyhost 1", Files, Days, clock);
            log.Write("while held");
            Assert.False(File.Exists(path + ".1"));
            Assert.InRange(new FileInfo(path).Length, LogFiles.MaxBytes + 1, LogFiles.MaxBytes + 1000);

            using (var file = File.OpenWrite(path)) file.SetLength(BoundedLineLog.HardCapBytes);
            log.Write("past the cap");
            Assert.Equal(BoundedLineLog.HardCapBytes, new FileInfo(path).Length);
        }
        using (log)
        {
            clock.Advance(BoundedLineLog.RetryAfter);
            log.Write("this one finds the files free");
            log.Write("free again");
            Assert.Equal(BoundedLineLog.HardCapBytes, new FileInfo(path + ".1").Length);
            Assert.Contains("free again", File.ReadAllText(path));
        }
    }

    [Fact]
    public void WithoutAPath_NothingIsWritten()
    {
        using var log = new BoundedLineLog(null, "ptyhost 1", Files, Days);
        log.Write("nowhere");
    }

    [Fact]
    public void ErrorOutput_IsBoundedPerLine_AndPerDay_AndWhatIsLeftOutIsCounted()
    {
        var day = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var allowance = new ErrorOutputAllowance();
        Assert.Equal("short", allowance.Take("short", day));
        Assert.Equal("", allowance.LeftOut());
        var cut = allowance.Take(new string('x', 5000), day)!;
        Assert.StartsWith(new string('x', ErrorOutputAllowance.LineChars) + " [4000 more", cut);
        Assert.DoesNotContain(new string('x', ErrorOutputAllowance.LineChars + 1), cut);

        // Empty lines cost the log too: each has the time and the session before it.
        var logged = Enumerable.Range(0, 5000).Select(_ => allowance.Take("", day)).TakeWhile(l => l is not null).ToList();
        Assert.InRange(logged.Count, 2000, ErrorOutputAllowance.CharsPerDay / ErrorOutputAllowance.LineOverhead);
        Assert.Contains("not logged any more today", logged[^1]);
        Assert.Contains("lines of its error output were not logged", allowance.LeftOut());

        var next = allowance.Take("the next day", day.AddDays(1));
        Assert.Matches(@"^\[\d+ lines of its error output were not logged\] the next day$", next);
        Assert.Equal("", allowance.LeftOut());
    }

    private sealed class FailingClock : FakeTimeProvider
    {
        public bool Fails;
        public int Asked;
        public override DateTimeOffset GetUtcNow() => Fails && ++Asked > 0 ? throw new InvalidOperationException("clock") : base.GetUtcNow();
    }

    [Fact]
    public void ASizeCheck_ThatThrows_DoesNotEscapeTheTimer()
    {
        using var dir = TestTempDir.Create("hostlog");
        var clock = new FailingClock();
        using var log = new BoundedLineLog(Path.Combine(dir.Path, "ptyhost.log"), "ptyhost 1", Files, Days, clock);
        clock.Fails = true;

        clock.Advance(TimeSpan.FromDays(2));

        Assert.True(clock.Asked > 0);
    }
}
