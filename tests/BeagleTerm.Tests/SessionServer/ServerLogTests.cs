using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

// Namespace matches the folder's existing convention (ClientDispatchSchedulerTests et al):
// BeagleTerm.Tests.SessionServer would shadow the real BeagleTerm.SessionServer namespace.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon log used to be one shared file that every daemon start truncated, so a second
/// <c>BEAGLETERM_INSTANCE</c> (the isolated E2E backend) erased the log of the daemon a user
/// was about to send in, and nothing ever bounded its size. These pin the two pure pieces:
/// which file an instance writes, and when a file is rotated.
/// </summary>
public class ServerLogTests
{
    private static readonly string Home = Path.GetFullPath("/work/beagle-home"); // only a name: never created

    /// <summary>
    /// The daemon's rule on a host that configures nothing: not Windows, whose rule is in DiagnosticLogLocationTests. This test host points BEAGLE_LOG_DIR at its
    /// own root, so the default rule is asked of unconfigured settings; <see cref="ServerLog.ResolveLogPath"/>
    /// asks the same rule of the process's own (<c>TheDaemonAsksTheRuleOfItsOwnSettings</c>).
    /// </summary>
    private static string Resolve(string? overridePath, string? instance, string home) =>
        BeagleTermPaths.ServerLogPathFor(overridePath, instance, home, TestPathSettingsIsolation.Unconfigured(home), windowsLogRoot: null);

    [Fact]
    public void TheDaemonAsksTheRuleOfItsOwnSettings()
    {
        foreach (var instance in new[] { null, "default", "e2e" })
            Assert.Equal(BeagleTermPaths.ServerLogPathFor(null, instance, Home, PathSettings.Current),
                ServerLog.ResolveLogPath(null, instance, Home));
    }

    [Fact]
    public void TheDefaultInstanceKeepsTheHistoricalPath()
    {
        var historical = Path.Combine(Home, ".beagle-term", "server.log");
        Assert.Equal(historical, Resolve(null, null, Home));
        Assert.Equal(historical, Resolve(null, "", Home));
        Assert.Equal(historical, Resolve(null, BeagleTermPaths.DefaultInstance, Home));
    }

    /// <summary>
    /// A named instance logs inside its OWN server directory. It used to write
    /// <c>~/.beagle-term/server-&lt;name&gt;.log</c> — inside the default instance's directory, which a
    /// default-instance WSL redeploy replaces whole, taking the named instance's log with it.
    /// </summary>
    [Fact]
    public void ANamedInstanceLogsInItsOwnServerDirectory_NotTheDefaultInstances()
    {
        var e2e = Resolve(null, "e2e", Home);

        Assert.Equal(Path.Combine(Home, ".beagle-term-e2e", "server.log"), e2e);
        Assert.NotEqual(Path.Combine(Home, ".beagle-term"), Path.GetDirectoryName(e2e));
        Assert.NotEqual(e2e, Resolve(null, "work", Home));
    }

    [Fact]
    public void TheDaemonsDirectoryIsTheOneTheHostLayoutDeploysInto()
    {
        // The daemon computes its own path; host scripts get theirs from RemoteHostLayout. Both
        // come from BeagleTermPaths.ServerDirNameFor, so they name the same file.
        foreach (var instance in new[] { "default", "e2e", "dev" })
        {
            var layout = BeagleTerm.Pty.Transport.RemoteHostLayout.For(instance);
            Assert.Equal(
                Path.Combine(Home, layout.ServerDirName, "server.log"),
                Resolve(null, instance, Home));
            Assert.Equal($"$HOME/{layout.ServerDirName}/server.log", layout.ServerLogPath);
        }
    }

    [Fact]
    public void TheInstanceNameIsNormalisedBeforeItBecomesAPath()
    {
        // The same normalisation BeagleTermPaths applies to the data directory and socket, so
        // a caller-supplied name cannot pick a path.
        Assert.Equal(Path.Combine(Home, ".beagle-term-a-b", "server.log"), Resolve(null, "../A/B", Home));
    }

    [Fact]
    public void ASmallFileIsNotRotated()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        File.WriteAllText(path, "short");

        Assert.False(LogFiles.RotateIfOversized(path, maxBytes: 1024));
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".1"));
    }

    [Fact]
    public void AMissingFileIsNotRotated()
    {
        using var dir = TestTempDir.Create("serverlog");
        Assert.False(LogFiles.RotateIfOversized(Path.Combine(dir.Path, "server.log"), maxBytes: 1));
    }

    // ---- log path override --------------------------------------------------------------------

    [Fact]
    public void TheTestHostPointsTheLogAwayFromTheDevelopersRealFile()
    {
        // The module initializer must have set this before any test ran; otherwise every test
        // that touches the daemon writes a start banner into ~/.beagle-term/server.log.
        Assert.Equal(TestServerLogIsolation.PathOverrideEnvVar, ServerLog.PathOverrideEnvVar);
        var configured = Environment.GetEnvironmentVariable(ServerLog.PathOverrideEnvVar);
        Assert.False(string.IsNullOrWhiteSpace(configured));
        Assert.DoesNotContain(".beagle-term", configured);
    }

    [Fact]
    public void ResolveLogPath_UsesTheOverrideWhenSet_AndTheInstanceFileOtherwise()
    {
        var home = Home;

        Assert.Equal(
            Path.Combine(home, ".beagle-term", "server.log"),
            Resolve(null, null, home));
        Assert.Equal(
            Path.Combine(home, ".beagle-term-e2e", "server.log"),
            Resolve("  ", "e2e", home));

        var overridePath = Path.GetFullPath("/work/elsewhere/daemon.log");
        Assert.Equal(Path.GetFullPath(overridePath), Resolve(overridePath, "e2e", home));
    }

    // ---- rotation backoff ----------------------------------------------------------------------

    [Fact]
    public void RotateBackoff_AllowsTheFirstAttempt()
    {
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);
        Assert.True(backoff.ShouldAttempt(DateTime.UtcNow, position: 5000));
        Assert.False(backoff.IsBackingOff);
    }

    [Fact]
    public void RotateBackoff_DoesNotRetryOnTheNextLineAfterAFailure()
    {
        // The defect: an oversized file held by another process failed File.Move on EVERY log
        // line. After a failure the very next line must not try again.
        var t0 = new DateTime(2026, 9, 2, 12, 0, 0, DateTimeKind.Utc);
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);

        Assert.True(backoff.RecordFailure(t0, position: 5000), "the first failure is recorded once");
        Assert.True(backoff.IsBackingOff);
        Assert.False(backoff.ShouldAttempt(t0.AddMilliseconds(1), position: 5080));
        Assert.False(backoff.ShouldAttempt(t0.AddSeconds(59), position: 5900));
    }

    [Fact]
    public void RotateBackoff_RetriesAfterTheCooldown_OrAfterEnoughGrowth()
    {
        var t0 = new DateTime(2026, 9, 2, 12, 0, 0, DateTimeKind.Utc);
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);
        backoff.RecordFailure(t0, position: 5000);

        Assert.True(backoff.ShouldAttempt(t0.AddSeconds(60), position: 5001), "cooldown elapsed");
        Assert.True(backoff.ShouldAttempt(t0.AddSeconds(1), position: 6000), "grew by the threshold");
    }

    [Fact]
    public void RotateBackoff_RecordsOnlyTheFirstFailureOfAStreak_AndResetsOnSuccess()
    {
        var t0 = new DateTime(2026, 9, 2, 12, 0, 0, DateTimeKind.Utc);
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);

        Assert.True(backoff.RecordFailure(t0, 5000));
        Assert.False(backoff.RecordFailure(t0.AddSeconds(61), 5001), "a repeat failure is not news");

        backoff.RecordSuccess();
        Assert.False(backoff.IsBackingOff);
        Assert.True(backoff.RecordFailure(t0.AddSeconds(200), 9000), "after a success the next failure is news again");
    }

    [Fact]
    public void AnOversizedFileBecomesTheBackup_ReplacingThePreviousOne()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        File.WriteAllText(path + ".1", "old backup");
        File.WriteAllText(path, new string('x', 64));

        Assert.True(LogFiles.RotateIfOversized(path, maxBytes: 64));

        Assert.False(File.Exists(path), "the current file moves aside so a fresh one starts");
        Assert.Equal(new string('x', 64), File.ReadAllText(path + ".1"));
    }

    // ---- the history bound ---------------------------------------------------------------
    // The daemon kept ONE 5 MB backup. On a busy host that was 27 minutes of history, so a
    // latency question about the previous hour had nothing to read. The bound is now several
    // numbered backups to a fixed, stated total.

    [Fact]
    public void TheDefaultBoundHoldsDaysOfHistory_NotMinutes()
    {
        // Measured on a busy hub: ~10-30 MB a day at normal volume, 5 MB in 27 minutes at a peak.
        Assert.True(LogFiles.DefaultFiles >= 10, $"files={LogFiles.DefaultFiles}");
        Assert.True(ServerLog.BoundBytes(LogFiles.DefaultFiles) >= 100L * 1024 * 1024,
            $"bound={ServerLog.BoundBytes(LogFiles.DefaultFiles)}");
        Assert.Equal(LogFiles.DefaultFiles * LogFiles.MaxBytes, ServerLog.BoundBytes(LogFiles.DefaultFiles));
    }

    [Theory]
    [InlineData(null, LogFiles.DefaultFiles)]
    [InlineData("", LogFiles.DefaultFiles)]
    [InlineData("junk", LogFiles.DefaultFiles)]
    [InlineData("0", LogFiles.MinFiles)]
    [InlineData("1", LogFiles.MinFiles)]
    [InlineData("25", 25)]
    [InlineData("100000", LogFiles.MaxFiles)]
    public void TheFileCountComesFromItsVariable_ClampedToItsLimits(string? raw, int expected)
        => Assert.Equal(expected, LogFiles.ParseFiles(raw));

    [Fact]
    public void ARotationShiftsEveryBackup_AndDropsOnlyTheOldest()
    {
        var dir = TestTemp.CreateSubdirectory("serverlog-");
        try
        {
            var path = Path.Combine(dir.FullName, "server.log");
            File.WriteAllText(path + ".3", "oldest");
            File.WriteAllText(path + ".2", "older");
            File.WriteAllText(path + ".1", "old");
            File.WriteAllText(path, new string('x', 64));

            var rotation = LogFiles.RotateKeeping(path, maxBytes: 64, backups: 3);

            Assert.True(rotation.Rotated);
            Assert.False(File.Exists(path));
            Assert.Equal(new string('x', 64), File.ReadAllText(path + ".1"));
            Assert.Equal("old", File.ReadAllText(path + ".2"));
            Assert.Equal("older", File.ReadAllText(path + ".3"));
            Assert.False(File.Exists(path + ".4"), "nothing past the bound is kept");
            Assert.Equal(["server.log.3"], rotation.Removed);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void BackupsBeyondALoweredBoundAreRemovedAtTheNextRotation()
    {
        var dir = TestTemp.CreateSubdirectory("serverlog-");
        try
        {
            var path = Path.Combine(dir.FullName, "server.log");
            for (var i = 1; i <= 6; i++) File.WriteAllText($"{path}.{i}", $"b{i}");
            File.WriteAllText(path + ".notanumber", "unrelated");
            File.WriteAllText(path, new string('x', 64));

            var rotation = LogFiles.RotateKeeping(path, maxBytes: 64, backups: 2);

            Assert.Equal(new string('x', 64), File.ReadAllText(path + ".1"));
            Assert.Equal("b1", File.ReadAllText(path + ".2"));
            for (var i = 3; i <= 7; i++) Assert.False(File.Exists($"{path}.{i}"), $".{i} is past the bound");
            Assert.True(File.Exists(path + ".notanumber"), "only numbered backups of this log are its history");
            Assert.Equal(["server.log.2", "server.log.3", "server.log.4", "server.log.5", "server.log.6"], rotation.Removed);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ARotationThatKeepsFailing_CostsNoBackup()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        var full = new string('x', 64);
        File.WriteAllText(path, full);
        File.WriteAllText(path + ".2", "older");
        File.WriteAllText(path + ".3", "oldest");
        Directory.CreateDirectory(path + ".1"); // refuses the move to it, on every system

        // The first try gets the file aside; the rest find it there and leave the next one alone.
        Assert.True(LogFiles.RotateKeeping(path, maxBytes: 64, backups: 3).Rotated);
        File.WriteAllText(path, full + "next");
        for (var i = 0; i < 5; i++)
            Assert.ThrowsAny<Exception>(() => LogFiles.RotateKeeping(path, maxBytes: 64, backups: 3));
        Assert.Equal("older", File.ReadAllText(path + ".2"));
        Assert.Equal("oldest", File.ReadAllText(path + ".3"));

        Directory.Delete(path + ".1");
        Assert.True(LogFiles.RotateKeeping(path, maxBytes: 64, backups: 3).Rotated);
        Assert.Equal(full + "next", File.ReadAllText(path + ".1"));
        Assert.Equal(full, File.ReadAllText(path + ".2"));
        Assert.Equal("older", File.ReadAllText(path + ".3"));
        Assert.False(File.Exists(path + ".0"));
    }

    [Fact]
    public void AFileAnotherProgramHolds_CostsNoBackupOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be moved
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        File.WriteAllText(path, new string('x', 64));
        for (var i = 1; i <= 3; i++) File.WriteAllText($"{path}.{i}", $"b{i}");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            for (var i = 0; i < 5; i++)
                Assert.ThrowsAny<IOException>(() => LogFiles.RotateKeeping(path, maxBytes: 64, backups: 3));

        for (var i = 1; i <= 3; i++) Assert.Equal($"b{i}", File.ReadAllText($"{path}.{i}"));
    }

    [Fact]
    public void ASmallFileIsNotRotatedByTheBoundedRotationEither()
    {
        var dir = TestTemp.CreateSubdirectory("serverlog-");
        try
        {
            var path = Path.Combine(dir.FullName, "server.log");
            File.WriteAllText(path + ".1", "old");
            File.WriteAllText(path, "small");
            var rotation = LogFiles.RotateKeeping(path, maxBytes: 1024, backups: 3);
            Assert.False(rotation.Rotated);
            Assert.Empty(rotation.Removed);
            Assert.Equal("old", File.ReadAllText(path + ".1"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ARotationIsWrittenDown_NamingWhatMovedWhatWentAndTheBound()
    {
        var note = ServerLog.RotationNote("server.log", 10_485_800, backups: 9, removed: ["server.log.9"],
            boundBytes: 100L * 1024 * 1024);
        Assert.Contains("server.log", note);
        Assert.Contains("server.log.1", note);
        Assert.Contains("removed server.log.9", note);
        Assert.Contains("100 MB", note);
        Assert.Contains(LogFiles.FilesEnvVar, note);

        var first = ServerLog.RotationNote("server.log", 10_485_800, backups: 9, removed: [], boundBytes: 100L * 1024 * 1024);
        Assert.DoesNotContain("removed", first);
    }

    [Fact]
    public void TheStartBannerStatesTheBound()
    {
        var bound = ServerLog.BoundDescription(10, days: 21);
        Assert.Contains("21 days", bound);
        Assert.Contains(LogFiles.DaysEnvVar, bound);
        Assert.Contains("10 files", bound);
        Assert.Contains("100 MB", bound);
        Assert.Contains(LogFiles.FilesEnvVar, bound);
    }

    [Theory]
    [InlineData(null, 21)]
    [InlineData("", 21)]
    [InlineData("soon", 21)]
    [InlineData("-3", 21)]
    [InlineData("0", 1)]
    [InlineData(" 40 ", 40)]
    [InlineData("9999", 365)]
    public void TheDaysComeFromTheirVariable_ClampedToTheirLimits(string? raw, int expected) =>
        Assert.Equal(expected, LogFiles.ParseDays(raw));

    [Fact]
    public void OnlyThisLogsBackupsPastTheAgeAreRemoved()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        var now = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        void Make(string name, double daysAgo)
        {
            File.WriteAllText(Path.Combine(dir.Path, name), name);
            File.SetLastWriteTimeUtc(Path.Combine(dir.Path, name), now.AddDays(-daysAgo));
        }
        Make("server.log", 90); // the current file, however old
        Make("server.log.1", 20.9);
        Make("server.log.2", 21.1);
        Make("server.log.12", 60);
        Make("server.log.old", 90);
        Make("server-e2e.log", 90);
        Make("server.log.2.gz", 90);

        Assert.Equal(["server.log.2", "server.log.12"], LogFiles.RemoveExpired(path, days: 21, now));
        Assert.Equal(["server-e2e.log", "server.log", "server.log.1", "server.log.2.gz", "server.log.old"],
            Directory.GetFiles(dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(LogFiles.RemoveExpired(path, days: 21, now));
    }

    [Fact]
    public void AFileSaysWhenItBegan_InItsBannerOrItsRotationNote()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        Assert.Null(LogFiles.BeganAt(path));

        File.WriteAllText(path, "=== session-server started 2026-05-01T08:09:10.1234567Z pid=1 ===\n=== session-server started 2026-06-01T00:00:00Z pid=2 ===\n");
        Assert.Equal(new DateTime(2026, 5, 1, 8, 9, 10, DateTimeKind.Utc), LogFiles.BeganAt(path)!.Value, TimeSpan.FromSeconds(1));

        var before = DateTime.UtcNow;
        File.WriteAllText(path, ServerLog.RotationNote("server.log", 5, backups: 9, removed: [], boundBytes: 100));
        Assert.True(LogFiles.BeganAt(path) >= before.AddSeconds(-1));

        // An older build's note had the time of day only: its age is unknown, never guessed from a later line.
        File.WriteAllText(path, "[08:09:10.123] [Rotate] server.log reached 5 bytes\n=== session-server started 2026-06-01T00:00:00Z ===\n");
        Assert.Null(LogFiles.BeganAt(path));
    }

    [Fact]
    public void AQuietLogIsRotatedAfterSixDays_AndItsLinesAreGoneWithinFourWeeks()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);
        var start = DateTime.UtcNow;
        File.WriteAllText(path, $"=== session-server started {start:O} ===\nfirst days\n");

        StreamWriter? Check(double day, StreamWriter? writer) =>
            ServerLog.KeepWithinAge(path, writer, backoff, start.AddDays(day), files: 10, days: 21);

        var writer = Check(5.9, ServerLog.Open(path));
        Assert.False(File.Exists(path + ".1"));

        writer = Check(6.1, writer);
        Assert.Contains("first days", File.ReadAllText(path + ".1"));
        ServerLog.WriteLine(writer!, "later days\n");
        writer!.Dispose();
        Assert.DoesNotContain("first days", File.ReadAllText(path));
        // The fresh file began now, on this machine's clock: set back, so only the backup's age is at stake below.
        File.SetLastWriteTimeUtc(path + ".1", start.AddDays(6.25));
        File.WriteAllText(path, $"[{start.AddDays(27):O}] [Rotate]\nlater days\n");

        Check(27.2, null)?.Dispose();
        Assert.True(File.Exists(path + ".1"));
        Check(27.5, null)?.Dispose();
        Assert.False(File.Exists(path + ".1"));
        var log = File.ReadAllText(path);
        Assert.Contains("later days", log);
        Assert.Contains("removed server.log.1: last written more than 21 days ago", log);
        Assert.Contains(LogFiles.DaysEnvVar, log);
    }

    [Fact]
    public void AFileThatDoesNotSayWhenItBegan_EndsAtTheFirstCheck_Once()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);
        var now = DateTime.UtcNow;
        void Check(double day = 0) =>
            ServerLog.KeepWithinAge(path, null, backoff, now.AddDays(day), files: 10, days: 21)?.Dispose();

        Check(); // no file, then an empty one: nothing to end
        Check();
        Assert.False(File.Exists(path + ".1"));

        File.WriteAllText(path, "[08:09:10.123] [Rotate] server.log reached 5 bytes\nundated\n");
        Check();
        Assert.Contains("undated", File.ReadAllText(path + ".1"));
        Assert.NotNull(LogFiles.BeganAt(path));

        Check(); // the new file has its date and stays
        Assert.False(File.Exists(path + ".2"));
        Check(day: 22);
        Assert.DoesNotContain("undated", string.Concat(Directory.GetFiles(dir.Path, "server.log*").Select(File.ReadAllText)));
    }

    [Fact]
    public void WhileAnotherDaemonMovesTheFiles_NothingIsMovedOrRemoved_AndTheLogGoesOn()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);
        var now = DateTime.UtcNow;
        File.WriteAllText(path, $"=== session-server started {now.AddDays(-30):O} ===\n");
        File.WriteAllText(path + ".1", "old");
        File.SetLastWriteTimeUtc(path + ".1", now.AddDays(-30));

        using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            using var writer = ServerLog.KeepWithinAge(path, ServerLog.Open(path), backoff, now, files: 10, days: 21);
            ServerLog.WriteLine(writer!, "goes on\n");
        }
        Assert.Equal("old", File.ReadAllText(path + ".1"));
        Assert.Contains("could not finish", File.ReadAllText(path));
        Assert.Contains("goes on", File.ReadAllText(path));

        ServerLog.KeepWithinAge(path, null, backoff, now, files: 10, days: 21)?.Dispose();
        Assert.Contains("goes on", File.ReadAllText(path + ".1"));
        Assert.False(File.Exists(path + ".2"), "the old one was past its days");
    }

    [Fact]
    public void AStartThatFindsTheFilesHeld_LeavesTheUndatedFileToTheNextCheck_NotForGood()
    {
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);
        var now = DateTime.UtcNow;
        void Check(double hours) =>
            ServerLog.KeepWithinAge(path, null, backoff, now.AddHours(hours), files: 10, days: 21)?.Dispose();
        File.WriteAllText(path, "[08:09:10.123] [Rotate] server.log reached 5 bytes\nundated\n");

        using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Check(0);
        Assert.False(File.Exists(path + ".1"));

        Check(6);
        Assert.Contains("undated", File.ReadAllText(path + ".1"));
        Assert.DoesNotContain("undated", File.ReadAllText(path));
    }

    [Fact]
    public void AFailedStartupRotationStillOpensTheLog()
    {
        // The startup rotation used to share the static constructor's try with path resolution,
        // so a File.Move refused by another handle (Windows: a tail, an editor, a second daemon)
        // nulled LogPath and silenced the daemon for its whole life. On Windows the holder below
        // makes the move fail; elsewhere the rename succeeds under an open handle. Either way
        // the daemon must come out of startup with a writer and the failure only in the backoff.
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        // Sized, not filled: SetLength gets an oversized file without allocating 5 MB.
        using (var seed = new FileStream(path, FileMode.Create, FileAccess.Write))
            seed.SetLength(LogFiles.MaxBytes + 1);

        using var holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromSeconds(60), growth: 1000);

        using var writer = ServerLog.OpenForStartup(path, backoff, DateTime.UtcNow);

        Assert.NotNull(writer);
        ServerLog.WriteLine(writer!, "after-startup\n");
        writer.Dispose();
        Assert.Contains("after-startup", File.ReadAllText(path));
        if (OperatingSystem.IsWindows())
            Assert.True(backoff.IsBackingOff, "the refused move is recorded, not fatal");
    }

    [Fact]
    public void TwoLongLivedWritersOnOneFileDoNotOverwriteEachOther()
    {
        // FileMode.Append on Windows seeks once at open and then writes at a tracked position,
        // so two daemons of the same instance (the E2E restart overlap) clobbered each other's
        // lines. WriteLine re-seeks to the end before every write.
        using var dir = TestTempDir.Create("serverlog");
        var path = Path.Combine(dir.Path, "server.log");
        using (var a = ServerLog.Open(path))
        using (var b = ServerLog.Open(path))
        {
            ServerLog.WriteLine(a, "a-1\n");
            ServerLog.WriteLine(b, "b-1\n");
            ServerLog.WriteLine(a, "a-2\n");
            ServerLog.WriteLine(b, "b-2\n");
        }

        var lines = File.ReadAllLines(path);
        Assert.Equal(new[] { "a-1", "b-1", "a-2", "b-2" }, lines);
    }
}
