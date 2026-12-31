using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// What a start does with a database it cannot use as it is. The worst outcome is a healthy file moved aside, so every
/// cause but damage is checked to leave the folder as it was.
/// </summary>
public sealed class SessionStoreOpenerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 5, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly TestTempDir _dir = TestTempDir.Create("opener");
    private readonly List<string> _log = [];
    private string Db => _dir.File("desktops.db");

    public void Dispose() => _dir.Dispose();

    private (SessionStore Store, StoreRecovery? Recovered) Open(Func<IDisposable?>? mayMove = null) =>
        SessionStoreOpener.Open(Db, "saved desktops", mayMove, _log.Add);

    private StoreUnavailableException Refused(Func<IDisposable?>? mayMove = null) =>
        Assert.Throws<StoreUnavailableException>(() => Open(mayMove));

    private void Make(params string[] desktops)
    {
        if (!File.Exists(Db)) TempStore.Migrated(Db);
        using var store = new SessionStore(Db);
        foreach (var name in desktops) store.UpsertDesktop(new Desktop { Id = name, Name = name, CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime });
    }

    private void Copy(DateTimeOffset at) => Assert.Equal(StoreCopies.Outcome.Copied, StoreCopies.TakeIfDue(Db, at, _log.Add));

    /// <summary>Every page after the first is noise: the header is a database's, the content is not.</summary>
    private static void DamagePages(string file)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Write);
        f.Position = 4096;
        f.Write([.. Enumerable.Repeat((byte)0xA5, (int)f.Length - 4096)]);
    }

    private static string[] Names(SessionStore store) => [.. store.GetAllDesktops().Select(d => d.Name).Order()];

    private string[] Files() => [.. Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).Where(f => !f.EndsWith(".use")).Order()];

    private void Sql(string sql, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        using var db = StoreCheck.Connect(Db, mode);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void AHealthyFile_AndAMissingOne_AreJustOpened()
    {
        var (first, recovered) = Open(() => throw new InvalidOperationException("nothing to move"));
        using (first) Assert.Null(recovered);
        Make("work");
        var (store, again) = Open(() => throw new InvalidOperationException("nothing to move"));
        using (store) Assert.Equal(["work"], Names(store));
        Assert.Null(again);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADamagedFile_IsKept_AndTheNewestGoodCopyTakesItsPlace(bool header)
    {
        Make("old");
        Copy(Now.AddDays(-2));
        Make("newer");
        Copy(Now.AddDays(-1));
        Make("lost");
        if (header) File.WriteAllBytes(Db, [.. Enumerable.Repeat((byte)0x5A, 32 * 1024)]);
        else DamagePages(Db);
        var damaged = File.ReadAllBytes(Db);

        var (store, recovered) = Open();
        using (store) Assert.Equal(["newer", "old"], Names(store));

        Assert.NotNull(recovered);
        Assert.Equal(Now.AddDays(-1), recovered.CopyTakenAt);
        Assert.Equal(damaged, File.ReadAllBytes(recovered.DamagedFile));
        Assert.StartsWith(Db + ".damaged-", recovered.DamagedFile);
    }

    [Fact]
    public void ACopyThatIsDamagedToo_IsPassedOver_AndWithNoneTheStoreStartsNew()
    {
        Make("a");
        Copy(Now.AddDays(-2));
        Make("b");
        Copy(Now.AddDays(-1));
        DamagePages(StoreCopies.NewestFirst(Db)[0]);
        DamagePages(Db);
        var (store, recovered) = Open();
        using (store) Assert.Equal(["a"], Names(store));
        recovered!.Told();

        foreach (var copy in StoreCopies.NewestFirst(Db)) DamagePages(copy);
        DamagePages(Db);
        var (empty, second) = Open();
        using (empty) Assert.Empty(Names(empty));
        Assert.Null(second!.CopyTakenAt);
        Assert.NotEqual(recovered.DamagedFile, second.DamagedFile);
        Assert.True(File.Exists(recovered.DamagedFile));
    }

    [Fact]
    public void ItsWalGoesWithIt()
    {
        Make("a");
        DamagePages(Db);
        File.WriteAllText(Db + "-wal", "wal");
        File.WriteAllText(Db + "-shm", "shm");
        var (store, recovered) = Open();
        store.Dispose();
        Assert.Equal("wal", File.ReadAllText(recovered!.DamagedFile + "-wal"));
        Assert.True(File.Exists(recovered.DamagedFile + "-shm"));
    }

    [Fact]
    public void UntilTheUserIsTold_EveryStartSaysItAgain()
    {
        Make("a");
        DamagePages(Db);
        var (first, recovered) = Open();
        first.Dispose();
        var (second, again) = Open();
        second.Dispose();
        Assert.Equal(recovered!.DamagedFile, again!.DamagedFile);
        again.Told();
        var (third, none) = Open();
        third.Dispose();
        Assert.Null(none);
    }

    [Theory]
    [InlineData("no copy, wal left")]
    [InlineData("nothing moved")]
    [InlineData("file moved")]
    [InlineData("file moved, stage lost")]
    [InlineData("all moved, copy not placed")]
    public void AMoveThatWasCutOff_IsFinishedByTheNextStart(string at)
    {
        Make("kept");
        Copy(Now);
        var copy = StoreCopies.NewestFirst(Db)[0];
        DamagePages(Db);
        File.WriteAllText(Db + "-wal", "wal");
        var aside = Db + ".damaged-x";
        File.WriteAllText(Db + ".recovering", System.Text.Json.JsonSerializer.Serialize(new { Damaged = aside, Copy = at.StartsWith("no copy") ? null : copy }));
        if (at is not ("file moved, stage lost" or "no copy, wal left")) File.Copy(copy, Db + ".restoring");
        else File.WriteAllText(Db + ".restoring.part", "half a copy");
        if (at != "nothing moved") File.Move(Db, aside);
        if (at.StartsWith("all")) File.Move(Db + "-wal", aside + "-wal");
        if (at.StartsWith("no copy")) File.Delete(copy);

        var (store, recovered) = Open();
        var none = at.StartsWith("no copy");
        string[] desktops = none ? [] : ["kept"];
        using (store) Assert.Equal(desktops, Names(store));
        Assert.Equal(none ? (DateTimeOffset?)null : Now, recovered!.CopyTakenAt);
        Assert.True(File.Exists(recovered.DamagedFile));
        Assert.True(File.Exists(recovered.DamagedFile + "-wal"));
        Assert.DoesNotContain(Files(), f => f.Contains(".restoring"));
    }

    [Fact]
    public void NobodyMovesAFileThatIsInUse_OrWithoutTheRightTo()
    {
        Make("a");
        DamagePages(Db);
        var before = File.ReadAllBytes(Db);

        // A live upgrade's donor, or a second window, that opened it while it was still good.
        using (StoreHold.Share(Db))
        {
            var used = Refused();
            Assert.Equal(StoreFaultCause.Damaged, used.Cause);
            Assert.True(used.CanPass);
            Assert.Contains(Db, used.Message);
        }
        Assert.Equal(StoreFaultCause.Damaged, Refused(() => null).Cause);
        Assert.Throws<TimeZoneNotFoundException>(() => Open(() => throw new TimeZoneNotFoundException("the caller's own")));

        Assert.Equal(before, File.ReadAllBytes(Db));
        Assert.Equal(["desktops.db"], Files().Where(f => !f.EndsWith("-wal") && !f.EndsWith("-shm")));
    }

    [Fact]
    public void WhileAnotherMovesIt_ItIsLocked_NotDamagedAndNotNew()
    {
        using (StoreHold.Alone(Db)) Assert.Equal(StoreFaultCause.Locked, Refused().Cause);
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public void OneAnotherProgramHolds_IsLocked_AndLeftAlone()
    {
        Make("a");
        using (var other = StoreCheck.Connect(Db, SqliteOpenMode.ReadWrite))
        {
            using var cmd = other.CreateCommand();
            cmd.CommandText = "BEGIN IMMEDIATE";
            cmd.ExecuteNonQuery();
            var locked = Refused(() => throw new InvalidOperationException("must not be asked"));
            Assert.Equal(StoreFaultCause.Locked, locked.Cause);
            Assert.True(locked.CanPass);
            Assert.Contains("another program is using the file", locked.Message);
        }
        var (store, recovered) = Open();
        using (store) Assert.Equal(["a"], Names(store));
        Assert.Null(recovered);
    }

    [SkippableFact]
    public void OnWindows_AFileOpenedByAnotherProgram_IsLocked()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only Windows refuses to open a file someone else has open");
        Make("a");
        using (new FileStream(Db, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(StoreFaultCause.Locked, Refused(() => throw new InvalidOperationException("must not be asked")).Cause);
        Open().Store.Dispose();
    }

    [SkippableFact]
    public void OnWindows_ADamagedFileSomeoneHasOpen_StaysWhereItIs()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Unix moves an open file");
        Make("a");
        DamagePages(Db);
        // Reading and writing are shared, removing is not: a backup or security program, or a server from before the hold.
        using (new FileStream(Db, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) Assert.True(Refused().CanPass);
        Assert.True(File.Exists(Db));
        var (store, recovered) = Open();
        store.Dispose();
        Assert.NotNull(recovered);
    }

    [SkippableFact]
    public void AFolderOrFileThatMayNotBeWritten_IsSaid_AndLeftAlone()
    {
        Skip.If(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "a mode does not stop this user");
        if (OperatingSystem.IsWindows()) return;
        Make("a");
        var folder = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var refused = Refused(() => throw new InvalidOperationException("must not be asked"));
            Assert.Equal(StoreFaultCause.NotWritable, refused.Cause);
            Assert.Contains(_dir.Path, refused.Message);
        }
        finally { File.SetUnixFileMode(_dir, folder); }

        File.SetUnixFileMode(Db, UnixFileMode.UserRead);
        Assert.Equal(StoreFaultCause.NotWritable, Refused().Cause);
        File.SetUnixFileMode(Db, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var (store, _) = Open();
        using (store) Assert.Equal(["a"], Names(store));
    }

    [Fact]
    public void ANewerBuildsFile_IsNeverDamaged()
    {
        Make("a");
        Sql("INSERT INTO schema_version (version, applied_at) VALUES (9999, 'x')");
        var newer = Refused();
        Assert.Equal(StoreFaultCause.SchemaTooNew, newer.Cause);
        Assert.False(newer.CanPass);
        Assert.True(SessionStoreSchemaTooNewException.TryParse(newer.Message, out var stored, out _));
        Assert.Equal(9999, stored);

        // A table this SQLite cannot read: code 11, "malformed database schema", as damage has.
        Sql("PRAGMA writable_schema = ON; UPDATE sqlite_master SET sql = 'CREATE TABLE desktops(id) SOMEDAY' WHERE name = 'desktops'");
        var unread = Refused();
        Assert.Equal(StoreFaultCause.Other, unread.Cause);
        Assert.DoesNotContain(Files(), f => f.Contains(".damaged-"));
    }

    [Fact]
    public void RowsThatBreakATablesOwnRules_AreNoDamage()
    {
        Make("a");
        Sql("CREATE TABLE strictish (n TEXT NOT NULL); PRAGMA writable_schema = ON; INSERT INTO strictish VALUES ('x')");
        Sql("PRAGMA writable_schema = ON; UPDATE sqlite_master SET sql = 'CREATE TABLE strictish (n TEXT NOT NULL CHECK (n = ''y''))' WHERE name = 'strictish'");
        Open().Store.Dispose();
    }

    [Theory] // Simulated: SQLite's own codes, not a disk that is full.
    [InlineData(13, StoreFaultCause.DiskFull)]
    [InlineData(8, StoreFaultCause.NotWritable)]
    [InlineData(5, StoreFaultCause.Locked)]
    [InlineData(10, StoreFaultCause.Other)]
    [InlineData(1, StoreFaultCause.Other)]
    public void ACode_IsRead(int code, StoreFaultCause cause)
    {
        var ex = new SqliteException("x", code);
        Assert.Equal(cause, StoreFault.CauseOf(ex, Db));
        var said = new StoreUnavailableException(cause, Db, "saved desktops", ex);
        Assert.Contains("saved desktops", said.Message);
        Assert.True(StoreUnavailableException.TryParse($"log: {said.LogTag} x", out var read));
        Assert.Equal(cause, read);
    }

    [Fact]
    public void TheProblemLine_IsReadBack_AndNothingElseIs()
    {
        var line = StoreProblemLine.Write("can't open C:\\Users\\Zoë\\x.db\nsecond");
        Assert.DoesNotContain('\n', line);
        Assert.All(line, c => Assert.True(char.IsAscii(c)));
        Assert.Equal("can't open C:\\Users\\Zoë\\x.db\nsecond", StoreProblemLine.Read(line));
        Assert.Null(StoreProblemLine.Read("/run/user/1000/local-server.sock"));
        Assert.Null(StoreProblemLine.Read("store-problem: nonsense"));
        Assert.Null(StoreProblemLine.Read(null));
    }

    [Fact]
    public void Copies_AreDaily_TheNewestThree_AndHoldWhatIsStillInTheWal()
    {
        Make();
        using var live = new SessionStore(Db);
        for (var day = 0; day < 5; day++)
        {
            live.UpsertDesktop(new Desktop { Id = $"d{day}", Name = $"d{day}", CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime });
            Copy(Now.AddDays(day));
            Assert.Equal(StoreCopies.Outcome.NotDue, StoreCopies.TakeIfDue(Db, Now.AddDays(day).AddHours(23), _log.Add));
        }
        Assert.True(new FileInfo(Db + "-wal").Length > 0);
        var copies = StoreCopies.NewestFirst(Db);
        Assert.Equal([Now.AddDays(4), Now.AddDays(3), Now.AddDays(2)], copies.Select(c => StoreCopies.TakenAt(c)!.Value));
        Assert.DoesNotContain(Files(), f => f.Contains(".copying-"));
        using var newest = new SessionStore(copies[0]);
        Assert.Contains("d4", Names(newest));
    }

    [Fact]
    public void AnOlderDatabase_IsCopiedBeforeItsSchemaChanges_ApartFromTheDailyCopies_AndOnlyThen()
    {
        using var old = SessionStoreFixture.AtSchemaVersion(23);
        var before = old.DbPath + ".schema-23";
        foreach (var version in new[] { 19, 20, 21 }) File.WriteAllText($"{old.DbPath}.schema-{version}", "");
        SessionStoreOpener.Open(old.DbPath, "saved desktops", null, _log.Add).Store.Dispose();
        Assert.Equal(23, Version(before));
        Assert.Equal(SessionStore.LatestSchemaVersion, Version(old.DbPath));
        Assert.False(File.Exists(old.DbPath + ".schema-19"));
        Assert.True(File.Exists(old.DbPath + ".schema-20"));

        // Days of copies in the new schema do not push it out, and no later start touches it.
        var made = File.GetLastWriteTimeUtc(before);
        for (var day = 0; day < 5; day++)
            Assert.Equal(StoreCopies.Outcome.Copied, StoreCopies.TakeIfDue(old.DbPath, Now.AddDays(day), _log.Add));
        SessionStoreOpener.Open(old.DbPath, "saved desktops", null, _log.Add).Store.Dispose();
        Assert.Equal(made, File.GetLastWriteTimeUtc(before));

        // Another process was first: what is in the file now is not what this one meant to keep.
        Assert.Equal(StoreCopies.Outcome.Failed, StoreCopies.TakeBeforeSchemaChange(old.DbPath, 23, Now, _log.Add));
        Assert.Equal(23, Version(before));

        static long Version(string file)
        {
            using var c = new SqliteConnection($"Data Source={file};Pooling=False;Mode=ReadOnly");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT MAX(version) FROM schema_version";
            return (long)cmd.ExecuteScalar()!;
        }
    }

    [Fact]
    public void ACopy_IsSkippedWhenTheDiskIsShort_AndNoGoodOneIsLostToADamagedFile()
    {
        Make("a");
        Assert.Equal(StoreCopies.Outcome.NoRoom, StoreCopies.TakeIfDue(Db, Now, _log.Add, free: () => 1024));
        Assert.Contains(_log, l => l.Contains("no copy of") && l.Contains("free"));
        Assert.Empty(StoreCopies.NewestFirst(Db));

        for (var day = 0; day < 3; day++) Copy(Now.AddDays(day));
        var good = StoreCopies.NewestFirst(Db);
        DamagePages(Db);
        Assert.Equal(StoreCopies.Outcome.SourceDamaged, StoreCopies.TakeIfDue(Db, Now.AddDays(9), _log.Add));
        Assert.Equal(good, StoreCopies.NewestFirst(Db));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("gone")]
    [InlineData("no tables")]
    [InlineData("gone, wal left")]
    public void AFileThatLostItsContent_IsReplacedByTheNewestGoodCopy_AndSaid(string how)
    {
        Make("kept");
        Copy(Now);
        File.Delete(Db);
        if (how == "empty") File.WriteAllBytes(Db, []);
        if (how == "no tables") Sql("PRAGMA user_version = 1", SqliteOpenMode.ReadWriteCreate);
        if (how == "gone, wal left") File.WriteAllText(Db + "-wal", "wal");

        var (store, recovered) = Open();
        using (store) Assert.Equal(["kept"], Names(store));
        Assert.Equal(Now, recovered!.CopyTakenAt);
        Assert.Equal(how.StartsWith("gone"), recovered.DamagedFile is null);
        recovered.Told();
        Open().Store.Dispose();
        Assert.Null(Open().Recovered);
    }

    [Fact]
    public void WithoutCopies_AnEmptyFileIsAFirstStart_AndNothingIsSaid()
    {
        File.WriteAllBytes(Db, []);
        var (store, recovered) = Open(() => throw new InvalidOperationException("nothing to move"));
        store.Dispose();
        Assert.Null(recovered);
    }

    [Fact]
    public void AStoreStartedNewInItsPlace_NeverPushesOutTheCopiesOfTheLostOne()
    {
        Make("kept");
        for (var day = 0; day < 3; day++) Copy(Now.AddDays(day));
        var good = StoreCopies.NewestFirst(Db);
        // An older build does not look for copies: it starts a new database without a word.
        File.Delete(Db);
        new SessionStore(Db).Dispose();
        for (var day = 3; day < 9; day++) Copy(Now.AddDays(day));

        var left = StoreCopies.NewestFirst(Db);
        Assert.Equal(6, left.Count);
        Assert.Equal(good, left.Skip(3));
    }

    [Fact]
    public void ACopyFromANewerBuild_IsNotPassedOver_TheUserIsToldToUpdate()
    {
        Make("old");
        Copy(Now);
        Sql("INSERT INTO schema_version (version, applied_at) VALUES (9999, 'x')");
        File.Copy(Db, Db + ".copy-20260505T120000Z");
        DamagePages(Db);
        var before = Files();

        var refused = Refused();
        Assert.Equal(StoreFaultCause.SchemaTooNew, refused.Cause);
        Assert.Contains("Update BeagleTerm", refused.Message);
        Assert.Contains(Db + ".copy-20260505T120000Z", refused.Message);
        Assert.Equal(before.Where(f => f.Contains(".copy-")), Files().Where(f => f.Contains(".copy-")));
        Assert.DoesNotContain(Files(), f => f.Contains(".damaged-") || f.Contains(".restoring") || f.Contains(".recovering"));

        // And this build's own copies do not age it out.
        File.Delete(Db);
        TempStore.Migrated(Db);
        for (var day = 2; day < 7; day++) Copy(Now.AddDays(day));
        Assert.True(File.Exists(Db + ".copy-20260505T120000Z"));
    }

    [Fact]
    public void DamageTheDailyCopyFinds_InAFileTooLargeToReadAtEachStart_IsRepairedByTheNextStart()
    {
        Make("a");
        Copy(Now);
        Sql($"CREATE TABLE big (b); INSERT INTO big VALUES (zeroblob({StoreCheck.MaxBytesAtStart + 1024 * 1024})); PRAGMA wal_checkpoint(TRUNCATE)");
        using (var f = new FileStream(Db, FileMode.Open, FileAccess.Write))
        {
            f.Position = f.Length / 2 / 4096 * 4096;
            f.Write([.. Enumerable.Repeat((byte)0xA5, 4096)]);
        }
        var (unread, none) = Open(); // nothing in opening it touches that page
        unread.Dispose();
        Assert.Null(none);

        Assert.Equal(StoreCopies.Outcome.SourceDamaged, StoreCopies.TakeIfDue(Db, Now.AddDays(2), _log.Add));
        var (store, recovered) = Open();
        using (store) Assert.Equal(["a"], Names(store));
        Assert.NotNull(recovered);
        Assert.DoesNotContain(Files(), f => f.EndsWith(".damage-found"));
    }

    [Fact]
    public void ACopyDatedInTheFuture_ComesLast_AndHoldsNoSlot()
    {
        Make("a");
        Copy(Now.AddYears(50));
        for (var day = 0; day < 3; day++) Copy(Now.AddDays(day));
        Assert.Equal([Now.AddDays(2), Now.AddDays(1), Now], StoreCopies.NewestFirst(Db).Select(c => StoreCopies.TakenAt(c)!.Value));
    }

    [Fact]
    public void WhatACutOffRepairLeft_GoesWithTheNextGoodStart()
    {
        Make("a");
        File.WriteAllText(Db + ".restoring", "x");
        File.WriteAllText(Db + ".restoring.part", "x");
        Open().Store.Dispose();
        Assert.DoesNotContain(Files(), f => f.Contains(".restoring"));
    }

    [Fact]
    public void TheWindowsFile_HeldForAMoment_IsWaitedFor()
    {
        Make("a");
        using var hold = StoreHold.Alone(Db)!;
        var retries = 0;
        // Let go by the wait itself: a timer on a busy machine can fire after the wait has given up.
        var (store, _) = BeagleTerm.App.WindowStore.Open(Db, beforeRetry: () => { retries++; hold.Dispose(); });
        using (store) Assert.Equal(["a"], Names(store));
        Assert.Equal(1, retries);
    }

    [Fact]
    public void AStoreThatFailsToOpen_LetsTheFileGo()
    {
        File.WriteAllBytes(Db, [.. Enumerable.Repeat((byte)0x5A, 8192)]);
        Assert.Throws<SqliteException>(() => new SessionStore(Db));
        using (StoreHold.Alone(Db) ?? throw new InvalidOperationException("still held")) { }
        File.Delete(Db);
        Assert.False(File.Exists(Db));
    }
}
