using Microsoft.Extensions.Time.Testing;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Folder download: the safe tar extraction an SSH host's archive goes through, the staging and
/// collision naming every transport shares, the local copy, and the WSL and SSH host scripts RUN in a
/// real <c>sh</c> against a temp tree (the WSL one with <c>wslpath</c> stubbed; the real distro is
/// <see cref="BeagleTerm.Tests.Integration.TreeDownloadWslTests"/>).
/// </summary>
public sealed class TreeDownloadTests : IDisposable
{
    private readonly string _root = Path.Combine(TestTemp.Root, "beagle-dltree-" + Guid.NewGuid().ToString("N"));

    public TreeDownloadTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string NewDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---- entry names ----

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../evil")]
    [InlineData("a/../../evil")]
    [InlineData("./a/../..")]
    [InlineData("a\0b")]
    public void EntryPath_EscapesAreUnsafe_UnderEitherRules(string name)
    {
        Assert.Equal(TarEntryPath.Verdict.Unsafe, TarEntryPath.Classify(name, windowsRules: false, out _));
        Assert.Equal(TarEntryPath.Verdict.Unsafe, TarEntryPath.Classify(name, windowsRules: true, out _));
    }

    [Theory]
    [InlineData("C:/Windows/evil")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"a\..\..\evil")]
    [InlineData("a:b.txt")] // drive-relative on Windows
    public void EntryPath_WindowsEscapesAreUnsafe_UnderWindowsRules(string name)
        => Assert.Equal(TarEntryPath.Verdict.Unsafe, TarEntryPath.Classify(name, windowsRules: true, out _));

    [Theory]
    [InlineData("ab:c.txt")]
    [InlineData("dir/a:b.txt")]
    [InlineData("dir/con.txt")]
    [InlineData("LPT1")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("q?.txt")]
    public void EntryPath_NamesWindowsCannotHold_AreSkippedNotFatal(string name)
    {
        Assert.Equal(TarEntryPath.Verdict.Unrepresentable, TarEntryPath.Classify(name, windowsRules: true, out _));
        Assert.Equal(TarEntryPath.Verdict.Ok, TarEntryPath.Classify(name, windowsRules: false, out _));
    }

    [Theory]
    [InlineData("./a/b.txt", "a/b.txt")]
    [InlineData("a//b/./c", "a/b/c")]
    [InlineData("my dir/ünï cødé.txt", "my dir/ünï cødé.txt")]
    [InlineData("..hidden/..file", "..hidden/..file")]
    public void EntryPath_NormalisesOrdinaryNames(string name, string expected)
    {
        Assert.Equal(TarEntryPath.Verdict.Ok, TarEntryPath.Classify(name, windowsRules: true, out var rel));
        Assert.Equal(expected, rel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("./")]
    [InlineData(".")]
    public void EntryPath_TheArchiveRootIsRoot(string name)
        => Assert.Equal(TarEntryPath.Verdict.Root, TarEntryPath.Classify(name, windowsRules: false, out _));

    // ---- safe extraction ----

    private sealed class ArchiveBuilder
    {
        private readonly List<TarEntry> _entries = [];

        public ArchiveBuilder Dir(string name) { _entries.Add(new PaxTarEntry(TarEntryType.Directory, name)); return this; }

        public ArchiveBuilder File(string name, string content) => File(name, Encoding.UTF8.GetBytes(content));

        public ArchiveBuilder File(string name, byte[] content)
        {
            _entries.Add(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
            return this;
        }

        public ArchiveBuilder Link(TarEntryType type, string name, string target)
        {
            _entries.Add(new PaxTarEntry(type, name) { LinkName = target });
            return this;
        }

        public ArchiveBuilder Special(TarEntryType type, string name) { _entries.Add(new PaxTarEntry(type, name)); return this; }

        public MemoryStream Build()
        {
            var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
                foreach (var e in _entries) tar.WriteEntry(e);
            ms.Position = 0;
            return ms;
        }
    }

    private Task<TreeDownloadResult> Extract(MemoryStream archive, string staging,
        Func<long>? freeSpace = null, bool? windowsRules = null)
        => SafeTarExtractor.ExtractAsync(archive, new TreeDownloadTarget(staging, freeSpace ?? (() => long.MaxValue / 4)),
            0, null, CancellationToken.None, windowsRules: windowsRules);

    [Fact]
    public async Task Extract_PlacesNestedEmptyUnicodeAndSpacedEntries_AndReportsSymlinks()
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder()
            .Dir("./").Dir("./nested/").Dir("./nested/deeper/").Dir("./empty/")
            .File("./a.txt", "alpha")
            .File("./nested/deeper/c.bin", new byte[300_000])
            .File("./my dir/ünï cødé.txt", "unicode")
            .Link(TarEntryType.SymbolicLink, "./nested/link", "../a.txt")
            .Build();

        var result = await Extract(archive, staging);

        Assert.Equal("alpha", File.ReadAllText(Path.Combine(staging, "a.txt")));
        Assert.Equal(300_000, new FileInfo(Path.Combine(staging, "nested", "deeper", "c.bin")).Length);
        Assert.Equal("unicode", File.ReadAllText(Path.Combine(staging, "my dir", "ünï cødé.txt")));
        Assert.True(Directory.Exists(Path.Combine(staging, "empty")));
        Assert.False(File.Exists(Path.Combine(staging, "nested", "link")));
        Assert.Equal(3, result.FilesTransferred);
        Assert.Equal(5 + 300_000 + 7, result.TotalBytes);
        Assert.Equal("tar-ssh", result.Method);
        Assert.Equal(new TreeDownloadSkip("nested/link", "symlink"), Assert.Single(result.Skipped));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("./ok/../../evil.txt")]
    [InlineData("/work/evil.txt")]
    public async Task Extract_ZipSlip_StopsTheDownload_AndWritesNothingOutside(string name)
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder().File("./fine.txt", "x").File(name, "pwned").Build();

        var ex = await Assert.ThrowsAsync<TreeDownloadException>(() => Extract(archive, staging));

        Assert.Equal(TreeDownloadFailure.UnsafeEntry, ex.Reason);
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
        Assert.Empty(Directory.GetFiles(_root, "evil.txt", SearchOption.AllDirectories));
    }

    /// <summary>
    /// The classic symlink escape: a link to a directory outside, then a file "inside" the link. The
    /// link is never created, so the file lands in a real directory under the root.
    /// </summary>
    [Fact]
    public async Task Extract_SymlinkEscape_NeverWritesThroughTheLink()
    {
        var staging = NewDir("staging");
        var outside = NewDir("outside");
        var archive = new ArchiveBuilder()
            .Link(TarEntryType.SymbolicLink, "./esc", outside)
            .File("./esc/planted.txt", "pwned")
            .Build();

        var result = await Extract(archive, staging);

        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Equal("pwned", File.ReadAllText(Path.Combine(staging, "esc", "planted.txt")));
        Assert.False(LocalTreeWalker.IsLink(Path.Combine(staging, "esc")));
        Assert.Contains(result.Skipped, s => s is { Path: "esc", Reason: "symlink" });
    }

    [Fact]
    public async Task Extract_HardLinks_CopyAnInsideTarget_AndSkipAnyOther()
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder()
            .File("./orig.txt", "shared")
            .Link(TarEntryType.HardLink, "./second.txt", "./orig.txt")
            .Link(TarEntryType.HardLink, "./passwd", "/etc/passwd")
            .Link(TarEntryType.HardLink, "./up", "../../secret")
            .Build();

        var result = await Extract(archive, staging);

        Assert.Equal("shared", File.ReadAllText(Path.Combine(staging, "second.txt")));
        Assert.False(File.Exists(Path.Combine(staging, "passwd")));
        Assert.False(File.Exists(Path.Combine(staging, "up")));
        Assert.Equal(new[] { "passwd", "up" }, result.Skipped.Where(s => s.Reason == "hardlink").Select(s => s.Path).Order());
    }

    [Fact]
    public async Task Extract_DevicesAndFifos_AreNeverCreated()
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder()
            .Special(TarEntryType.CharacterDevice, "./null")
            .Special(TarEntryType.BlockDevice, "./sda")
            .Special(TarEntryType.Fifo, "./pipe")
            .File("./keep.txt", "k")
            .Build();

        var result = await Extract(archive, staging);

        Assert.Equal(new[] { "keep.txt" }, Directory.GetFileSystemEntries(staging).Select(p => Path.GetFileName(p)!));
        Assert.Equal(3, result.Skipped.Count(s => s.Reason == "special"));
    }

    [Fact]
    public async Task Extract_UnrepresentableNames_AreSkippedUnderWindowsRules()
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder().File("./a:b.txt", "x").File("./ok.txt", "y").Build();

        var result = await Extract(archive, staging, windowsRules: true);

        Assert.True(File.Exists(Path.Combine(staging, "ok.txt")));
        Assert.Equal(new TreeDownloadSkip("a:b.txt", "name"), Assert.Single(result.Skipped));
    }

    /// <summary>There is no size at which a folder is refused: 100 TB is admitted where 101 TB is free.</summary>
    [Fact]
    public void Admit_HasNoCapButTheFreeSpace()
    {
        const long tb = 1L << 40;
        new TreeDownloadTarget("x", () => 101 * tb).Admit(new TreeDownloadEstimate(100 * tb));

        var refused = Assert.Throws<TreeDownloadException>(
            () => new TreeDownloadTarget("x", () => 2 * tb).Admit(new TreeDownloadEstimate(3 * tb)));
        Assert.Equal(TreeDownloadFailure.NotEnoughSpace, refused.Reason);
        Assert.Contains("3 TB", refused.Message);
        Assert.Contains("2 TB is free", refused.Message);
    }

    /// <summary>The reserve stays free: a folder that would fit exactly is refused.</summary>
    [Fact]
    public void Admit_KeepsTheReserveFree()
    {
        var target = new TreeDownloadTarget("x", () => DiskRoom.Reserve + 1000);
        target.Admit(new TreeDownloadEstimate(1000));
        Assert.Throws<TreeDownloadException>(() => target.Admit(new TreeDownloadEstimate(1001)));
    }

    /// <summary>A disk that fills mid-download: the next file is refused before a byte of it is written.</summary>
    [Fact]
    public async Task Extract_DiskFull_StopsWithNotEnoughSpace()
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder().File("./a.bin", new byte[1000]).File("./b.bin", new byte[1000]).Build();

        var ex = await Assert.ThrowsAsync<TreeDownloadException>(() => Extract(archive, staging,
            freeSpace: () => DiskRoom.Reserve + 1500 - StagingWatcher.Measure(staging, default).Bytes));

        Assert.Equal(TreeDownloadFailure.NotEnoughSpace, ex.Reason);
        Assert.True(File.Exists(Path.Combine(staging, "a.bin")));
        Assert.False(File.Exists(Path.Combine(staging, "b.bin")));
        Assert.Contains("free space", ex.Message);
    }

    /// <summary>One large file on a disk that something else fills: noticed while the file is written.</summary>
    [Fact]
    public async Task Extract_DiskFillingDuringOneFile_StopsInsideIt()
    {
        var staging = NewDir("staging");
        const int size = 3 * TreeDownloadTarget.RoomCheckEveryBytes;
        var archive = new ArchiveBuilder().File("./big.bin", new byte[size]).Build();
        var looks = 0;

        var ex = await Assert.ThrowsAsync<TreeDownloadException>(() => Extract(archive, staging,
            freeSpace: () => ++looks <= 2 ? long.MaxValue / 4 : DiskRoom.Reserve));

        Assert.Equal(TreeDownloadFailure.NotEnoughSpace, ex.Reason);
        Assert.InRange(new FileInfo(Path.Combine(staging, "big.bin")).Length, 1, size - 1);
    }

    /// <summary>What was skipped is counted in full and listed in part: the list must not grow with the tree.</summary>
    [Fact]
    public void Skips_KeepASampleAndCountThemAll()
    {
        var skips = new TreeDownloadSkips();
        for (var i = 0; i < 600_000; i++) skips.Add("x", i % 2 == 0 ? "symlink" : "special");

        var result = skips.Result(0, 0, "copy", 0);

        Assert.Equal(TreeDownloadSkips.SampleSize, result.Skipped.Count);
        Assert.Equal(600_000, result.SkippedTotal);
        Assert.Equal(300_000, result.SkippedSymbolicLinks);
    }

    /// <summary>The write failing with the OS's own "disk full" reads as the same failure.</summary>
    [Fact]
    public void DiskFullWriteError_IsRecognised()
    {
        var hr = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
        Assert.True(DiskRoom.IsDiskFull(new IOException("disk full", hr)));
        Assert.False(DiskRoom.IsDiskFull(new IOException("other", 5)));
    }

    [Fact]
    public async Task Extract_TruncatedArchive_IsDamaged()
    {
        var staging = NewDir("staging");
        var whole = new ArchiveBuilder().File("./a.bin", RandomBytes(200_000)).File("./b.txt", "b").Build().ToArray();
        var cut = new MemoryStream(whole[..(whole.Length / 2)]);

        var ex = await Assert.ThrowsAsync<TreeDownloadException>(() => Extract(cut, staging));
        Assert.Equal(TreeDownloadFailure.Damaged, ex.Reason);
    }

    [Fact]
    public async Task Extract_HonoursCancellation()
    {
        var staging = NewDir("staging");
        var archive = new ArchiveBuilder().File("./a.txt", "a").Build();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SafeTarExtractor.ExtractAsync(
            archive, new TreeDownloadTarget(staging, () => long.MaxValue / 4), 0, null, cts.Token));
    }

    private static byte[] RandomBytes(int n)
    {
        var bytes = new byte[n];
        new Random(42).NextBytes(bytes);
        return bytes;
    }

    // ---- staging and naming ----

    [Fact]
    public async Task Staging_CommitTakesTheFirstFreeName_AndNeverEntersAnExistingFolder()
    {
        var downloads = NewDir("Downloads");
        Directory.CreateDirectory(Path.Combine(downloads, "proj"));
        File.WriteAllText(Path.Combine(downloads, "proj", "mine.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(downloads, "proj (2)"));

        using var staging = TreeDownloadStaging.Begin(downloads, "proj");
        File.WriteAllText(Path.Combine(staging.StagingDir, "theirs.txt"), "new");
        var final = await staging.CommitAsync(TestTimeouts.HangToken().Token);

        Assert.Equal(Path.Combine(downloads, "proj (3)"), final);
        Assert.Equal("new", File.ReadAllText(Path.Combine(final, "theirs.txt")));
        Assert.Equal(new[] { "mine.txt" }, Directory.GetFiles(Path.Combine(downloads, "proj")).Select(p => Path.GetFileName(p)!));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(downloads, "proj (2)")));
        Assert.False(Directory.Exists(staging.StagingDir));
    }

    [Fact]
    public async Task Staging_AFileOfTheSameName_IsAlsoACollision()
    {
        var downloads = NewDir("Downloads");
        File.WriteAllText(Path.Combine(downloads, "proj"), "a file");
        using var staging = TreeDownloadStaging.Begin(downloads, "proj");
        Assert.Equal(Path.Combine(downloads, "proj (2)"), await staging.CommitAsync(TestTimeouts.HangToken().Token));
    }

    [Fact]
    public void Staging_DisposedUncommitted_LeavesNothingBehind()
    {
        var downloads = NewDir("Downloads");
        var staging = TreeDownloadStaging.Begin(downloads, "proj");
        Directory.CreateDirectory(Path.Combine(staging.StagingDir, "half", "written"));
        File.WriteAllText(Path.Combine(staging.StagingDir, "half", "written", "x.txt"), "partial");

        staging.Dispose();

        Assert.Empty(Directory.GetFileSystemEntries(downloads));
    }

    [Fact]
    public async Task ATakenFolderName_IsCountedFromTwo()
    {
        var downloads = NewDir("Counted");
        Directory.CreateDirectory(Path.Combine(downloads, "proj"));
        Directory.CreateDirectory(Path.Combine(downloads, "proj (2)"));
        using var staging = TreeDownloadStaging.Begin(downloads, "proj");

        Assert.Equal(Path.Combine(downloads, "proj (3)"), await staging.CommitAsync(TestTimeouts.HangToken().Token));
    }

    [Theory]
    [InlineData("proj", false, "proj")]
    [InlineData("a:b", true, "a_b")]
    [InlineData("a:b", false, "a:b")]
    [InlineData("CON", true, "_CON")]
    [InlineData("name. ", true, "name")]
    [InlineData("..", false, "download")]
    public void LocalFolderName_IsSomethingThisFileSystemHolds(string remote, bool windows, string expected)
        => Assert.Equal(expected, TreeDownloadStaging.LocalFolderName(remote, windows));

    // ---- local copy ----

    private string MakeSourceTree(out bool hasLink)
    {
        var src = NewDir("src tree");
        Directory.CreateDirectory(Path.Combine(src, "nested", "deeper"));
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(src, "nested", "deeper", "ünï cødé.txt"), "unicode");
        File.WriteAllText(Path.Combine(src, "with space.txt"), "spaced");
        hasLink = true;
        try { File.CreateSymbolicLink(Path.Combine(src, "nested", "link"), Path.Combine("..", "a.txt")); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { hasLink = false; }
        return src;
    }

    [Fact]
    public async Task LocalCopy_CopiesTheTree_AndKeepsLinksAsLinks()
    {
        var src = MakeSourceTree(out var hasLink);
        var staging = NewDir("staging");

        var result = await LocalTreeDownload.CopyAsync(src, new TreeDownloadTarget(staging, () => long.MaxValue / 4),
            null, CancellationToken.None);

        Assert.Equal("alpha", File.ReadAllText(Path.Combine(staging, "a.txt")));
        Assert.Equal("unicode", File.ReadAllText(Path.Combine(staging, "nested", "deeper", "ünï cødé.txt")));
        Assert.Equal("spaced", File.ReadAllText(Path.Combine(staging, "with space.txt")));
        Assert.True(Directory.Exists(Path.Combine(staging, "empty")));
        Assert.Equal(3, result.FilesTransferred);
        Assert.Equal("copy", result.Method);
        if (hasLink)
        {
            var link = new FileInfo(Path.Combine(staging, "nested", "link"));
            Assert.Equal(Path.Combine("..", "a.txt"), link.LinkTarget);
            Assert.Equal(1, result.LinksPreserved);
        }
    }

    [Fact]
    public async Task LocalCopy_RefusesAFile_AMissingPath_AndAFolderHoldingTheDestination()
    {
        var src = MakeSourceTree(out _);
        var target = new TreeDownloadTarget(NewDir("staging"), () => long.MaxValue / 4);

        Assert.Equal(TreeDownloadFailure.NotADirectory, (await Assert.ThrowsAsync<TreeDownloadException>(() =>
            LocalTreeDownload.CopyAsync(Path.Combine(src, "a.txt"), target, null, default))).Reason);
        Assert.Equal(TreeDownloadFailure.NotFound, (await Assert.ThrowsAsync<TreeDownloadException>(() =>
            LocalTreeDownload.CopyAsync(Path.Combine(src, "nope"), target, null, default))).Reason);

        var inside = new TreeDownloadTarget(Path.Combine(src, "empty"), () => long.MaxValue / 4);
        Assert.Equal(TreeDownloadFailure.Overlap, (await Assert.ThrowsAsync<TreeDownloadException>(() =>
            LocalTreeDownload.CopyAsync(src, inside, null, default))).Reason);
    }

    [Fact]
    public async Task LocalCopy_ChecksTheRoomBeforeCopying()
    {
        var src = MakeSourceTree(out _);
        var staging = NewDir("staging");
        var ex = await Assert.ThrowsAsync<TreeDownloadException>(() => LocalTreeDownload.CopyAsync(src,
            new TreeDownloadTarget(staging, () => DiskRoom.Reserve + 10), null, default));
        Assert.Equal(TreeDownloadFailure.NotEnoughSpace, ex.Reason);
        Assert.Empty(Directory.GetFileSystemEntries(staging));
    }

    /// <summary>Opening a FIFO waits for a writer that never comes: it is reported, never opened.</summary>
    [SkippableFact]
    public async Task LocalCopy_SkipsAFifo_AndEnds()
    {
        Skip.If(OperatingSystem.IsWindows(), "no FIFO in a Windows folder");
        var src = NewDir("fifo");
        File.WriteAllText(Path.Combine(src, "a.txt"), "alpha");
        var (code, _, stderr) = await RunSh($"mkfifo '{Path.Combine(src, "pipe")}'");
        Assert.True(code == 0, stderr);

        var result = await LocalTreeDownload.CopyAsync(src, new TreeDownloadTarget(NewDir("staging"), () => long.MaxValue / 4),
            null, TestTimeouts.HangToken().Token).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(new TreeDownloadSkip("pipe", "special"), Assert.Single(result.Skipped));
    }

    /// <summary>A source that grows as fast as it is read ends at the length it had when it was opened.</summary>
    [Fact]
    public async Task CopyAsync_StopsAtTheLengthItWasGiven()
    {
        var path = Path.Combine(NewDir("staging"), "f");
        var target = new TreeDownloadTarget(Path.GetDirectoryName(path)!, () => long.MaxValue / 4);

        var copied = await target.CopyAsync(new EndlessStream(), path, FileMode.CreateNew, 200_001, new byte[4096], _ => { },
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(200_001, copied);
        Assert.Equal(200_001, new FileInfo(path).Length);
    }

    private sealed class EndlessStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(buffer.Length);
    }

    // ---- files that change while they are read ----

    [Fact]
    public void FilesTheHostsTarSawChange_AreNamedInTheResult()
    {
        var result = new TreeDownloadSkips().Result(3, 100, "tar-ssh", 0).WithChanged(
            "tar: ./logs/app.log: file changed as we read it\n/usr/bin/tar: ./b c.db: file changed as we read it\ntar: ./x: Cannot stat\n");
        Assert.Equal([new TreeDownloadSkip("logs/app.log", "changed"), new TreeDownloadSkip("b c.db", "changed")], result.Skipped);
        Assert.Equal(2, result.SkippedTotal);
        Assert.Equal(0, result.SkippedSymbolicLinks);
    }

    /// <summary>The free space is looked at between a file's opening and its first read, which is where the test cuts the file.</summary>
    [Fact]
    public async Task ALocalFileCutShortWhileItIsCopied_IsNamedInTheResult()
    {
        var (src, staging) = (NewDir("src"), NewDir("staging"));
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(src, "logs")).FullName, "app.log");
        await File.WriteAllBytesAsync(file, new byte[4000]);
        var target = new TreeDownloadTarget(staging, () =>
        {
            // The looks before the copy starts are too early.
            if (Directory.Exists(Path.Combine(staging, "logs")))
            {
                using var cut = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                cut.SetLength(1000);
            }
            return long.MaxValue / 4;
        });

        var result = await LocalTreeDownload.CopyAsync(src, target, null, default);

        Assert.Equal([new TreeDownloadSkip("logs/app.log", "changed")], result.Skipped);
        Assert.Equal(1000, result.TotalBytes);
    }

    // ---- watching a copy that reports nothing ----

    private static async Task<(Exception? Stop, FakeTimeProvider Time)> Watch(string staging, Func<long> free, Action<int> eachTick, int ticks)
    {
        var time = new FakeTimeProvider();
        Exception? stop = null;
        using var cts = TestTimeouts.HangToken();
        var watch = StagingWatcher.WatchAsync(new TreeDownloadTarget(staging, free), 1000, null, ex => stop = ex,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), time, cts.Token);
        for (var i = 0; i < ticks && !watch.IsCompleted; i++)
        {
            eachTick(i);
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(watch, Task.Delay(5, cts.Token));
        }
        cts.Cancel();
        await watch.WaitAsync(TestTimeouts.Hang);
        return (stop, time);
    }

    [Fact]
    public async Task Watcher_StopsACopyThatAddsNothing()
    {
        var staging = NewDir("staging");
        File.WriteAllText(Path.Combine(staging, "a"), "x");
        var (stop, _) = await Watch(staging, () => long.MaxValue / 4, _ => { }, 5000);
        Assert.IsType<TimeoutException>(stop);
    }

    /// <summary>One very large file that keeps growing is progress, for as long as it takes.</summary>
    [Fact]
    public async Task Watcher_CountsOneGrowingFileAsProgress()
    {
        var staging = NewDir("staging");
        var file = Path.Combine(staging, "big");
        var (stop, time) = await Watch(staging, () => long.MaxValue / 4, _ => File.AppendAllText(file, "x"), 400);
        Assert.Null(stop);
        Assert.True(time.GetUtcNow() - time.Start > TimeSpan.FromSeconds(120));
    }

    [Fact]
    public async Task Watcher_StopsWhenOnlyTheReserveIsLeft()
    {
        var (stop, _) = await Watch(NewDir("staging"), () => DiskRoom.Reserve - 1, _ => { }, 5000);
        Assert.Equal(TreeDownloadFailure.NotEnoughSpace, Assert.IsType<TreeDownloadException>(stop).Reason);
    }

    // ---- the host scripts, run in a real sh ----

    private static bool HasSh => !OperatingSystem.IsWindows() && File.Exists("/bin/sh") && File.Exists("/usr/bin/tar") | File.Exists("/bin/tar");

    private static async Task<(int Code, byte[] Stdout, string Stderr)> RunSh(string script, string? pathPrefix = null)
    {
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        if (pathPrefix is not null) psi.Environment["PATH"] = pathPrefix + ":" + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(psi)!;
        using var cts = TestTimeouts.HangToken();
        var stdout = new MemoryStream();
        var outTask = p.StandardOutput.BaseStream.CopyToAsync(stdout, cts.Token);
        var errTask = p.StandardError.ReadToEndAsync(cts.Token);
        await Task.WhenAll(outTask, errTask).WaitAsync(cts.Token);
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, stdout.ToArray(), await errTask);
    }

    [SkippableFact]
    public async Task MeasureScript_ReportsBytes_AndEachRefusal()
    {
        Skip.IfNot(HasSh, "needs a POSIX sh (the WSL integration test covers Windows)");
        var src = MakeSourceTree(out _);

        var (code, stdout, _) = await RunSh(TreeMeasureScript.Build(src, null));
        Assert.Equal(0, code);
        var estimate = TreeMeasureScript.Parse(Encoding.UTF8.GetString(stdout));
        Assert.True(estimate.Bytes >= 5 + 7 + 6, $"bytes {estimate.Bytes}");

        async Task<TreeDownloadFailure> Refusal(string path, string? dest = null)
        {
            var (_, o, _) = await RunSh(TreeMeasureScript.Build(path, dest));
            return Assert.Throws<TreeDownloadException>(() => TreeMeasureScript.Parse(Encoding.UTF8.GetString(o))).Reason;
        }
        Assert.Equal(TreeDownloadFailure.NotFound, await Refusal(Path.Combine(src, "missing")));
        Assert.Equal(TreeDownloadFailure.NotADirectory, await Refusal(Path.Combine(src, "a.txt")));
        Assert.Equal(TreeDownloadFailure.FileSystemRoot, await Refusal("/"));
        Assert.Equal(TreeDownloadFailure.Overlap, await Refusal(src, PosixShell.Quote(Path.Combine(src, "empty"))));
    }

    /// <summary>
    /// What <c>WorkspaceConnection.DownloadTreeAsync</c> does with the channel's stdout, against a real
    /// <c>tar czf -</c>: the archive streams into the extractor and the tree comes out whole, with the
    /// symbolic link reported rather than created.
    /// </summary>
    [SkippableFact]
    public async Task SshCommand_TarOfARealTree_ExtractsSafelyAndCompletely()
    {
        Skip.IfNot(HasSh, "needs a POSIX sh and tar");
        var src = MakeSourceTree(out var hasLink);
        var staging = NewDir("staging");

        var (code, stdout, stderr) = await RunSh(SshTreeDownloadCommand.BuildScript(src));
        Assert.True(code == 0, stderr);
        var result = await SafeTarExtractor.ExtractAsync(new MemoryStream(stdout),
            new TreeDownloadTarget(staging, () => long.MaxValue / 4), 0, null, default);

        Assert.Equal("alpha", File.ReadAllText(Path.Combine(staging, "a.txt")));
        Assert.Equal("unicode", File.ReadAllText(Path.Combine(staging, "nested", "deeper", "ünï cødé.txt")));
        Assert.Equal("spaced", File.ReadAllText(Path.Combine(staging, "with space.txt")));
        Assert.True(Directory.Exists(Path.Combine(staging, "empty")));
        Assert.Equal(3, result.FilesTransferred);
        if (hasLink) Assert.Equal(new TreeDownloadSkip("nested/link", "symlink"), Assert.Single(result.Skipped));
    }

    [Fact]
    public void SshCommands_RunUnderShAndQuoteThePath()
    {
        Assert.StartsWith("sh -c '", SshTreeDownloadCommand.Build("/srv/it's here"));
        Assert.Contains("tar czf - .", SshTreeDownloadCommand.BuildScript("/srv/x"));
        Assert.Contains("\"$HOME\"/'proj'", SshTreeDownloadCommand.BuildScript("~/proj"));
    }

    /// <summary>
    /// The WSL copy script, run in a real sh with <c>wslpath</c> stubbed to the identity: the copy
    /// lands in the staging directory as the folder's CONTENTS, and a link stays a link.
    /// </summary>
    [SkippableFact]
    public async Task WslScript_CopiesContentsIntoStaging_KeepingLinks()
    {
        Skip.IfNot(HasSh, "needs a POSIX sh (the WSL integration test covers Windows)");
        var src = MakeSourceTree(out var hasLink);
        var staging = NewDir("staging");
        var bin = NewDir("bin");
        var stub = Path.Combine(bin, "wslpath");
        File.WriteAllText(stub, "#!/bin/sh\nprintf '%s\\n' \"$2\"\n");
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var (mcode, mout, merr) = await RunSh(WslTreeDownloadScript.BuildMeasure(src, staging), bin);
        Assert.True(mcode == 0, merr);
        Assert.True(TreeMeasureScript.Parse(Encoding.UTF8.GetString(mout)).Bytes >= 18);

        var (code, stdout, stderr) = await RunSh(WslTreeDownloadScript.BuildCopy(src, staging), bin);
        Assert.True(code == 0, stderr);
        Assert.Contains(WslTreeDownloadScript.ParseMethod(Encoding.UTF8.GetString(stdout)), new[] { "rsync", "cp" });
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(staging, "a.txt")));
        Assert.Equal("unicode", File.ReadAllText(Path.Combine(staging, "nested", "deeper", "ünï cødé.txt")));
        Assert.True(Directory.Exists(Path.Combine(staging, "empty")));
        if (hasLink) Assert.Equal(Path.Combine("..", "a.txt"), new FileInfo(Path.Combine(staging, "nested", "link")).LinkTarget);

        // The staging directory inside the folder being copied is refused before any copy.
        var (_, oout, _) = await RunSh(WslTreeDownloadScript.BuildMeasure(src, Path.Combine(src, "empty")), bin);
        Assert.Equal(TreeDownloadFailure.Overlap, Assert.Throws<TreeDownloadException>(
            () => TreeMeasureScript.Parse(Encoding.UTF8.GetString(oout))).Reason);
    }

    /// <summary>The words that keep the caller's deadline from expiring are not part of the answer.</summary>
    [Fact]
    public void Measure_IgnoresTheWaitWords()
        => Assert.Equal(12, TreeMeasureScript.Parse("STATE=ok\nWAIT\nWAIT\nBYTES=12\n").Bytes);

    [Fact]
    public void Failures_HaveFixedUserFacingMessages()
    {
        foreach (var reason in Enum.GetValues<TreeDownloadFailure>())
        {
            var message = new TreeDownloadException(reason, 1024, 2048).Message;
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.Equal(message, BeagleTerm.App.ErrorSanitizer.ForClient(new TreeDownloadException(reason, 1024, 2048)));
        }
    }
}
