using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.App.Transfers;

/// <summary>Every byte is here and only the name is missing: no refusal of the rename may cost the user the download.</summary>
public sealed class FinishedDownloadTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("finished-download");
    private readonly List<string> _tried = [];
    private readonly List<TimeSpan> _waits = [];

    private string Folder => _temp.File("dl");

    public FinishedDownloadTests() => Directory.CreateDirectory(Folder);

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(Folder)) File.SetAttributes(file, FileAttributes.Normal);
        _temp.Dispose();
    }

    private static Exception Denied() => new UnauthorizedAccessException("Access to the path is denied.");

    /// <summary>A rename refused whenever <paramref name="refuse"/> says so for (try number, target), and a clock that never waits.</summary>
    private FinishedDownload.Steps Refusing(Func<int, string, Exception?> refuse, Action? whileWaiting = null) => new(
        (from, to) =>
        {
            _tried.Add(Path.GetFileName(to));
            if (refuse(_tried.Count, to) is { } ex) throw ex;
            if (Directory.Exists(from)) Directory.Move(from, to);
            else FinishedDownload.Steps.ForFile.Move(from, to);
        },
        (wait, ct) =>
        {
            _waits.Add(wait);
            whileWaiting?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

    private Task<string> Save(FinishedDownload.Steps? steps, CancellationToken ct = default) => SaveBytes("report.zip", steps, ct);

    private async Task<string> SaveBytes(string name, FinishedDownload.Steps? steps, CancellationToken ct = default)
    {
        var source = await HostFileStream.OpenAsync((_, _, _) => Task.FromResult(
            new HostFileSlice { Content = "whole"u8.ToArray(), TotalSize = 5, Version = "v1" }), 1000, CancellationToken.None);
        return await LocalFileSaver.SaveAsync(source, Folder, name, new DiskRoom(Folder, () => long.MaxValue / 4), null, ct, steps)
            .WaitAsync(TestTimeouts.Hang);
    }

    private string[] Names() => [.. Directory.EnumerateFileSystemEntries(Folder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)];

    /// <summary>A scanner holds the finished file, or the name, for a moment: the same name is tried again, not the next.</summary>
    [Fact]
    public async Task ARefusalThatPasses_IsWaitedOut_UnderTheSameName()
    {
        var saved = await Save(Refusing((attempt, _) => attempt <= 3 ? Denied() : null));

        Assert.Equal("report.zip", Path.GetFileName(saved));
        Assert.Equal("whole", await File.ReadAllTextAsync(saved));
        Assert.Equal(["report.zip", "report.zip", "report.zip", "report.zip"], _tried);
        Assert.Equal(HeldRename.Waits.Take(3), _waits);
        Assert.Equal(["report.zip"], Names());
    }

    /// <summary>Someone else got the name first, whatever error says so: the next name, without waiting and without overwriting.</summary>
    [Fact]
    public async Task ARefusalBecauseTheNameWasTaken_GoesToTheNextName_AtOnce()
    {
        var saved = await Save(Refusing((attempt, target) =>
        {
            if (attempt > 1) return null;
            File.WriteAllText(target, "theirs");
            return Denied();
        }));

        Assert.Equal("report (1).zip", Path.GetFileName(saved));
        Assert.Equal("theirs", await File.ReadAllTextAsync(Path.Combine(Folder, "report.zip")));
        Assert.Empty(_waits);
    }

    /// <summary>The name is taken while it is being waited for: that is a taken name too.</summary>
    [Fact]
    public async Task ANameTakenDuringTheWait_IsNotOverwritten()
    {
        var saved = await Save(Refusing((attempt, _) => attempt == 1 ? Denied() : null,
            () => File.WriteAllText(Path.Combine(Folder, "report.zip"), "theirs")));

        Assert.Equal("report (1).zip", Path.GetFileName(saved));
        Assert.Equal("theirs", await File.ReadAllTextAsync(Path.Combine(Folder, "report.zip")));
    }

    /// <summary>Only the wanted name is held, for good: the bytes get another name the user knows, and are told of.</summary>
    [Fact]
    public async Task ANameHeldForGood_KeepsTheFileUnderAnother()
    {
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(Refusing(
            (_, target) => Path.GetFileName(target) == "report.zip" ? Denied() : null)));

        Assert.Equal(FileDownloadFailure.Kept, ex.Reason);
        var kept = Assert.Single(Names());
        Assert.Matches(@"^report \(downloaded [0-9a-f]{8}\)\.zip$", kept);
        Assert.EndsWith(Path.Combine(Folder, kept), ex.Message);
        Assert.Contains("\"report.zip\"", ex.Message);
        Assert.Equal("whole", await File.ReadAllTextAsync(Path.Combine(Folder, kept)));
    }

    /// <summary>
    /// The finished file is held for good, or the folder takes no new name: a stated number of tries of one name,
    /// then the file stays where it is, and no later download sweeps it away as a leftover.
    /// </summary>
    [Fact]
    public async Task AFileThatCannotBeRenamedAtAll_StaysWhereItIs_AndIsNeverSweptAway()
    {
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(Refusing((_, _) => Denied())));

        Assert.Equal(FileDownloadFailure.Kept, ex.Reason);
        Assert.Equal(HeldRename.Waits, _waits);
        Assert.Equal(HeldRename.Waits.Count + 1, _tried.Count(n => n == "report.zip"));
        Assert.Equal(HeldRename.Waits.Count + 2, _tried.Count);
        var kept = Path.Combine(Folder, Assert.Single(Names()));
        Assert.Contains("report.zip", Path.GetFileName(kept));
        Assert.EndsWith(kept, ex.Message);

        Assert.True((File.GetAttributes(kept) & FileAttributes.ReadOnly) != 0);

        // Two days later, beside a part file that really is a leftover.
        var leftover = LocalFileSaver.PartPath(Folder, "old.bin");
        await File.WriteAllTextAsync(leftover, "half");
        File.SetAttributes(kept, FileAttributes.Normal);
        File.SetLastWriteTimeUtc(kept, DateTime.UtcNow.AddDays(-2));
        LocalFileSaver.MarkKept(kept);
        File.SetLastWriteTimeUtc(leftover, DateTime.UtcNow.AddDays(-2));
        await SaveBytes("next.bin", null);

        Assert.False(File.Exists(leftover));
        Assert.Equal("whole", await File.ReadAllTextAsync(kept));
    }

    [Fact]
    public async Task ACancelDuringTheWait_EndsIt_AndKeepsNothing()
    {
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Save(Refusing((_, _) => Denied(), cts.Cancel), cts.Token));

        Assert.Single(_waits);
        Assert.Empty(Names());
    }

    /// <summary>Whatever refused the rename refuses the delete too, for a moment: what a cancel left is still removed.</summary>
    [Fact]
    public async Task ADiscardThatIsRefused_IsTriedAgain_ButNotForEver()
    {
        var tries = 0;
        Task Wait(TimeSpan wait, CancellationToken _) { _waits.Add(wait); return Task.CompletedTask; }

        await FinishedDownload.DiscardAsync(() => { if (++tries < 3) throw Denied(); }, Wait);
        Assert.Equal(3, tries);

        _waits.Clear();
        await FinishedDownload.DiscardAsync(() => throw Denied(), Wait);
        Assert.Equal(HeldRename.Waits, _waits);
    }

    /// <summary>The system's own refusals: a scanner has the finished file open when the user cancels, and lets go later.</summary>
    [Fact]
    public async Task OnWindows_ACancelWhileTheFileIsHeld_StillLeavesNothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource();
        FileStream? scanner = null;
        var steps = new FinishedDownload.Steps(
            (from, to) =>
            {
                scanner ??= new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read);
                FinishedDownload.Steps.ForFile.Move(from, to);
            },
            (wait, ct) =>
            {
                _waits.Add(wait);
                if (!cts.IsCancellationRequested) cts.Cancel(); else scanner!.Dispose();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Save(steps, cts.Token));

        Assert.Equal(2, _waits.Count);
        Assert.Empty(Names());
    }

    /// <summary>
    /// 254 bytes is a legal name and " (1)" makes it too long. That is found out after the last byte arrived.
    /// </summary>
    [Fact]
    public async Task ANumberThatMakesTheNameTooLong_ShortensTheName()
    {
        var name = new string('漢', 84) + ".t";
        Assert.Equal(name, Path.GetFileName(await SaveBytes(name, null)));

        var second = await SaveBytes(name, null);

        Assert.EndsWith(" (1).t", second);
        Assert.Equal("whole", await File.ReadAllTextAsync(second));
        Assert.Equal(2, Names().Length);
    }

    [Fact]
    public async Task AFolderNameAtTheLimit_IsShortenedToo()
    {
        var name = new string('p', 255);
        for (var i = 0; i < 2; i++)
        {
            using var staging = TreeDownloadStaging.Begin(Folder, name);
            await staging.CommitAsync(TestTimeouts.HangToken().Token);
        }

        Assert.Equal([new string('p', 251) + " (2)", name], Names());
    }

    /// <summary>An error that no wait can cure is still not a reason to delete a whole download.</summary>
    [Fact]
    public async Task AnUnexpectedError_KeepsTheFile_WithoutWaiting()
    {
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(Refusing((_, _) => new PathTooLongException())));

        Assert.Equal(FileDownloadFailure.Kept, ex.Reason);
        Assert.Empty(_waits);
        Assert.Equal("whole", await File.ReadAllTextAsync(Path.Combine(Folder, Assert.Single(Names()))));
    }

    /// <summary>A network share that drops makes the file look deleted. It is waited for, and the file is not given up.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFolderThatCannotBeReachedForAMoment_IsWaitedFor(bool saysNotFound)
    {
        var away = Folder + "-away";
        var steps = Refusing((n, _) =>
        {
            if (n > 1) return null;
            Directory.Move(Folder, away);
            return saysNotFound ? new DirectoryNotFoundException() : new IOException("The network path was not found.");
        }, whileWaiting: () => Directory.Move(away, Folder));

        var saved = await Save(steps);

        Assert.Equal("report.zip", Path.GetFileName(saved));
        Assert.Equal("whole", await File.ReadAllTextAsync(saved));
        Assert.Single(_waits);
    }

    /// <summary>One that stays away: the user is told that the download is complete and where it was left.</summary>
    [Fact]
    public async Task AFolderThatStaysAway_IsReportedAsKept()
    {
        var away = Folder + "-away";
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(Refusing((n, _) =>
        {
            if (n == 1) Directory.Move(Folder, away);
            return new DirectoryNotFoundException();
        })));
        Directory.Move(away, Folder);

        Assert.Equal(FileDownloadFailure.Kept, ex.Reason);
        Assert.Equal("whole", await File.ReadAllTextAsync(Path.Combine(Folder, Assert.Single(Names()))));
    }

    /// <summary>A file somebody deleted is not reported as kept.</summary>
    [Fact]
    public async Task AFileSomebodyRemoved_IsNotSaidToBeKept()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => FinishedDownload.PlaceAsync(
            Path.Combine(Folder, "gone.part"), Folder, _ => "report.zip",
            Refusing((_, _) => new FileNotFoundException()), CancellationToken.None));
        Assert.Empty(_waits);
    }

    /// <summary>A folder where files can be made but not renamed or removed: one empty file is left, not one per name.</summary>
    [Fact]
    public async Task AReservedNameThatCannotBeRemoved_IsNotTakenForSomebodyElses()
    {
        var ex = await Assert.ThrowsAsync<FileDownloadException>(() => Save(Refusing((_, to) =>
        {
            File.WriteAllText(to, "");
            return new FinishedDownload.ReservedNameLeftException(Denied());
        })));

        Assert.Equal(FileDownloadFailure.Kept, ex.Reason);
        Assert.Equal(["report.zip"], _tried);
        Assert.Equal(2, Names().Length);
    }

    [Theory]
    [InlineData("漢字", 5, false, "漢")]
    [InlineData("a😀b", 4, false, "a")]
    [InlineData("a😀b", 2, true, "a")]
    [InlineData("a😀b", 3, true, "a😀")]
    [InlineData("abc", 3, false, "abc")]
    public void ANameIsCut_BetweenCharacters(string text, int max, bool utf16, string expected) =>
        Assert.Equal(expected, FinishedDownload.Cut(text, max, utf16));

    /// <summary>The waits are what the doc comment promises: five seconds in all.</summary>
    [Fact]
    public void TheWaits_GrowAndEndAfterFiveSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), HeldRename.Waits.Aggregate(TimeSpan.Zero, (sum, w) => sum + w));
        Assert.Equal(HeldRename.Waits.Order(), HeldRename.Waits);
    }

    /// <summary>The system's own refusal, not a pretend one: only Windows refuses to rename a file another program has open.</summary>
    [Fact]
    public async Task OnWindows_AFileAnotherProgramHasOpen_IsRenamedOnceItIsClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var part = LocalFileSaver.PartPath(Folder, "report.zip");
        await File.WriteAllTextAsync(part, "whole");
        var scanner = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
        var steps = FinishedDownload.Steps.ForFile with
        {
            Wait = (wait, _) => { _waits.Add(wait); scanner.Dispose(); return Task.CompletedTask; },
        };

        var saved = await LocalFileSaver.MoveToFreeNameAsync(part, Folder, "report.zip", TestTimeouts.HangToken().Token, steps);

        Assert.Single(_waits);
        Assert.Equal("whole", await File.ReadAllTextAsync(saved));
        Assert.Equal(["report.zip"], Names());
    }

    /// <summary>The same with the holder never letting go: marking the file works although it is held.</summary>
    [Fact]
    public async Task OnWindows_AFileHeldForGood_IsKeptAndMarked()
    {
        if (!OperatingSystem.IsWindows()) return;
        var part = LocalFileSaver.PartPath(Folder, "report.zip");
        await File.WriteAllTextAsync(part, "whole");
        FileDownloadException ex;
        using (new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.None))
            ex = await Assert.ThrowsAsync<FileDownloadException>(() => LocalFileSaver.MoveToFreeNameAsync(part, Folder,
                "report.zip", TestTimeouts.HangToken().Token, FinishedDownload.Steps.ForFile with { Wait = (_, _) => Task.CompletedTask }));

        Assert.EndsWith(part, ex.Message);
        Assert.True((File.GetAttributes(part) & FileAttributes.ReadOnly) != 0);
        Assert.Equal("whole", await File.ReadAllTextAsync(part));
    }

    [Fact]
    public async Task AFolder_IsWaitedForToo()
    {
        using var staging = TreeDownloadStaging.Begin(Folder, "proj");
        await File.WriteAllTextAsync(Path.Combine(staging.StagingDir, "a.txt"), "whole");

        var final = await staging.CommitAsync(TestTimeouts.HangToken().Token, Refusing((attempt, _) => attempt <= 2 ? Denied() : null));

        Assert.Equal(Path.Combine(Folder, "proj"), final);
        Assert.Equal(2, _waits.Count);
    }

    [Fact]
    public async Task AFolderThatCannotBeRenamed_IsKept_AlsoAfterItsStagingIsDisposed()
    {
        FileDownloadException ex;
        string staged;
        using (var staging = TreeDownloadStaging.Begin(Folder, "proj.v2"))
        {
            staged = staging.StagingDir;
            await File.WriteAllTextAsync(Path.Combine(staged, "a.txt"), "whole");
            ex = await Assert.ThrowsAsync<FileDownloadException>(() =>
                staging.CommitAsync(TestTimeouts.HangToken().Token, Refusing((_, _) => Denied())));
        }

        Assert.Equal(FileDownloadFailure.Kept, ex.Reason);
        Assert.EndsWith(staged, ex.Message);
        Assert.Equal("whole", await File.ReadAllTextAsync(Path.Combine(staged, "a.txt")));
        Assert.Matches(@"^proj\.v2 \(downloaded [0-9a-f]{8}\)$", _tried[^1]);
    }

    /// <summary>A module install waits out a held folder the same way, and a source that is gone is not waited for.</summary>
    [Fact]
    public void HeldRename_RetriesARefusal_ButNotAMissingSource()
    {
        var tries = 0;
        HeldRename.Run(() => { if (++tries < 3) throw Denied(); }, _waits.Add);
        Assert.Equal(3, tries);
        Assert.Equal(2, _waits.Count);

        Assert.Throws<DirectoryNotFoundException>(() => HeldRename.Run(() => throw new DirectoryNotFoundException(), _waits.Add));
        Assert.Equal(2, _waits.Count);
    }
}
